using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using K4os.Hash.xxHash;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.LeapSinger {
    public class LeapSingerRenderer : IRenderer {
        const int HeadFrames = 10;
        const int TailFrames = 10;

        static readonly HashSet<string> supportedExp = new HashSet<string> {
            Format.Ustx.DYN,
            Format.Ustx.PITD,
        };

        static readonly object lockObj = new object();

        public USingerType SingerType => USingerType.LeapSinger;
        public bool SupportsRenderPitch => false;
        public bool SupportsRealCurve => false;
        public bool SupportsPhonemeEnvelope => false;

        public bool SupportsExpression(Doc.ExpressionDescriptorDoc descriptor) {
            return supportedExp.Contains(descriptor.Abbr);
        }

        public RenderResult Layout(RenderPhrase phrase) {
            var singer = phrase.singer as LeapSingerSinger
                ?? throw new InvalidDataException("Singer is not LeapSingerSinger.");
            double frameMs = singer.Config.FrameMs();
            double headMs = HeadFrames * frameMs;
            double tailMs = TailFrames * frameMs;
            return new RenderResult {
                leadingMs = headMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = headMs + phrase.durationMs + tailMs,
            };
        }

        public (double HeadMs, double TailMs) PhrasePadding(USinger singer) {
            if (singer is not LeapSingerSinger lsSinger) {
                return (0, 0);
            }
            double frameMs = lsSinger.Config.FrameMs();
            return (HeadFrames * frameMs, TailFrames * frameMs);
        }

        public RenderResult Render(
            RenderPhrase phrase,
            Progress progress,
            int trackNo,
            CancellationTokenSource cancellation,
            bool isPreRender = false,
            RenderPhraseEvents? renderEvents = null) {
            lock (lockObj) {
                using var dmlScope = Onnx.EnterDmlScope();
                if (cancellation.IsCancellationRequested) {
                    return new RenderResult();
                }

                var singer = (LeapSingerSinger)phrase.singer;
                var result = Layout(phrase);

                // Ensure sessions are loaded so hashes are populated
                var acousticSession = singer.GetAcousticSession();
                var vocoderSession = singer.GetVocoderSession();

                ulong cacheHash = ComputeCacheHash(phrase, singer);
                string wavPath = Path.Combine(PathManager.Inst.CachePath, $"ls-{cacheHash:x16}.wav");
                string progressInfo = $"Track {trackNo + 1}: {this} \"{string.Join(" ", phrase.phones.Select(p => p.phoneme))}\"";

                if (File.Exists(wavPath)) {
                    try {
                        using var waveStream = Wave.OpenFile(wavPath);
                        result.samples = Wave.GetSamples(waveStream.ToSampleProvider().ToMono(1, 0));
                    } catch (Exception e) {
                        Log.Error(e, $"Failed to read cached LeapSinger wav {wavPath}");
                    }
                }

                if (result.samples == null) {
                    result.samples = InvokeModel(phrase, singer, acousticSession, vocoderSession, cancellation);
                    if (result.samples == null || cancellation.IsCancellationRequested) {
                        return new RenderResult();
                    }
                    try {
                        Directory.CreateDirectory(PathManager.Inst.CachePath);
                        using (var writer = new WaveFileWriter(wavPath, WaveFormat.CreateIeeeFloatWaveFormat(44100, 1))) {
                            writer.WriteSamples(result.samples, 0, result.samples.Length);
                        }
                        phrase.AddCacheFile(wavPath);
                    } catch (Exception e) {
                        Log.Warning(e, $"Failed to save LeapSinger cache wav {wavPath}");
                    }
                }

                if (result.samples != null) {
                    Renderers.ApplyDynamics(phrase, result);
                }
                progress.Complete(phrase.phones.Length, progressInfo);
                return result;
            }
        }

        struct Segment {
            public string Phoneme;
            public int Frames;
            public bool IsSilence;
            public bool IsUnvoiced;
        }

        // Japanese unvoiced consonants (+ devoiced vowels A I U E O). NHVSing needs uv = 1 (unvoiced) on these,
        // otherwise the harmonic branch voices the noise of ts / s / sh / ch / k ... and they sound weak and muffled.
        static readonly HashSet<string> unvoicedPhonemes = new HashSet<string>(StringComparer.Ordinal) {
            "k", "ky", "s", "sh", "t", "ts", "ch", "ty", "h", "hy", "f", "fy", "p", "py",
            "cl", "cl_end", "h_end",
            "A", "I", "U", "E", "O",
        };

        static string BarePhoneme(string ph) {
            if (string.IsNullOrEmpty(ph)) {
                return string.Empty;
            }
            int slash = ph.LastIndexOf('/');
            return slash >= 0 ? ph.Substring(slash + 1) : ph;
        }

        static bool IsUnvoicedPhoneme(string ph) {
            return IsSilencePhoneme(ph) || unvoicedPhonemes.Contains(BarePhoneme(ph));
        }

        static bool IsSilencePhoneme(string ph) {
            return string.IsNullOrEmpty(ph)
                || ph == "pau" || ph == "SP" || ph == "sil" || ph == "R"
                || ph == "AP" || ph == "br" || ph == "EP";
        }

        static float[] InvokeModel(
            RenderPhrase phrase,
            LeapSingerSinger singer,
            InferenceSession acousticSession,
            InferenceSession vocoderSession,
            CancellationTokenSource cancellation) {
            var cfg = singer.Config;
            var vocCfg = singer.VocoderConfig;
            double frameMs = cfg.FrameMs();

            // 1. Build padded phoneme segments & frame durations
            var segments = new List<Segment>();
            segments.Add(new Segment { Phoneme = "pau", Frames = HeadFrames, IsSilence = true, IsUnvoiced = true });

            double cursorMs = phrase.positionMs;
            int prevFrameEnd = 0;
            foreach (var phone in phrase.phones) {
                double phStartMs = phone.positionMs;
                double phEndMs = phone.endMs;
                int startFrame = (int)Math.Round((phStartMs - cursorMs) / frameMs);
                int endFrame = (int)Math.Round((phEndMs - cursorMs) / frameMs);
                if (startFrame > prevFrameEnd) {
                    segments.Add(new Segment {
                        Phoneme = "pau",
                        Frames = startFrame - prevFrameEnd,
                        IsSilence = true,
                        IsUnvoiced = true,
                    });
                    prevFrameEnd = startFrame;
                }
                // startFrame/endFrame are rounded from the absolute phrase start (cumulative boundaries),
                // so per-phoneme rounding never accumulates into drift later in the phrase.
                int durFrames = Math.Max(1, endFrame - prevFrameEnd);
                segments.Add(new Segment {
                    Phoneme = phone.phoneme,
                    Frames = durFrames,
                    IsSilence = IsSilencePhoneme(phone.phoneme),
                    IsUnvoiced = IsUnvoicedPhoneme(phone.phoneme),
                });
                prevFrameEnd += durFrames;
            }
            segments.Add(new Segment { Phoneme = "pau", Frames = TailFrames, IsSilence = true, IsUnvoiced = true });

            var tokens = new long[segments.Count];
            var durations = new long[segments.Count];
            int totalFrames = 0;
            for (int i = 0; i < segments.Count; i++) {
                tokens[i] = singer.PhonemeTokenize(segments[i].Phoneme);
                durations[i] = segments[i].Frames;
                totalFrames += segments[i].Frames;
            }

            // 2. Sample F0 curve in Hz (strictly positive for LeapSinger / NHVSing)
            var f0 = SamplePitchHz(phrase, frameMs, totalFrames, HeadFrames);

            // 3. Acoustic ONNX inference (single-step LeapSinger)
            var acInputs = new List<NamedOnnxValue> {
                NamedOnnxValue.CreateFromTensor("tokens", new DenseTensor<long>(tokens, new[] { 1, tokens.Length })),
                NamedOnnxValue.CreateFromTensor("durations", new DenseTensor<long>(durations, new[] { 1, durations.Length })),
                NamedOnnxValue.CreateFromTensor("f0", new DenseTensor<float>(f0, new[] { 1, f0.Length })),
            };

            var acInputNames = acousticSession.InputMetadata.Keys;
            if (acInputNames.Contains("spk_embed")) {
                var spkVec = singer.GetSpeakerEmbed();
                if (spkVec != null && spkVec.Length > 0) {
                    acInputs.Add(NamedOnnxValue.CreateFromTensor("spk_embed",
                        new DenseTensor<float>(spkVec, new[] { 1, spkVec.Length })));
                }
            }
            if (acInputNames.Contains("exc_noise")) {
                int nSamples = totalFrames * cfg.hop_size;
                var noiseArr = GenerateSeededGaussianNoise(nSamples, ComputePhraseSeed(tokens, durations, 1));
                acInputs.Add(NamedOnnxValue.CreateFromTensor("exc_noise",
                    new DenseTensor<float>(noiseArr, new[] { 1, nSamples })));
            }
            if (acInputNames.Contains("x0_loggain")) {
                acInputs.Add(NamedOnnxValue.CreateFromTensor("x0_loggain",
                    new DenseTensor<float>(new float[totalFrames], new[] { 1, totalFrames })));
            }

            if (cancellation.IsCancellationRequested) {
                return null;
            }

            Tensor<float> mel;
            lock (singer.SessionLock) {
                if (cancellation.IsCancellationRequested) {
                    return null;
                }
                using var acOutputs = acousticSession.Run(acInputs);
                mel = acOutputs.First().AsTensor<float>().Clone();
            }

            // Transpose [1, C, T] -> [1, T, C] if channel-first
            if (mel.Dimensions.Length == 3 && mel.Dimensions[1] == cfg.num_mel_bins && mel.Dimensions[2] != cfg.num_mel_bins) {
                int bDim = mel.Dimensions[0];
                int cDim = mel.Dimensions[1];
                int tDim = mel.Dimensions[2];
                var transposed = new DenseTensor<float>(new[] { bDim, tDim, cDim });
                for (int b = 0; b < bDim; b++) {
                    for (int t = 0; t < tDim; t++) {
                        for (int c = 0; c < cDim; c++) {
                            transposed[b, t, c] = mel[b, c, t];
                        }
                    }
                }
                mel = transposed;
            }

            // Convert mel base if acoustic and vocoder differ
            if (!string.Equals(cfg.mel_base, vocCfg.mel_base, StringComparison.OrdinalIgnoreCase)) {
                float k = (vocCfg.mel_base == "e" && cfg.mel_base == "10") ? 2.3025851f : 0.43429448f;
                for (int b = 0; b < mel.Dimensions[0]; b++) {
                    for (int t = 0; t < mel.Dimensions[1]; t++) {
                        for (int c = 0; c < mel.Dimensions[2]; c++) {
                            mel[b, t, c] *= k;
                        }
                    }
                }
            }

            // 4. Vocoder ONNX inference (NHVSing or NSF-HiFiGAN)
            var vocInputs = new List<NamedOnnxValue> {
                NamedOnnxValue.CreateFromTensor("mel", mel),
            };
            var vocInputNames = vocoderSession.InputMetadata.Keys;
            bool isNhvSing = vocInputNames.Contains("uv");

            if (isNhvSing) {
                var uvArr = new float[totalFrames];
                int idx = 0;
                for (int s = 0; s < segments.Count; s++) {
                    // NHVSing uv: 1 = unvoiced, 0 = voiced (same convention as VocaTab: 1 - uv_hard).
                    float uvVal = segments[s].IsUnvoiced ? 1.0f : 0.0f;
                    for (int f = 0; f < segments[s].Frames && idx < totalFrames; f++) {
                        uvArr[idx++] = uvVal;
                    }
                }
                vocInputs.Add(NamedOnnxValue.CreateFromTensor("f0", new DenseTensor<float>(f0, new[] { 1, 1, totalFrames })));
                vocInputs.Add(NamedOnnxValue.CreateFromTensor("uv", new DenseTensor<float>(uvArr, new[] { 1, 1, totalFrames })));
                if (vocInputNames.Contains("noise")) {
                    var vNoise = GenerateSeededGaussianNoise(totalFrames * vocCfg.hop_size, ComputePhraseSeed(tokens, durations, 2));
                    vocInputs.Add(NamedOnnxValue.CreateFromTensor("noise",
                        new DenseTensor<float>(vNoise, new[] { 1, 1, totalFrames, vocCfg.hop_size })));
                }
            } else {
                vocInputs.Add(NamedOnnxValue.CreateFromTensor("f0", new DenseTensor<float>(f0, new[] { 1, totalFrames })));
            }

            float[] samples;
            lock (singer.SessionLock) {
                if (cancellation.IsCancellationRequested) {
                    return null;
                }
                using var vocOutputs = vocoderSession.Run(vocInputs);
                var waveOut = vocOutputs.FirstOrDefault(v => v.Name == "waveform") ?? vocOutputs.First();
                samples = waveOut.AsTensor<float>().ToArray();
            }

            if (vocCfg.sample_rate != 44100) {
                var signal = new NWaves.Signals.DiscreteSignal(vocCfg.sample_rate, samples);
                signal = NWaves.Operations.Operation.Resample(signal, 44100);
                samples = signal.Samples;
            }
            return samples;
        }

        static float[] SamplePitchHz(RenderPhrase phrase, double frameMs, int totalFrames, int headFrames) {
            var f0 = new float[totalFrames];
            if (phrase.pitches == null || phrase.pitches.Length == 0) {
                Array.Fill(f0, 220f);
                return f0;
            }
            const double interval = 5.0;
            double startTick = phrase.position - phrase.leading;
            int maxIdx = phrase.pitches.Length - 1;
            for (int i = 0; i < totalFrames; i++) {
                double ms = phrase.positionMs + (i - headFrames) * frameMs;
                double tick = phrase.timeAxis.MsPosToTickPos(ms);
                double pos = (tick - startTick) / interval;
                double cents;
                if (pos <= 0) {
                    cents = phrase.pitches[0];
                } else if (pos >= maxIdx) {
                    cents = phrase.pitches[maxIdx];
                } else {
                    int i0 = (int)Math.Floor(pos);
                    double frac = pos - i0;
                    cents = phrase.pitches[i0] * (1.0 - frac) + phrase.pitches[i0 + 1] * frac;
                }
                float hz = (float)MusicMath.ToneToFreq(cents * 0.01);
                f0[i] = (hz > 0f && float.IsFinite(hz)) ? hz : 220f;
            }
            return f0;
        }

        static ulong ComputeCacheHash(RenderPhrase phrase, LeapSingerSinger singer) {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write(phrase.hash);
            writer.Write(singer.AcousticHash);
            writer.Write(singer.VocoderHash);
            writer.Write(singer.Config.speaker_id ?? string.Empty);
            writer.Write(singer.Config.hop_size);
            writer.Write(singer.Config.sample_rate);
            writer.Write("ls-timing-uv-v2");
            writer.Flush();
            return XXH64.DigestOf(stream.ToArray());
        }

        static int ComputePhraseSeed(long[] tokens, long[] durations, int salt) {
            unchecked {
                int h = 17 * 31 + salt;
                for (int i = 0; i < tokens.Length; i++) {
                    h = h * 31 + (int)tokens[i];
                }
                for (int i = 0; i < durations.Length; i++) {
                    h = h * 31 + (int)durations[i];
                }
                return h;
            }
        }

        static float[] GenerateSeededGaussianNoise(int length, int seed) {
            var rng = new Random(seed);
            var result = new float[length];
            for (int i = 0; i < length; i += 2) {
                double u1 = Math.Max(1e-7, 1.0 - rng.NextDouble());
                double u2 = rng.NextDouble();
                double mag = Math.Sqrt(-2.0 * Math.Log(u1));
                double angle = 2.0 * Math.PI * u2;
                result[i] = (float)(mag * Math.Cos(angle));
                if (i + 1 < length) {
                    result[i + 1] = (float)(mag * Math.Sin(angle));
                }
            }
            return result;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            return null;
        }

        public Doc.ExpressionDescriptorDoc[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            return Array.Empty<Doc.ExpressionDescriptorDoc>();
        }

        public override string ToString() => Renderers.LEAPSINGER;
    }
}

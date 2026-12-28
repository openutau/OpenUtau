using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using K4os.Hash.xxHash;
using NAudio.Wave;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;
using ThirdParty;

/*
 * This source code is partially based on the VOICEVOX engine.
 * https://github.com/VOICEVOX/voicevox_engine/blob/master/LGPL_LICENSE
 */

namespace OpenUtau.Core.Voicevox {
    public class VoicevoxRenderer : IRenderer {
        const string VOLC = VoicevoxUtils.VOLC;
        const string SMOC = VoicevoxUtils.SMOC;
        const string REPM = VoicevoxUtils.REPM;
        const string PITD = Format.Ustx.PITD;

        static readonly HashSet<string> supportedExp = new HashSet<string>(){
            Format.Ustx.DYN,
            PITD,
            Format.Ustx.CLR,
            Format.Ustx.VOL,
            Format.Ustx.DIR,
            Format.Ustx.SHFT,
            Format.Ustx.TENC,
            VOLC,
            SMOC,
            REPM,
            VoicevoxUtils.SEED,
            VoicevoxUtils.TEAC,
        };

        // Serializes Render against other callers (e.g. LoadRenderedPitch) and guards shared engine/dictionary
        // state even if InferenceConcurrency is raised above 1.
        static readonly object lockObj = new object();

        public USingerType SingerType => USingerType.Voicevox;

        public bool SupportsRenderPitch => true;

        public bool SupportsPhonemeEnvelope => false;

        public bool SupportsExpression(Doc.ExpressionDescriptorDoc descriptor) {
            return supportedExp.Contains(descriptor.Abbr);
        }

        public RenderResult Layout(RenderPhrase phrase) {
            var span = VoicevoxUtils.GetSynthSpan(phrase);
            return VoicevoxUtils.ComputeLayout(span.startMs, span.endMs, phrase.leadingMs);
        }

        public RenderResult Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender, RenderPhraseEvents? renderEvents = null) {
            lock (lockObj) {
                var singer = phrase.singer as VoicevoxSinger;
                var config = singer?.voicevoxConfig;
                if (config == null || singer == null) {
                    return new RenderResult();
                }
                if (cancellation.IsCancellationRequested) {
                    return new RenderResult();
                }
                string progressInfo = $"Track {trackNo + 1}: {this} \"{string.Join(" ", phrase.phones.Select(p => p.phoneme))}\"";
                progress.Complete(0, progressInfo);
                ulong toneHash = HashPhraseGroups(phrase);
                var wavPath = Path.Join(PathManager.Inst.CachePath, $"vv-{phrase.hash:x16}_{toneHash:x16}.wav");
                phrase.AddCacheFile(wavPath);
                var result = Layout(phrase);
                if (!File.Exists(wavPath)) {
                    if (VoicevoxUtils.dic == null) {
                        VoicevoxUtils.Loaddic(singer);
                    }
                    try {
                        VoicevoxSynthParams vsParams = PhraseToVoicevoxSynthParams(phrase, singer, false);

                        int vvTotalFrames = 0;
                        double frameMs = (1000d / VoicevoxUtils.fps);
                        vsParams.phonemes.ForEach(x => vvTotalFrames += x.frame_length);
                        if (!phrase.phones[0].direct) {
                            vsParams.f0 = VoicevoxUtils.SampleCurve(phrase, phrase.pitches, 0, frameMs, vvTotalFrames, vsParams.phonemes[0].frame_length, vsParams.phonemes[^1].frame_length, 0, x => MusicMath.ToneToFreq(x * 0.01)).ToList();
                        } else {
                            //vsParams.f0 = ToneShift(phrase, vsParams);
                            vsParams.f0 = vsParams.f0.Select(f0 => f0 = f0 * Math.Pow(2, ((phrase.phones[0].toneShift * -1) / 12d))).ToList();
                        }

                        //Volume parameter for synthesis. Scheduled to be revised
                        var volumeCurve = phrase.curves.FirstOrDefault(c => c.Item1 == VOLC);
                        if (volumeCurve != null) {
                            var volumes = VoicevoxUtils.SampleCurve(phrase, volumeCurve.Item2, 0, frameMs, vvTotalFrames, vsParams.phonemes[0].frame_length, vsParams.phonemes[^1].frame_length, -10, x => x * 0.01);
                            vsParams.volume = vsParams.volume.Select((vol, i) => vol = vol * volumes[i]).ToList();
                        } else {
                            vsParams.volume = vsParams.volume.Select(vol => vol = vol * phrase.phones[0].volume).ToList();
                        }
                        for (int i = 0; i < vsParams.phonemes[0].frame_length; i++) {
                            vsParams.volume[i] = 0;
                        }
                        for (int i = vsParams.volume.Count - vsParams.phonemes[vsParams.phonemes.Count - 1].frame_length; i < vsParams.volume.Count; i++) {
                            vsParams.volume[i] = 0;
                        }

                        // The first style can be a teacher ("sing") style, so look for frame_decode.
                        string suffix = phrase.phones[0].suffix;
                        var style = config.styles.FirstOrDefault(s => s.type == "frame_decode" && s.name == suffix)
                            // Supports styles with the same name but different types
                            ?? config.styles.FirstOrDefault(s => $"{s.name}_{s.type}" == suffix)
                            ?? config.styles.FirstOrDefault(s => s.type == "frame_decode");
                        string speakerID = style?.id.ToString() ?? VoicevoxUtils.getBaseSingerID(singer, GetTeacher(phrase));
                        VoicevoxUtils.InitializedSpeaker(speakerID, false);
                        var queryurl = new VoicevoxURL() { method = "POST", path = "/frame_synthesis", query = new Dictionary<string, string> { { "speaker", speakerID } }, body = Json.Serialize(vsParams), accept = "audio/wav" };
                        var response = VoicevoxClient.Inst.SendRequest(queryurl);
                        //Do not cache an error as audio.
                        if (!response.Item2.AsSpan().StartsWith("RIFF"u8)) {
                            throw new VoicevoxResponseException($"Voice synthesis failed with the VOICEVOX engine. : {response.Item1}");
                        }
                        File.WriteAllBytes(wavPath, response.Item2);
                    } catch (MessageCustomizableException) {
                        //BuildVNotes has already built a message for the user.
                        throw;
                    } catch (VoicevoxException e) when (e is not VoicevoxResponseException) {
                        throw new MessageCustomizableException("Failed to create the audio.", e.Message, e);
                    } catch (Exception e) {
                        //Leave only this phrase silent.
                        Log.Error(e, $"Failed to create the audio. : {string.Join(" ", phrase.notes.Select(n => n.lyric))}");
                    }
                    if (cancellation.IsCancellationRequested) {
                        return new RenderResult();
                    }
                }
                progress.Complete(phrase.phones.Length, progressInfo);
                if (File.Exists(wavPath)) {
                    using (var waveStream = new WaveFileReader(wavPath)) {

                        result.samples = Wave.GetSamples(waveStream.ToSampleProvider().ToMono(1, 0));
                    }
                    if (result.samples != null) {
                        Renderers.ApplyDynamics(phrase, result);
                    }
                } else {
                    result.samples = new float[0];
                }
                return result;
            }
        }

        static int? GetTeacher(RenderPhrase phrase) {
            return phrase.phones[0].flags.FirstOrDefault(f => f.Item3 == VoicevoxUtils.TEAC)?.Item2;
        }

        static int GetSeed(RenderPhone phone) {
            return phone.flags.FirstOrDefault(f => f.Item3 == VoicevoxUtils.SEED)?.Item2 ?? 0;
        }

        //Match the phonemes in the synthesis parameters to the scores in the score to update F0 and volume  
        private VoicevoxSynthParams PhraseToVoicevoxSynthParams(RenderPhrase phrase, VoicevoxSinger singer, bool pitch_slur) {

            string baseSingerID = VoicevoxUtils.getBaseSingerID(singer, GetTeacher(phrase));
            VoicevoxUtils.InitializedSpeaker(baseSingerID, true);
            List<VoicevoxNote> vNotes = BuildVNotes(phrase);

            //Create parameters for the update source. 
            VoicevoxQueryMain vqMain = VoicevoxUtils.NoteGroupsToVQuery(vNotes.ToArray(), phrase.timeAxis);
            VoicevoxSynthParams vsParams;
            if (VoicevoxUtils.IsPhonemeNoteCountMatch(phrase)) {
                vsParams = VoicevoxUtils.VoicevoxVoiceBase(vqMain, baseSingerID);
                bool seeded = vsParams.phonemes.Any(p => p.seeding != null);
                if (seeded) {
                    VoicevoxUtils.AssignSeeds(vsParams.phonemes, NoteSeedKeys(phrase, vqMain, vsParams.phonemes));
                }
                bool tensioned = ApplyTension(phrase, vsParams, vsParams.tension != null);
                //The first query used random seeds and no tension.
                if (seeded || tensioned) {
                    vsParams.f0 = VoicevoxUtils.QueryToF0(vqMain, vsParams, baseSingerID);
                    vsParams.volume = VoicevoxUtils.QueryToVolume(vqMain, vsParams, baseSingerID);
                }
            } else {
                //vsParamsServer is a parameter to hold phonemes generated from note lyrics
                VoicevoxSynthParams vsParamsServer = VoicevoxUtils.VoicevoxVoiceBase(vqMain, baseSingerID);

                //Create parameters for the update destination.
                vsParams = PhonemeToVoicevoxSynthParams(phrase);
                vsParams.outputSamplingRate = vsParamsServer.outputSamplingRate;
                if (vsParamsServer.phonemes.Any(p => p.seeding != null)) {
                    VoicevoxUtils.AssignSeeds(vsParams.phonemes, PhoneSeedKeys(phrase));
                }
                ApplyTension(phrase, vsParams, vsParamsServer.tension != null);
                //vsParamsUser is a parameter to hold phonemes changed by the user
                VoicevoxSynthParams vsParamsUser = vsParams.Clone();
                if (vsParams.phonemes.Count == vsParamsServer.phonemes.Count) {
                    for (int i = 0; i < vsParamsServer.phonemes.Count; i++) {
                        vsParams.phonemes[i].phoneme = vsParamsServer.phonemes[i].phoneme;
                    }
                }
                //Update F0 and volume
                vsParams.f0 = VoicevoxUtils.QueryToF0(vqMain, vsParams, baseSingerID);
                vsParams.volume = VoicevoxUtils.QueryToVolume(vqMain, vsParams, baseSingerID);
                //Update phoneme
                for (int i = 0; i < vsParamsUser.phonemes.Count; i++) {
                    vsParams.phonemes[i].phoneme = vsParamsUser.phonemes[i].phoneme;
                }
            }
            if (pitch_slur) {
                VoicevoxUtils.AdjustF0ForSlur(VoicevoxUtils.NoteGroupsToVQuery(vNotes.ToArray(), phrase.timeAxis, true), vsParams.f0);
            }
            return vsParams;
        }

        //Call before querying the volume: frame_decode styles ignore tension at synthesis.
        static bool ApplyTension(RenderPhrase phrase, VoicevoxSynthParams vsParams, bool supported) {
            if (!supported || phrase.tension == null) {
                return false;
            }
            vsParams.tension = VoicevoxUtils.SampleCurve(phrase, phrase.tension, 0, 1000d / VoicevoxUtils.fps,
                vsParams.phonemes.Sum(p => p.frame_length), vsParams.phonemes[0].frame_length, vsParams.phonemes[^1].frame_length,
                -10, x => x * VoicevoxUtils.TensionScale).ToList();
            return vsParams.tension.Any(x => x != 0);
        }

        static List<(int source, int notePosition)?> NoteSeedKeys(RenderPhrase phrase, VoicevoxQueryMain vqMain, List<Phonemes> phonemes) {
            var sources = new Dictionary<int, int>();
            int phoneIndex = 0;
            for (int i = 0; i < phrase.notes.Length && phoneIndex < phrase.phones.Length; i++) {
                if (!VoicevoxUtils.IsSyllableVowelExtensionNote(phrase.notes[i].lyric)) {
                    sources[i] = GetSeed(phrase.phones[phoneIndex++]);
                }
            }
            return VoicevoxUtils.MapPhonemesToNotes(vqMain, phonemes)
                .Select(i => i < 0
                    ? ((int, int)?)null
                    : (sources.GetValueOrDefault(i), phrase.notes[i].position - phrase.notes[0].position))
                .ToList();
        }

        static List<(int source, int notePosition)?> PhoneSeedKeys(RenderPhrase phrase) {
            var keys = new List<(int source, int notePosition)?> { null };
            foreach (var phone in phrase.phones) {
                var note = phrase.notes.FirstOrDefault(n => n.noteIndex == phone.noteIndex);
                int position = note?.position ?? phone.position;
                keys.Add((GetSeed(phone), position - phrase.notes[0].position));
            }
            keys.Add(null);
            return keys;
        }

        private List<VoicevoxNote> BuildVNotes(RenderPhrase phrase) {
            List<VoicevoxNote> vNotes = new List<VoicevoxNote>();
            try {
                for (int i = 0; i < phrase.notes.Length; i++) {
                    var durationMs = phrase.notes[i].durationMs;
                    var currentLyric = phrase.notes[i].lyric.Normalize();
                    var lyricList = currentLyric.Split(" ");
                    var shiftTone = phrase.phones[0].toneShift;
                    if (!VoicevoxUtils.IsSyllableVowelExtensionNote(lyricList[^1])) {
                        if (VoicevoxUtils.IsPau(lyricList[^1])) {
                            currentLyric = string.Empty;
                        } else if (VoicevoxUtils.dic.IsDic(lyricList[^1])) {
                            currentLyric = VoicevoxUtils.dic.Lyrictodic(lyricList[^1]);
                        } else if (VoicevoxUtils.IsKana(lyricList[^1])) {
                            currentLyric = lyricList[^1];
                        } else {
                            currentLyric = string.Empty;
                        }
                    }
                    vNotes.Add(new VoicevoxNote() {
                        lyric = currentLyric,
                        positionMs = phrase.notes[i].positionMs,
                        durationMs = durationMs,
                        tone = (int)(phrase.notes[i].tone + shiftTone)
                    });
                }
            } catch (Exception e) {
                var phonemeText = string.Join(" ", phrase.phones.Select(p => p.phoneme));
                throw new MessageCustomizableException(
                    $"Failed to create a voice base. One or more phonemes may not be supported by the VOICEVOX engine.\n{phonemeText}",
                    $"An error occurred while creating a voice base from the current phrase. This may be caused by unsupported phonemes, invalid input, or a mismatch between phonemes and hiragana.\nPhonemes: {phonemeText}\nDetails: {e.Message}",
                    new VoicevoxException());
            }

            return vNotes;
        }

        private VoicevoxSynthParams PhonemeToVoicevoxSynthParams(RenderPhrase phrase) {
            VoicevoxSynthParams vsParams = new VoicevoxSynthParams();
            int headFrames = (int)Math.Round((VoicevoxUtils.headS * VoicevoxUtils.fps), MidpointRounding.AwayFromZero);
            int tailFrames = (int)Math.Round((VoicevoxUtils.tailS * VoicevoxUtils.fps), MidpointRounding.AwayFromZero);
            try {
                vsParams.phonemes.Add(new Phonemes() {
                    phoneme = "pau",
                    frame_length = headFrames
                });
                //Holds the end frame of the previous phoneme so that phonemes stay contiguous.
                int cursor = phrase.phones.Length > 0
                    ? VoicevoxUtils.ToFrame(VoicevoxUtils.GetSynthSpan(phrase).startMs)
                    : 0;
                for (int i = 0; i < phrase.phones.Length; i++) {
                    double endMs = phrase.phones[i].positionMs + phrase.phones[i].durationMs;

                    int startFrame = cursor;
                    int endFrame = VoicevoxUtils.ToEndFrame(
                        startFrame,
                        endMs,
                        VoicevoxUtils.IsPlosive(phrase.phones[i].phoneme),
                        VoicevoxUtils.minFrames);

                    int length = endFrame - startFrame;
                    cursor = endFrame;

                    vsParams.phonemes.Add(new Phonemes() {
                        phoneme = phrase.phones[i].phoneme,
                        frame_length = length
                    });
                }
                vsParams.phonemes.Add(new Phonemes() {
                    phoneme = "pau",
                    frame_length = tailFrames
                });
            } catch (Exception e) {
                throw new VoicevoxException("Failed to create a voice base.", e);
            }

            int totalFrames = 0;
            vsParams.phonemes.ForEach(x => totalFrames += x.frame_length);

            vsParams.f0 = Enumerable.Repeat(0.0, totalFrames).ToList();
            vsParams.volume = Enumerable.Repeat(0.0, totalFrames).ToList();
            return vsParams;
        }

        public Doc.ExpressionDescriptorDoc[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            var result = new List<Doc.ExpressionDescriptorDoc> {
                //volumes
                Doc.ExpressionDescriptorDoc.CreateCurve("input volume (curve)", VOLC, 0, 200, 100),
                //expressiveness
                Doc.ExpressionDescriptorDoc.CreateCurve("pitch smoothened (curve)", SMOC, 0, 10, 0),
                Doc.ExpressionDescriptorDoc.CreateNumerical("phoneme seed", VoicevoxUtils.SEED, 0, 9999, 0, VoicevoxUtils.SEED)
                    with { SkipOutputIfDefault = true },
                //phoneme replace mode
                //new UExpressionDescriptor{
                //    name = "phoneme replace mode",
                //    abbr = REPM,
                //    type = UExpressionType.Options,
                //    options = new string[] { VoicevoxUtils.REPLACE, VoicevoxUtils.OVERWRITE},
                //    isFlag = false,
                //},
            };

            var teachers = (singer as VoicevoxSinger)?.voicevoxConfig?.base_singer_style;
            if (teachers != null && teachers.Count > 1) {
                //Set as the track default, because the phonemizer uses it too.
                string names = string.Join(", ", teachers.Select(t => $"{t.styles.id}: {t.name}"));
                result.Add(Doc.ExpressionDescriptorDoc.CreateNumerical($"teacher singer ({names})", VoicevoxUtils.TEAC,
                    teachers.Min(t => t.styles.id), teachers.Max(t => t.styles.id), teachers[0].styles.id, VoicevoxUtils.TEAC)
                    with { SkipOutputIfDefault = true });
            }

            return result.ToArray();
        }

        public override string ToString() => Renderers.VOICEVOX;

        RenderPitchResult IRenderer.LoadRenderedPitch(RenderPhrase phrase) {
            try {
                var singer = phrase.singer as VoicevoxSinger;
                if (singer != null) {
                    VoicevoxSynthParams vsParams = PhraseToVoicevoxSynthParams(phrase, singer, true);
                    double frameMs = (1000d / VoicevoxUtils.fps);
                    int vvTotalFrames = 0;
                    vsParams.phonemes.ForEach(x => vvTotalFrames += x.frame_length);
                    //vsParams.f0 = ToneShift(phrase, vsParams);
                    vsParams.f0 = vsParams.f0.Select(f0 => f0 = f0 * Math.Pow(2, ((phrase.phones[0].toneShift * -1) / 12d))).ToList();
                    List<double> f0 = vsParams.f0;


                    var exprCurve = phrase.curves.FirstOrDefault(curve => curve.Item1.Equals(SMOC));
                    if (exprCurve != null) {
                        List<int> exprs = VoicevoxUtils.SampleCurve(phrase, exprCurve.Item2, 0, frameMs, vvTotalFrames, vsParams.phonemes[0].frame_length, vsParams.phonemes[^1].frame_length, -(VoicevoxUtils.headS + 10), x => x).Select(x => (int)x).ToList();
                        var f0S = new F0Smoother(f0);
                        f0S.SmoothenWidthList = exprs;
                        f0 = f0S.GetSmoothenedF0List(f0);
                    }

                    var result = new RenderPitchResult {
                        tones = f0.Select(value => (float)MusicMath.FreqToTone(value)).ToArray(),
                        ticks = new float[vvTotalFrames],
                        // The pau padding before and after the phrase is silence; without this mask its
                        // pitch would be written past the phrase end, over the next phrase.
                        voiced = PaddingVoicedMask(vsParams.phonemes.Select(p => p.frame_length).ToList()),
                    };
                    var layout = Layout(phrase);
                    var t = layout.positionMs - layout.leadingMs;
                    for (int i = 0; i < result.tones.Length; i++) {
                        t += (1000d / VoicevoxUtils.fps);
                        result.ticks[i] = phrase.timeAxis.MsPosToTickPos(t) - phrase.position;
                    }
                    return result;
                }
            } catch (Exception e) {
                throw new VoicevoxException("Failed to create pitch data.", e);
            }
            return null;
        }

        /// <summary>
        /// Per-frame voiced flags for a phoneme list that starts and ends with a pau padding:
        /// false for the frames of the first and the last phoneme, true for the rest.
        /// </summary>
        internal static bool[] PaddingVoicedMask(IReadOnlyList<int> phonemeFrameLengths) {
            var mask = new bool[phonemeFrameLengths.Sum()];
            int offset = 0;
            for (int i = 0; i < phonemeFrameLengths.Count; i++) {
                int length = phonemeFrameLengths[i];
                bool padding = i == 0 || i == phonemeFrameLengths.Count - 1;
                Array.Fill(mask, !padding, offset, length);
                offset += length;
            }
            return mask;
        }

        ulong HashPhraseGroups(RenderPhrase phrase) {
            using (var stream = new MemoryStream()) {
                using (var writer = new BinaryWriter(stream)) {
                    writer.Write(phrase.preEffectHash);
                    writer.Write(phrase.phones[0].tone);
                    writer.Write(phrase.phones[0].direct);
                    //phrase.hash does not cover the SHFT expression, so it has to be mixed in here.
                    writer.Write(phrase.phones[0].toneShift);
                    foreach (var phone in phrase.phones) {
                        writer.Write(phone.tone);
                    }
                    writer.Write(phrase.phones[0].volume);
                    return XXH64.DigestOf(stream.ToArray());
                }
            }
        }

    }
}

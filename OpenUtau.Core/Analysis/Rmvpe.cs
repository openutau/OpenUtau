using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Analysis;

public class RmvpeResult {
    public double TimeStepSeconds { get; init; } = 0.01;
    public float[] MidiPitch { get; init; } = Array.Empty<float>();

    const int MedianWindowRadius = 2;
    const double AdaptiveSpikeThresholdCents = 75.0;
    const double AdaptiveSpikeBlend = 0.7;

    // Filter absolute pitch at the model's frame rate, independent of tempo and note boundaries.
    static float[] SmoothPitch(ReadOnlySpan<float> midi) {
        var cents = new float[midi.Length];
        Span<float> window = stackalloc float[2 * MedianWindowRadius + 1];
        for (int i = 0; i < midi.Length; ++i) {
            if (!float.IsFinite(midi[i])) {
                cents[i] = float.NaN;
                continue;
            }
            int count = 0;
            for (int j = Math.Max(0, i - MedianWindowRadius); j <= Math.Min(midi.Length - 1, i + MedianWindowRadius); ++j) {
                if (float.IsFinite(midi[j])) {
                    window[count++] = midi[j];
                }
            }
            window[..count].Sort();
            cents[i] = (window[(count - 1) / 2] + window[count / 2]) * 50;
        }

        // Fill unvoiced frames only inside a contiguous score-note run. Rests split
        // runs before this method is called, while consonants of any duration and
        // unvoiced note edges retain the pitch inferred from their voiced neighbors.
        int firstVoiced = Array.FindIndex(cents, float.IsFinite);
        if (firstVoiced < 0) {
            return cents;
        }
        Array.Fill(cents, cents[firstVoiced], 0, firstVoiced);
        int previousVoiced = firstVoiced;
        for (int i = firstVoiced + 1; i < cents.Length; ++i) {
            if (!float.IsFinite(cents[i])) {
                continue;
            }
            int gapLength = i - previousVoiced;
            float left = cents[previousVoiced];
            float right = cents[i];
            for (int j = 1; j < gapLength; ++j) {
                float t = (float)j / gapLength;
                float weight = t * t * (3 - 2 * t);
                cents[previousVoiced + j] = left + (right - left) * weight;
            }
            previousVoiced = i;
        }
        Array.Fill(cents, cents[previousVoiced], previousVoiced + 1, cents.Length - previousVoiced - 1);

        for (int i = 1; i < cents.Length - 1; ++i) {
            var delta = cents[i] - (cents[i - 1] + cents[i + 1]) / 2;
            if (Math.Abs(delta) > AdaptiveSpikeThresholdCents) {
                cents[i] -= (float)(delta * AdaptiveSpikeBlend);
            }
        }
        return cents;
    }

    static float[] GetBasePitches(TimeAxis axis, int partPosition, ReadOnlySpan<UNote> notes, int startTick, int length) {
        var sources = new NoteSource[notes.Length];
        for (int i = 0; i < notes.Length; ++i) {
            var note = notes[i];
            sources[i] = new NoteSource(i, note, axis, partPosition, i - 1, i + 1 < notes.Length ? i + 1 : -1, -1);
            // A newly transcribed part may still be waiting for UNote.Validate to snap its bends.
            if (note.pitch.snapFirst && sources[i].PitchPoints.Count > 0) {
                sources[i].PitchPoints[0].Y = i == 0 ? 0 : (notes[i - 1].AdjustedTone - note.AdjustedTone) * 10;
            }
        }
        var pitches = new float[length];
        RenderPhrase.BuildNotePitches(axis, partPosition, sources, Enumerable.Range(0, notes.Length).ToArray(),
            startTick, pitches, false, out _, out _);
        return pitches;
    }

    int ApplyToRun(TimeAxis axis, int partPosition, ReadOnlySpan<UNote> notes, double sourceStartMs, UCurve curve) {
        double frameMs = TimeStepSeconds * 1000;
        double FrameAt(int tick) => (axis.TickPosToMsPos(partPosition + tick) - sourceStartMs) / frameMs;
        int first = Math.Max(0, (int)Math.Ceiling(FrameAt(notes[0].position)));
        int end = Math.Min(MidiPitch.Length, (int)Math.Ceiling(FrameAt(notes[^1].End)));
        if (first >= end) {
            return 0;
        }
        var cents = SmoothPitch(MidiPitch.AsSpan(first, end - first));
        int startTick = (int)Math.Ceiling((double)notes[0].position / UCurve.interval) * UCurve.interval;
        int length = (int)Math.Ceiling((double)(notes[^1].End - startTick) / UCurve.interval);
        var basePitches = GetBasePitches(axis, partPosition, notes, startTick, length);

        // A new UCurve stroke restores the old value on each side. Start one only
        // after a real break, never at an internal note boundary.
        var stroke = new UCurve(curve.descriptor);
        int total = 0;
        void FlushStroke() {
            if (stroke.xs.Count == 0) {
                return;
            }
            total += stroke.xs.Count;
            stroke.Simplify();
            for (int i = 0; i < stroke.xs.Count; ++i) {
                int prev = Math.Max(0, i - 1);
                curve.Set(stroke.xs[i], stroke.ys[i], stroke.xs[prev], stroke.ys[prev]);
            }
            stroke.xs.Clear();
            stroke.ys.Clear();
        }

        for (int i = 0; i < length; ++i) {
            int tick = startTick + i * UCurve.interval;
            double frame = FrameAt(tick) - first;
            if (frame < -0.5 || frame >= cents.Length - 0.5) {
                continue;
            }
            frame = Math.Clamp(frame, 0, cents.Length - 1);
            int left = (int)Math.Floor(frame);
            int right = (int)Math.Ceiling(frame);
            double target = cents[left] + (cents[right] - cents[left]) * (frame - left);
            if (!double.IsFinite(target)) {
                FlushStroke();
                continue;
            }
            var deviation = Math.Clamp(target - basePitches[i], curve.descriptor.min, curve.descriptor.max);
            stroke.xs.Add(tick);
            stroke.ys.Add((int)Math.Round(deviation));
        }
        FlushStroke();
        return total;
    }

    public void ApplyToPart(UProject project, UVoicePart part, double offsetMs = 0) {
        var notes = part.notes.ToArray();
        if (MidiPitch.Length == 0 || notes.Length == 0 || !project.expressions.TryGetValue(Format.Ustx.PITD, out var descriptor)) {
            Log.Information(
                "RMVPE apply skipped. pitch={PitchCount} notes={NoteCount} hasPITD={HasPitd}",
                MidiPitch.Length,
                notes.Length,
                project.expressions.ContainsKey(Format.Ustx.PITD));
            return;
        }
        var sourceStartMs = project.timeAxis.TickPosToMsPos(part.position) + offsetMs;
        var existingCurve = part.curves.FirstOrDefault(c => c.abbr == Format.Ustx.PITD);
        var curve = existingCurve?.Clone() ?? new UCurve(descriptor);
        int totalPoints = 0;
        // Never use a pitch across a score rest to fill a consonant.
        for (int start = 0; start < notes.Length;) {
            int end = start + 1;
            while (end < notes.Length && notes[end - 1].End == notes[end].position) {
                ++end;
            }
            totalPoints += ApplyToRun(project.timeAxis, part.position, notes.AsSpan(start, end - start), sourceStartMs, curve);
            start = end;
        }
        if (totalPoints > 0) {
            DocManager.Inst.ExecuteCmd(new MergedSetCurveCommand(
                project, part, Format.Ustx.PITD,
                existingCurve?.xs.ToArray(), existingCurve?.ys.ToArray(),
                curve.xs.ToArray(), curve.ys.ToArray()));
        }
        Log.Information("RMVPE applied pitch curve. points={PointCount}", totalPoints);
    }
}

public class RmvpeTranscriber : IDisposable {
    const int SampleRate = 16000;
    const int HopLength = 160;
    const float Threshold = 0.03f;
    const int FrqMedianRadius = 2;
    const int FrqMaxGapFrames = 5;
    const float MinFrqF0 = 20f;
    const float MaxFrqF0 = 2000f;

    public const string DownloadUrl = "https://github.com/yxlllc/RMVPE/releases/tag/230917";

    readonly InferenceSession session;
    readonly string waveformInputName;
    readonly string thresholdInputName;
    readonly string f0OutputName;
    readonly string uvOutputName;
    readonly string modelPath;
    RunOptions? runOptions;
    bool disposed;

    public RmvpeTranscriber(OnnxRunnerChoice runnerChoice = OnnxRunnerChoice.CPU) {
        modelPath = ResolveModelPath();
        if (!File.Exists(modelPath)) {
            throw new MissingPackageException("rmvpe");
        }
        Log.Information("RMVPE loading model from {ModelPath}", modelPath);
        session = Onnx.getInferenceSession(modelPath, runnerChoice);
        waveformInputName = ResolveWaveformInputName(session);
        thresholdInputName = ResolveThresholdInputName(session);
        f0OutputName = ResolveF0OutputName(session);
        uvOutputName = ResolveUvOutputName(session);
        Log.Information(
            "RMVPE session ready. inputWaveform={WaveformInput} inputThreshold={ThresholdInput} outputF0={F0Output} outputUv={UvOutput}",
            waveformInputName,
            thresholdInputName,
            f0OutputName,
            uvOutputName);
        runOptions = new RunOptions();
    }

    public static bool IsInstalled() {
        return File.Exists(ResolveModelPath());
    }

    public static string GetModelPath() {
        return ResolveModelPath();
    }

    public static MessageCustomizableException ModelNotFoundException() {
        var modelPath = GetModelPath();
        return new MessageCustomizableException(
            "RMVPE not found",
            "<translate:errors.failed.frq.rmvpe>",
            new FileNotFoundException(modelPath),
            false,
            new object[] { DownloadUrl, modelPath });
    }

    static string ResolveModelPath() {
        var candidates = new List<string> {
            Path.Combine(PathManager.Inst.DependencyPath, "rmvpe", "rmvpe.onnx"),
            Path.Combine(PathManager.Inst.DependencyPath, "RMVPE", "rmvpe.onnx"),
        };
        return candidates.FirstOrDefault(File.Exists)
            ?? Path.Combine(PathManager.Inst.DependencyPath, "rmvpe", "rmvpe.onnx");
    }

    public RmvpeResult? Infer(UWavePart wavePart, double startMs = 0, double endMs = 0) {
        int startSample = 0;
        int endSample = wavePart.Samples.Length / wavePart.channels;
        int totalSamples = endSample;
        if (startMs > 0 || endMs > 0) {
            if (startMs > 0) {
                startSample = (int)(startMs * wavePart.sampleRate / 1000);
            }
            if (endMs > 0) {
                endSample = (int)(endMs * wavePart.sampleRate / 1000);
            }
            startSample = Math.Clamp(startSample, 0, totalSamples);
            endSample = Math.Clamp(endSample, startSample, totalSamples);
        }
        if (endSample <= startSample) {
            return null;
        }
        var mono = ToMono(wavePart.Samples, startSample, endSample, wavePart.channels);
        try {
            var (f0, uv) = InferF0(mono, wavePart.sampleRate);
            var midiPitch = ConvertToMidiPitch(f0, uv);
            return new RmvpeResult {
                TimeStepSeconds = (double)HopLength / SampleRate,
                MidiPitch = midiPitch,
            };
        } catch (OperationCanceledException) {
            return null;
        }
    }

    public double[] InferFrqF0(float[] monoSamples, int sourceSampleRate, int outputLength, double outputStepSeconds) {
        if (monoSamples.Length == 0 || outputLength <= 0) {
            return Array.Empty<double>();
        }
        var (rawF0, uv) = InferF0(monoSamples, sourceSampleRate);
        var stableF0 = StabilizeFrqF0(rawF0, uv);
        return ResampleFrqF0(stableF0, outputLength, outputStepSeconds);
    }

    (float[] f0, bool[] uv) InferF0(float[] monoSamples, int sourceSampleRate) {
        var resampled = ResampleTo16k(monoSamples, sourceSampleRate);
        var waveform = new DenseTensor<float>(new[] { 1, resampled.Length });
        for (int i = 0; i < resampled.Length; ++i) {
            waveform[0, i] = Math.Clamp(resampled[i], -1f, 1f);
        }
        var threshold = new DenseTensor<float>(new[] { Threshold }, Array.Empty<int>());
        try {
            using var outputs = session.Run(new[] {
                NamedOnnxValue.CreateFromTensor(waveformInputName, waveform),
                NamedOnnxValue.CreateFromTensor(thresholdInputName, threshold),
            }, session.OutputNames, runOptions);
            var f0Tensor = outputs.First(output => output.Name == f0OutputName).AsTensor<float>();
            var uvTensor = outputs.First(output => output.Name == uvOutputName).AsTensor<bool>();
            var f0 = f0Tensor.ToArray();
            var uv = uvTensor.ToArray();
            if (f0.Length != uv.Length) {
                throw new InvalidDataException($"Unexpected RMVPE output sizes: f0={f0.Length}, uv={uv.Length}");
            }
            return (f0, uv);
        } catch (OnnxRuntimeException) {
            if (runOptions != null && runOptions.Terminate) {
                throw new OperationCanceledException();
            }
            throw;
        }
    }

    static float[] StabilizeFrqF0(float[] f0, bool[] uv) {
        var stable = new float[f0.Length];
        for (int i = 0; i < stable.Length; ++i) {
            stable[i] = !uv[i] && float.IsFinite(f0[i]) && f0[i] >= MinFrqF0 && f0[i] <= MaxFrqF0
                ? f0[i]
                : 0;
        }

        int voiced = 0;
        while (voiced < stable.Length) {
            while (voiced < stable.Length && stable[voiced] <= 0) {
                voiced++;
            }
            if (voiced >= stable.Length) {
                break;
            }
            int gapStart = voiced + 1;
            while (gapStart < stable.Length && stable[gapStart] > 0) {
                gapStart++;
            }
            int nextVoiced = gapStart;
            while (nextVoiced < stable.Length && stable[nextVoiced] <= 0) {
                nextVoiced++;
            }
            int gapLength = nextVoiced - gapStart;
            if (gapLength > 0 && gapLength <= FrqMaxGapFrames && nextVoiced < stable.Length) {
                float left = stable[gapStart - 1];
                float right = stable[nextVoiced];
                for (int i = 0; i < gapLength; ++i) {
                    float ratio = (i + 1f) / (gapLength + 1f);
                    stable[gapStart + i] = left + (right - left) * ratio;
                }
            }
            voiced = nextVoiced;
        }

        var smoothed = stable.ToArray();
        for (int i = 0; i < stable.Length; ++i) {
            if (stable[i] <= 0) {
                continue;
            }
            var window = new List<float>();
            for (int j = Math.Max(0, i - FrqMedianRadius); j <= Math.Min(stable.Length - 1, i + FrqMedianRadius); ++j) {
                if (stable[j] > 0) {
                    window.Add(stable[j]);
                }
            }
            window.Sort();
            smoothed[i] = window[window.Count / 2];
        }
        return smoothed;
    }

    static double[] ResampleFrqF0(float[] f0, int outputLength, double outputStepSeconds) {
        var result = new double[outputLength];
        if (f0.Length == 0) {
            return result;
        }
        double rmvpeStepSeconds = (double)HopLength / SampleRate;
        for (int i = 0; i < result.Length; ++i) {
            double sourcePosition = i * outputStepSeconds / rmvpeStepSeconds;
            int leftIndex = Math.Min((int)Math.Floor(sourcePosition), f0.Length - 1);
            int rightIndex = Math.Min(leftIndex + 1, f0.Length - 1);
            float left = f0[leftIndex];
            float right = f0[rightIndex];
            if (left > 0 && right > 0) {
                double ratio = sourcePosition - Math.Floor(sourcePosition);
                result[i] = left + (right - left) * ratio;
            } else if (leftIndex == rightIndex || sourcePosition - leftIndex < 0.5) {
                result[i] = left;
            } else {
                result[i] = right;
            }
        }
        return result;
    }

    static float[] ConvertToMidiPitch(float[] f0, bool[] uv) {
        var midi = new float[f0.Length];
        for (int i = 0; i < midi.Length; ++i) {
            var voiced = !uv[i] && float.IsFinite(f0[i]) && f0[i] > 0;
            midi[i] = voiced
                ? (float)(69.0 + 12.0 * Math.Log2(f0[i] / 440.0))
                : float.NaN;
        }
        return midi;
    }

    static string ResolveWaveformInputName(InferenceSession session) {
        return session.InputNames.FirstOrDefault(name =>
                string.Equals(name, "waveform", StringComparison.OrdinalIgnoreCase))
            ?? session.InputNames.First();
    }

    static string ResolveThresholdInputName(InferenceSession session) {
        return session.InputNames.FirstOrDefault(name =>
                string.Equals(name, "threshold", StringComparison.OrdinalIgnoreCase))
            ?? session.InputNames.ElementAtOrDefault(1)
            ?? throw new InvalidDataException("RMVPE model must expose a threshold input.");
    }

    static string ResolveF0OutputName(InferenceSession session) {
        return session.OutputNames.FirstOrDefault(name =>
                string.Equals(name, "f0", StringComparison.OrdinalIgnoreCase))
            ?? session.OutputNames.First();
    }

    static string ResolveUvOutputName(InferenceSession session) {
        return session.OutputNames.FirstOrDefault(name =>
                string.Equals(name, "uv", StringComparison.OrdinalIgnoreCase))
            ?? session.OutputNames.ElementAtOrDefault(1)
            ?? throw new InvalidDataException("RMVPE model must expose a uv output.");
    }

    static float[] ToMono(float[] samples, int startSample, int endSample, int channels) {
        if (channels == 1 && startSample == 0 && endSample == samples.Length) {
            return samples;
        }
        var mono = new float[endSample - startSample];
        for (int i = 0; i < mono.Length; ++i) {
            float sum = 0;
            var offset = (startSample + i) * channels;
            for (int ch = 0; ch < channels; ++ch) {
                sum += samples[offset + ch];
            }
            mono[i] = sum / channels;
        }
        return mono;
    }

    static float[] ResampleTo16k(float[] samples, int sourceSampleRate) {
        if (sourceSampleRate == SampleRate) {
            return samples;
        }
        var format = WaveFormat.CreateIeeeFloatWaveFormat(sourceSampleRate, 1);
        ISampleProvider provider = new RawSourceWaveStream(
            new MemoryStream(System.Runtime.InteropServices.MemoryMarshal
                .AsBytes(samples.AsSpan()).ToArray()),
            format).ToSampleProvider();
        provider = new WdlResamplingSampleProvider(provider, SampleRate);
        var result = new List<float>();
        var buffer = new float[SampleRate];
        int n;
        while ((n = provider.Read(buffer, 0, buffer.Length)) > 0) {
            for (int i = 0; i < n; ++i) {
                result.Add(buffer[i]);
            }
        }
        return result.ToArray();
    }

    void Dispose(bool disposing) {
        if (!disposed) {
            if (disposing) {
                session.Dispose();
                runOptions?.Dispose();
            }
            disposed = true;
        }
    }

    public void Interrupt() {
        if (!disposed && runOptions != null) {
            runOptions.Terminate = true;
        }
    }

    public void Dispose() {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.WorkGraph;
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

    /// <summary>The pitch the part's notes are rendered with before PITD: tones, bends and vibrato, in cents.</summary>
    static float[] GetBasePitches(TimeAxis axis, int partPosition, NoteSource[] notes, int first, int last, int startTick, int length) {
        var pitches = new float[length];
        RenderPhrase.BuildNotePitches(axis, partPosition, notes, Enumerable.Range(first, last - first + 1).ToArray(),
            startTick, pitches, false, out _, out _);
        return pitches;
    }

    /// <summary>Collects the curve strokes of one run of connected notes, first to last, and returns the number of points.</summary>
    int CollectRun(TimeAxis axis, int partPosition, NoteSource[] notes, int firstNote, int lastNote, double sourceStartMs,
            ExpressionDescriptorDoc descriptor, List<(int x, int y, int lastX, int lastY)> segments) {
        double frameMs = TimeStepSeconds * 1000;
        double FrameAt(int tick) => (axis.TickPosToMsPos(partPosition + tick) - sourceStartMs) / frameMs;
        int runStart = notes[firstNote].Position;
        int runEnd = notes[lastNote].End;
        int first = Math.Max(0, (int)Math.Ceiling(FrameAt(runStart)));
        int end = Math.Min(MidiPitch.Length, (int)Math.Ceiling(FrameAt(runEnd)));
        if (first >= end) {
            return 0;
        }
        int startTick = (int)Math.Ceiling((double)runStart / CurveDoc.Interval) * CurveDoc.Interval;
        int length = (int)Math.Ceiling((double)(runEnd - startTick) / CurveDoc.Interval);
        var cents = SmoothPitch(MidiPitch.AsSpan(first, end - first));
        var basePitches = GetBasePitches(axis, partPosition, notes, firstNote, lastNote, startTick, length);

        // A new stroke restores the old value on each side. Start one only
        // after a real break, never at an internal note boundary.
        var xs = new List<int>();
        var ys = new List<int>();
        int total = 0;
        void FlushStroke() {
            if (xs.Count == 0) {
                return;
            }
            total += xs.Count;
            var (strokeXs, strokeYs) = CurveDoc.SimplifyToArrays(xs, ys, descriptor.Min, descriptor.Max);
            for (int i = 0; i < strokeXs.Length; ++i) {
                int prev = Math.Max(0, i - 1);
                segments.Add((strokeXs[i], strokeYs[i], strokeXs[prev], strokeYs[prev]));
            }
            xs.Clear();
            ys.Clear();
        }

        for (int i = 0; i < length; ++i) {
            int tick = startTick + i * CurveDoc.Interval;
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
            xs.Add(tick);
            ys.Add((int)Math.Round(Math.Clamp(target - basePitches[i], descriptor.Min, descriptor.Max)));
        }
        FlushStroke();
        return total;
    }

    /// <summary>
    /// The part's PITD curve with the detected pitch written over its notes, or null when there is nothing to write.
    /// MidiPitch must cover only the analyzed audio: NaN means unvoiced, and is filled from the voiced frames around it.
    /// </summary>
    /// <param name="offsetMs">Where MidiPitch starts, relative to the start of the part.</param>
    public CurveDoc? BuildPitchCurveDoc(ProjectDoc doc, VoicePartDoc part, double offsetMs = 0) {
        if (MidiPitch.Length == 0 || part.Notes.Length == 0 || !doc.TryGetExpression(Format.Ustx.PITD, out var descriptor)) {
            Log.Information(
                "RMVPE apply skipped. pitch={PitchCount} notes={NoteCount} hasPITD={HasPitd}",
                MidiPitch.Length,
                part.Notes.Length,
                doc.TryGetExpression(Format.Ustx.PITD, out _));
            return null;
        }
        var axis = doc.TimeAxis.CloneTimeAxis();
        var layout = PartNoteLayout.Build(part, doc.TimeAxis, null);
        var notes = part.Notes
            .Select((note, i) => new NoteSource(i, note, layout.Entries[i], axis, part.Position))
            .ToArray();
        var sourceStartMs = axis.TickPosToMsPos(part.Position) + offsetMs;
        var segments = new List<(int x, int y, int lastX, int lastY)>();
        int totalPoints = 0;
        // Never use a pitch across a score rest to fill a consonant.
        for (int start = 0; start < notes.Length;) {
            int last = start;
            while (last + 1 < notes.Length && notes[last].End == notes[last + 1].Position) {
                ++last;
            }
            totalPoints += CollectRun(axis, part.Position, notes, start, last, sourceStartMs, descriptor, segments);
            start = last + 1;
        }
        if (totalPoints == 0) {
            return null;
        }
        Log.Information("RMVPE applied pitch curve. points={PointCount}", totalPoints);
        return CurveDoc.WithSegments(
            Format.Ustx.PITD, part.FindCurve(Format.Ustx.PITD), segments,
            descriptor.DefaultValue, descriptor.Min, descriptor.Max);
    }
}

[OnnxWorkload(WorkloadId, "RMVPE", DefaultToCpu = true)]
public class RmvpeTranscriber : IDisposable {
    public const string WorkloadId = "rmvpe";
    const int SampleRate = 16000;
    const int HopLength = 160;
    const float Threshold = 0.03f;

    readonly InferenceSession session;
    readonly string sessionRunner;
    readonly string waveformInputName;
    readonly string thresholdInputName;
    readonly string f0OutputName;
    readonly string uvOutputName;
    readonly string modelPath;
    RunOptions? runOptions;
    bool disposed;

    public RmvpeTranscriber() {
        modelPath = ResolveModelPath();
        if (!File.Exists(modelPath)) {
            throw new MissingPackageException("rmvpe");
        }
        Log.Information("RMVPE loading model from {ModelPath}", modelPath);
        session = Onnx.getInferenceSession(modelPath, WorkloadId, out sessionRunner);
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

    static string ResolveModelPath() {
        var candidates = new List<string> {
            Path.Combine(PathManager.Inst.DependencyPath, "rmvpe", "rmvpe.onnx"),
            Path.Combine(PathManager.Inst.DependencyPath, "RMVPE", "rmvpe.onnx"),
        };
        return candidates.FirstOrDefault(File.Exists)
            ?? Path.Combine(PathManager.Inst.DependencyPath, "rmvpe", "rmvpe.onnx");
    }

    public RmvpeResult? Infer(WavePartData waveData, double startMs = 0, double endMs = 0) =>
        Infer(waveData.Samples.Span, waveData.Channels, waveData.SampleRate, startMs, endMs);

    public RmvpeResult? Infer(ReadOnlySpan<float> samples, int channels, int sampleRate, double startMs = 0, double endMs = 0) {
        int startSample = 0;
        int endSample = samples.Length / channels;
        int totalSamples = endSample;
        if (startMs > 0 || endMs > 0) {
            if (startMs > 0) {
                startSample = (int)(startMs * sampleRate / 1000);
            }
            if (endMs > 0) {
                endSample = (int)(endMs * sampleRate / 1000);
            }
            startSample = Math.Clamp(startSample, 0, totalSamples);
            endSample = Math.Clamp(endSample, startSample, totalSamples);
        }
        if (endSample <= startSample) {
            return null;
        }
        var mono = ToMono(samples, startSample, endSample, channels);
        var resampled = ResampleTo16k(mono, sampleRate);
        var waveform = new DenseTensor<float>(new[] { 1, resampled.Length });
        for (int i = 0; i < resampled.Length; ++i) {
            waveform[0, i] = Math.Clamp(resampled[i], -1f, 1f);
        }
        var threshold = new DenseTensor<float>(new[] { Threshold }, Array.Empty<int>());
        try {
            using var dmlScope = Onnx.EnterSessionScope(sessionRunner);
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
            var midiPitch = ConvertToMidiPitch(f0, uv);
            return new RmvpeResult {
                TimeStepSeconds = (double)HopLength / SampleRate,
                MidiPitch = midiPitch,
            };
        } catch (OnnxRuntimeException) {
            if (runOptions != null && runOptions.Terminate) {
                return null;
            }
            throw;
        }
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

    static float[] ToMono(ReadOnlySpan<float> samples, int startSample, int endSample, int channels) {
        if (channels == 1 && startSample == 0 && endSample == samples.Length) {
            return samples.ToArray();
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
                using var dmlScope = Onnx.EnterSessionScope(sessionRunner);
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

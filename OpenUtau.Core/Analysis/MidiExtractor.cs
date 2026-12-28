using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Doc;
using OpenUtau.Core.WorkGraph;

namespace OpenUtau.Core.Analysis;

public abstract class MidiExtractor<TOptions> : IDisposable where TOptions : new() {
    public struct BatchingStrategy {
        public int max_batch_size;
        public float max_batch_duration;
    }

    protected abstract int ExpectedSampleRate { get; }
    protected virtual bool SupportsBatch => false;

    protected abstract List<TranscribedNote> TranscribeWaveform(float[] samples, TOptions options);

    protected virtual List<List<TranscribedNote>> TranscribeWaveformBatch(List<float[]> batch, TOptions options) {
        return batch.Select(s => TranscribeWaveform(s, options)).ToList();
    }

    private float[] ToMono(ReadOnlySpan<float> samples, int channels) {
        if (channels == 1) {
            return samples.ToArray();
        }

        float[] monoSamples = new float[samples.Length / channels];
        for (int i = 0; i < monoSamples.Length; i++) {
            float sum = 0;
            int offset = i * channels;
            for (int ch = 0; ch < channels; ch++) {
                sum += samples[offset + ch];
            }
            monoSamples[i] = sum / channels;
        }

        return monoSamples;
    }

    private float[] Resample(float[] samples, int fromRate, int toRate) {
        if (fromRate == toRate) {
            return samples;
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(fromRate, 1);
        ISampleProvider provider = new RawSourceWaveStream(
            new System.IO.MemoryStream(System.Runtime.InteropServices.MemoryMarshal
                .AsBytes(samples.AsSpan()).ToArray()),
            format).ToSampleProvider();
        provider = new WdlResamplingSampleProvider(provider, toRate);
        var result = new List<float>();
        float[] buffer = new float[toRate];
        int n;
        while ((n = provider.Read(buffer, 0, buffer.Length)) > 0) {
            result.AddRange(buffer.Take(n));
        }

        return result.ToArray();
    }

    public const double LongChunkThresholdSeconds = 30.0;

    public VoicePartDoc? Transcribe(ProjectDoc doc, WavePartDoc wavePart, WavePartData waveData,
        TOptions? options, BatchingStrategy? batchingStrategy,
        Func<bool>? confirm, Action<int, int> progress) {
        var transcribed = TranscribeToNoteTuples(
            waveData.Samples.Span, waveData.Channels, waveData.SampleRate,
            wavePart.Position, wavePart.Duration, doc.TimeAxis.TickPosToMsPos, doc.TimeAxis.MsPosToTickPos,
            options, batchingStrategy, confirm, progress);
        if (transcribed == null) {
            return null;
        }
        var (rawNotes, duration) = transcribed.Value;
        var notes = new List<NoteDoc>(rawNotes.Count);
        foreach (var (tone, pos, dur) in rawNotes) {
            notes.Add(NoteDoc.CreateDefault(tone, pos, dur));
        }
        notes.Sort((a, b) => {
            int cmp = a.Position.CompareTo(b.Position);
            return cmp != 0 ? cmp : a.Tone.CompareTo(b.Tone);
        });
        return new VoicePartDoc(
            Id: Guid.NewGuid(),
            Name: "New Part",
            Comment: string.Empty,
            TrackNo: 0,
            Position: wavePart.Position,
            Duration: duration,
            Notes: notes.ToImmutableArray(),
            Curves: ImmutableArray<CurveDoc>.Empty,
            MaskedCurves: ImmutableArray<MaskedCurveDoc>.Empty);
    }

    private (List<(int tone, int pos, int dur)> notes, int duration)? TranscribeToNoteTuples(
        ReadOnlySpan<float> samples, int channels, int sampleRate,
        int partPosition, int partDuration,
        Func<double, double> tickToMs, Func<double, int> msToTick,
        TOptions? options, BatchingStrategy? batchingStrategy,
        Func<bool>? confirm, Action<int, int> progress) {
        try {
            options ??= new TOptions();
            var monoSamples = ToMono(samples, channels);
            var resampledSamples = Resample(monoSamples, sampleRate, AudioSlicer.SampleRate);
            var chunks = AudioSlicer.Slice(resampledSamples);
            if (AudioSlicer.SampleRate != ExpectedSampleRate) {
                chunks = chunks.Select(chunk => chunk with {
                    samples = Resample(chunk.samples, AudioSlicer.SampleRate, ExpectedSampleRate)
                }).ToList();
            }

            // Warn the user if any chunk is longer than the threshold (likely accompaniment audio)
            if (confirm != null) {
                var hasLongChunk = chunks.Any(chunk =>
                    (double)chunk.samples.Length / ExpectedSampleRate > LongChunkThresholdSeconds);
                if (hasLongChunk && !confirm()) {
                    return null;
                }
            }

            double partOffsetMs = tickToMs(partPosition);
            double currMs = partOffsetMs;

            // Total duration of all chunks in seconds
            int totalDurationS = (int)chunks.Sum(c => (double)c.samples.Length / ExpectedSampleRate);
            double processedDurationAccum = 0.0;

            // Map original chunk index -> transcribed notes
            var notesByChunkIndex = new List<TranscribedNote>[chunks.Count];

            if (SupportsBatch && batchingStrategy.HasValue) {
                var strategy = batchingStrategy.Value;

                // Sort chunk indices by sample length ascending
                var sortedIndices = Enumerable.Range(0, chunks.Count)
                    .OrderBy(i => chunks[i].samples.Length)
                    .ToList();

                // Form batches respecting max_batch_size and max_batch_duration
                var batches = new List<List<int>>();
                var currentBatch = new List<int>();
                float maxChunkDurationInBatch = 0f;

                foreach (var idx in sortedIndices) {
                    float chunkDuration = (float)chunks[idx].samples.Length / ExpectedSampleRate;
                    bool batchFull = strategy.max_batch_size > 0 && currentBatch.Count >= strategy.max_batch_size;
                    // Effective padded duration = (currentBatch.Count + 1) * newMax,
                    // because all items are padded to the longest (first) chunk in the batch.
                    // The guard `currentBatch.Count > 0` ensures a single chunk that already
                    // exceeds max_batch_duration is still allowed through on its own.
                    float newMax = Math.Max(maxChunkDurationInBatch, chunkDuration);
                    bool wouldExceedDuration = strategy.max_batch_duration > 0
                                               && (currentBatch.Count + 1) * newMax > strategy.max_batch_duration;

                    if (currentBatch.Count > 0 && (batchFull || wouldExceedDuration)) {
                        batches.Add(currentBatch);
                        currentBatch = new List<int>();
                        maxChunkDurationInBatch = 0f;
                    }

                    currentBatch.Add(idx);
                    maxChunkDurationInBatch = Math.Max(maxChunkDurationInBatch, chunkDuration);
                }

                if (currentBatch.Count > 0) {
                    batches.Add(currentBatch);
                }

                // Run each batch
                foreach (var batch in batches) {
                    var batchSamples = batch.Select(i => chunks[i].samples).ToList();
                    var batchNotes = TranscribeWaveformBatch(batchSamples, options);
                    for (int j = 0; j < batch.Count; j++) {
                        notesByChunkIndex[batch[j]] = batchNotes[j];
                    }

                    double batchDurationS = batch.Sum(i => (double)chunks[i].samples.Length / ExpectedSampleRate);
                    processedDurationAccum += batchDurationS;
                    progress.Invoke((int)processedDurationAccum, totalDurationS);
                }
            } else {
                for (int i = 0; i < chunks.Count; i++) {
                    notesByChunkIndex[i] = TranscribeWaveform(chunks[i].samples, options);
                    processedDurationAccum += (double)chunks[i].samples.Length / ExpectedSampleRate;
                    progress.Invoke((int)processedDurationAccum, totalDurationS);
                }
            }

            var rawNotes = new List<(int tone, int pos, int dur)>();
            for (int ci = 0; ci < chunks.Count; ci++) {
                currMs = chunks[ci].offsetMs + partOffsetMs;
                foreach (var note in notesByChunkIndex[ci]) {
                    var noteDurMs = note.noteDuration * 1000;
                    if (note.noteVoiced) {
                        var posTick = msToTick(currMs);
                        var durTick = msToTick(currMs + noteDurMs) - posTick;
                        if (durTick > 0) {
                            rawNotes.Add(((int)Math.Round(note.noteScore), posTick - partPosition, durTick));
                        }
                    }

                    currMs += noteDurMs;
                }
            }

            int duration = partDuration;
            var endTick = msToTick(currMs);
            if (endTick > partPosition + duration) {
                duration = endTick - partPosition;
            }

            return (rawNotes, duration);
        } catch (OperationCanceledException) {
            return null;
        }
    }

    public virtual void Interrupt() { }

    protected abstract void DisposeManaged();

    public void Dispose() {
        DisposeManaged();
    }
}

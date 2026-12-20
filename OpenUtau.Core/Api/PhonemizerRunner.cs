using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Api {
    internal class PhonemizerRequest {
        public USinger singer;
        public Guid partId;
        public long timestamp;
        public int[] noteIndexes;
        public Phonemizer.Note[][] notes;
        public Guid trackId;
        public int trackNo;
        public string? trackPhonemizerId;
        public Func<Phonemizer?>? resolveTrackPhonemizer;
        public string?[] notePhonemizerOverrides;
        public Func<string, Phonemizer?>? resolveOverridePhonemizer;
        public TimeAxis timeAxis;
        public OpenUtau.Core.Doc.ProjectDoc? doc;
    }

    internal class PhonemizerResponse {
        public Guid partId;
        public long timestamp;
        public int[] noteIndexes;
        public Phonemizer.Phoneme[][] phonemes;
    }

    internal sealed class PhonemizeWorkUnit : IWorkUnit<PhonemizerRequest, PhonemizerResponse> {
        public static PhonemizeWorkUnit Shared { get; } = new PhonemizeWorkUnit();
        public WorkLaneId Lane => WorkLaneId.DocWorker;

        public ValueTask<PhonemizerResponse> RunAsync(PhonemizerRequest request, CancellationToken ct = default) {
            ThreadGuard.AssertDocWorker();
            ct.ThrowIfCancellationRequested();

            var notes = request.notes;
            var trackPhonemizer = request.resolveTrackPhonemizer?.Invoke();
            if (request.singer == null || trackPhonemizer == null) {
                return ValueTask.FromResult(new PhonemizerResponse() {
                    noteIndexes = request.noteIndexes,
                    partId = request.partId,
                    phonemes = new Phonemizer.Phoneme[][] { },
                    timestamp = request.timestamp,
                });
            }

            var phonemizerList = new List<Phonemizer> { trackPhonemizer };
            var overrides = request.notePhonemizerOverrides;
            var notePhonemizerIndices = new int[notes.Length];
            for (int i = 0; i < notes.Length; i++) {
                int pIndex = 0;
                string? overrideName = overrides != null && i < overrides.Length ? overrides[i] : null;
                if (!string.IsNullOrEmpty(overrideName)) {
                    pIndex = phonemizerList.FindIndex(p => p != null && p.Name == overrideName);
                    if (pIndex == -1) {
                        var overridePhonemizer = request.resolveOverridePhonemizer?.Invoke(overrideName);
                        if (overridePhonemizer != null) {
                            phonemizerList.Add(overridePhonemizer);
                            pIndex = phonemizerList.Count - 1;
                        } else {
                            pIndex = 0;
                        }
                    }
                }
                notePhonemizerIndices[i] = pIndex;
            }
            var phonemizers = phonemizerList.ToArray();
            // The pass competes with these CPU models for cores, and the phonemes produced
            // here invalidate it anyway.
            using var preRenderHold = PlaybackManager.Inst.HoldPreRender();
            var result = new List<Phonemizer.Phoneme[]>();
            if (request.doc == null) {
                throw new ArgumentException("A phonemizer request needs the document its notes come from.", nameof(request));
            }
            var (setupProject, setupTrack) = OpenUtau.Core.Doc.MutableProjectBridge.ToPhonemizerShell(
                request.doc, request.partId, request.trackNo);
            if (setupTrack != null) {
                // The track's phonemizer is the one phonemizing it.
                setupTrack.Phonemizer = trackPhonemizer;
            }
            try {
                foreach (var p in phonemizers) {
                    p.SetUpException = null;
                    try {
                        SetSingerWithProgress(p, request.singer);
                    } catch (Exception e) {
                        Log.Error(e, $"phonemizer failed to set singer.");
                        p.SetUpException = e;
                    }
                    p.SetTiming(request.timeAxis);
                    if (p.SetUpException == null && setupProject != null && setupTrack != null) {
                        try {
                            p.SetUp(notes, setupProject, setupTrack);
                        } catch (Exception e) {
                            Log.Error(e, $"phonemizer failed to setup.");
                            p.SetUpException = e;
                        }
                    }
                }
                for (int i = notes.Length - 1; i >= 0; i--) {
                    var phonemizer = phonemizers[notePhonemizerIndices[i]];
                    if (phonemizer.SetUpException != null) {
                        // Short-circuit: return an error phoneme for this note group
                        result.Insert(0, new Phonemizer.Phoneme[] {
                            new Phonemizer.Phoneme {
                                phoneme = "error",
                                position = notes[i][0].position,
                                error = phonemizer.SetUpException
                            }
                        });
                        continue; // Skip processing and go to the next note
                    }
                    Phonemizer.Result phonemizerResult;
                    bool prevIsNeighbour = false;
                    bool nextIsNeighbour = false;
                    Phonemizer.Note[] prevs = null;
                    Phonemizer.Note? prev = null;
                    Phonemizer.Note? next = null;
                    if (i > 0) {
                        prevs = notes[i - 1];
                        prev = notes[i - 1][0];
                        var prevLast = notes[i - 1].Last();
                        prevIsNeighbour = prevLast.position + prevLast.duration >= notes[i][0].position;
                    }
                    if (i < notes.Length - 1) {
                        next = notes[i + 1][0];
                        var thisLast = notes[i].Last();
                        nextIsNeighbour = thisLast.position + thisLast.duration >= next.Value.position;
                    }
                    if (next != null && result.Count > 0 && result[0].Length > 0) {
                        var end = notes[i].Last().position + notes[i].Last().duration;
                        int endPushback = Math.Min(0, result[0][0].position - end);
                        notes[i][notes[i].Length - 1].duration += endPushback;
                    }
                    try {
                        phonemizerResult = phonemizer.Process(
                            notes[i],
                            prev,
                            next,
                            prevIsNeighbour ? prev : null,
                            nextIsNeighbour ? next : null,
                            (prevIsNeighbour ? prevs : null) ?? new Phonemizer.Note[0]);
                    } catch (Exception e) {
                        Log.Error(e, $"phonemizer error {notes[i][0].lyric}");
                        phonemizerResult = new Phonemizer.Result() {
                            phonemes = new Phonemizer.Phoneme[] {
                                new Phonemizer.Phoneme {
                                    phoneme = "error",
                                    error = e
                                }
                            }
                        };
                    }
                    if (phonemizer.LegacyMapping) {
                        for (var k = 0; k < phonemizerResult.phonemes.Length; k++) {
                            var phoneme = phonemizerResult.phonemes[k];
                            if (request.singer.TryGetMappedOto(phoneme.phoneme, notes[i][0].tone, out var oto)) {
                                phonemizerResult.phonemes[k].phoneme = oto.Alias;
                            }
                        }
                    }
                    for (var j = 0; j < phonemizerResult.phonemes.Length; j++) {
                        phonemizerResult.phonemes[j].position += notes[i][0].position;
                    }
                    result.Insert(0, phonemizerResult.phonemes);
                }
                if (trackPhonemizer != null && !trackPhonemizer.HandlesAutoAlts) {
                    try {
                        var autoAlts = new OpenUtau.Classic.AutoAltsSelector();
                        OpenUtau.Core.Doc.VoicePartDoc? partDoc = null;
                        if (request.doc.TryGetPart(request.partId, out var rawPartDoc) && rawPartDoc is OpenUtau.Core.Doc.VoicePartDoc vpd) {
                            partDoc = vpd;
                        }
                        var part = setupProject?.parts.OfType<UVoicePart>()
                            .FirstOrDefault(p => p.trackNo == request.trackNo);
                        autoAlts.ApplyToResult(
                            request.singer,
                            notes,
                            result,
                            trackPhonemizer.GetParentAlternate(),
                            setupProject,
                            setupTrack,
                            part,
                            partDoc);
                    } catch (Exception e) {
                        Log.Error(e, "auto alt selection failed.");
                    }
                }
            } finally {
                foreach (var p in phonemizers) {
                    try {
                        p.CleanUp();
                    } catch (Exception e) {
                        Log.Error(e, $"phonemizer failed to cleanup.");
                    }
                }
            }

            return ValueTask.FromResult(new PhonemizerResponse() {
                noteIndexes = request.noteIndexes,
                partId = request.partId,
                phonemes = result.ToArray(),
                timestamp = request.timestamp,
            });
        }

        /// <summary>
        /// Calls SetSinger, showing "Initializing phonemizer..." only if it takes
        /// noticeably long, so the common no-op call does not flicker the progress bar.
        /// </summary>
        static void SetSingerWithProgress(Phonemizer p, USinger singer) {
            const int showAfterMs = 300;
            var gate = new object();
            bool shown = false;
            bool done = false;
            using var timer = new Timer(_ => {
                lock (gate) {
                    if (done) {
                        return;
                    }
                    shown = true;
                    DocManager.Inst.Post(new ProgressBarNotification(0, $"Initializing {p.Name}..."));
                }
            }, null, showAfterMs, Timeout.Infinite);
            try {
                p.SetSinger(singer);
            } finally {
                lock (gate) {
                    done = true;
                    if (shown) {
                        DocManager.Inst.Post(new ProgressBarNotification(0, ""));
                    }
                }
            }
        }
    }
}

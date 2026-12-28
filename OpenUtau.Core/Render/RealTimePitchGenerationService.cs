using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Render {
    /// <summary>
    /// When enabled, regenerates pitch curves (Ctrl+R) after relevant piano roll edits,
    /// for renderers whose <see cref="IRenderer.LivePitchCost"/> is not Unsupported.
    /// </summary>
    public sealed class RealTimePitchGenerationService : ICmdSubscriber {
        public static RealTimePitchGenerationService Inst { get; } = new();

        internal static bool SuppressCallbacks;

        static readonly HashSet<Type> TriggerCommandTypes = new HashSet<Type> {
            typeof(AddNoteCommand),
            typeof(RemoveNoteCommand),
            typeof(ResizeNoteCommand),
            typeof(MoveNoteCommand),
            typeof(PhonemeOffsetCommand),
            typeof(PhonemePreutterCommand),
            typeof(PhonemeOverlapCommand),
            typeof(ClearPhonemeTimingCommand),
            typeof(ChangePhonemeAliasCommand),
        };

        readonly object scheduleLock = new();
        readonly Dictionary<Guid, CancellationTokenSource> debounceTokens = new();
        readonly Dictionary<Guid, HashSet<Guid>> pendingNotesByPart = new();
        readonly HashSet<Guid> lyricPendingParts = new();
        // Heavy renderers: parts currently generating, and parts edited meanwhile that need one more run.
        readonly HashSet<Guid> runningParts = new();
        readonly HashSet<Guid> rerunParts = new();
        readonly LoadRenderedPitch pitchLoader = new();

        /// <summary>Delay multiplier for <see cref="LivePitchCost.Heavy"/> renderers.</summary>
        const int HeavyDelayScale = 4;

        readonly struct RealtimePitchSettings {
            public PitchGenerationOptions Options { get; init; }
            public int DebounceMs { get; init; }
            public int LyricFallbackMs { get; init; }
            public int AfterPhonemizeMs { get; init; }
        }

        static LivePitchMode ActiveMode =>
            (LivePitchMode)Preferences.Default.RealTimePitchMode;

        static bool IsEnabled => ActiveMode != LivePitchMode.Off;

        /// <summary>
        /// Settings for the part's renderer. Fast mode runs as Normal when the renderer
        /// does not support it.
        /// </summary>
        static RealtimePitchSettings GetSettings(Guid partId) {
            var mode = ActiveMode;
            if (mode == LivePitchMode.Fast && GetRenderer(DocManager.Inst.ProjectDoc, partId)?.SupportsFastLivePitch != true) {
                mode = LivePitchMode.Normal;
            }
            return GetSettings(mode);
        }

        static RealtimePitchSettings GetSettings(LivePitchMode mode) => mode switch {
            LivePitchMode.Normal => new RealtimePitchSettings {
                Options = new PitchGenerationOptions(Steps: 2, FastRealtime: false),
                DebounceMs = 200,
                LyricFallbackMs = 1200,
                AfterPhonemizeMs = 50,
            },
            LivePitchMode.Fast => new RealtimePitchSettings {
                Options = new PitchGenerationOptions(Steps: 0.1, FastRealtime: true),
                DebounceMs = 80,
                LyricFallbackMs = 800,
                AfterPhonemizeMs = 30,
            },
            _ => default,
        };

        RealTimePitchGenerationService() { }

        public void Initialize() {
            DocManager.Inst.AddSubscriber(this);
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (isUndo || SuppressCallbacks || !IsEnabled) {
                return;
            }
            if (cmd is ChangeNoteLyricCommand lyricCmd) {
                var partId = lyricCmd.PartId;
                lock (scheduleLock) {
                    lyricPendingParts.Add(partId);
                    TrackAffectedNotes(partId, lyricCmd.TargetNoteIds);
                }
                SchedulePart(partId, GetSettings(partId).LyricFallbackMs);
                return;
            }
            if (cmd is ExpCommand expCmd && ToneShiftNotes(cmd) is { } shiftedNotes) {
                var partId = expCmd.PartId;
                var doc = DocManager.Inst.ProjectDoc;
                if (!SupportsToneShift(GetRenderer(doc, partId), doc)) {
                    return;
                }
                // The tone shift changes what the renderer is given (for Voicevox, the key the engine sings in)
                // and the notes are phonemized again: wait for that, as for a lyric change.
                lock (scheduleLock) {
                    lyricPendingParts.Add(partId);
                    TrackAffectedNotes(partId, shiftedNotes);
                }
                SchedulePart(partId, GetSettings(partId).LyricFallbackMs);
                return;
            }
            if (cmd is PhonemizedNotification phonemized) {
                bool schedule;
                lock (scheduleLock) {
                    schedule = lyricPendingParts.Remove(phonemized.PartId);
                }
                if (schedule) {
                    SchedulePart(phonemized.PartId, GetSettings(phonemized.PartId).AfterPhonemizeMs);
                }
                return;
            }
            if (cmd is NoteCommand noteCmd && TriggerCommandTypes.Contains(cmd.GetType())) {
                var partId = noteCmd.PartId;
                lock (scheduleLock) {
                    TrackAffectedNotes(partId, noteCmd.TargetNoteIds);
                }
                SchedulePart(partId, GetSettings(partId).DebounceMs);
            }
        }

        /// <summary>The notes whose tone shift (SHFT) the command changes, or null for any other command.</summary>
        internal static Guid[]? ToneShiftNotes(UCommand cmd) {
            switch (cmd) {
                case SetNoteExpressionCommand c when c.Key == Format.Ustx.SHFT:
                    return new[] { c.noteId };
                case SetNotesSameExpressionCommand c when c.Key == Format.Ustx.SHFT:
                    return c.noteIds;
                case SetPhonemeExpressionCommand c when c.Key == Format.Ustx.SHFT:
                    return new[] { c.noteId };
                default:
                    return null;
            }
        }

        /// <summary>
        /// Whether the renderer uses the tone shift, so that a change to it changes the pitch it generates.
        /// DiffSinger only supports the tone shift curve (SHFC), which is added after the pitch model runs.
        /// </summary>
        internal static bool SupportsToneShift(IRenderer? renderer, Doc.ProjectDoc doc) {
            return renderer != null
                && doc.TryGetExpression(Format.Ustx.SHFT, out var descriptor)
                && renderer.SupportsExpression(descriptor);
        }

        void TrackAffectedNotes(Guid partId, Guid[] noteIds) {
            if (noteIds == null || noteIds.Length == 0) {
                return;
            }
            if (!pendingNotesByPart.TryGetValue(partId, out var set)) {
                set = new HashSet<Guid>();
                pendingNotesByPart[partId] = set;
            }
            foreach (var noteId in noteIds) {
                set.Add(noteId);
            }
        }

        void SchedulePart(Guid partId, int delayMs) {
            var cost = GetLivePitchCost(DocManager.Inst.ProjectDoc, partId);
            if (cost == LivePitchCost.Unsupported) {
                return;
            }
            if (cost == LivePitchCost.Heavy) {
                delayMs *= HeavyDelayScale;
            }
            CancellationTokenSource cts;
            lock (scheduleLock) {
                if (debounceTokens.TryGetValue(partId, out var existing)) {
                    existing.Cancel();
                    existing.Dispose();
                }
                cts = new CancellationTokenSource();
                debounceTokens[partId] = cts;
            }
            var token = cts.Token;
            _ = SchedulePartAsync(partId, cts, token, delayMs, cost);
        }

        async Task SchedulePartAsync(Guid partId, CancellationTokenSource cts, CancellationToken token, int delayMs, LivePitchCost cost) {
            try {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            } catch (OperationCanceledException) {
                return;
            }
            if (token.IsCancellationRequested) {
                return;
            }
            lock (scheduleLock) {
                if (debounceTokens.TryGetValue(partId, out var current) && current == cts) {
                    debounceTokens.Remove(partId);
                }
                if (cost == LivePitchCost.Heavy && !runningParts.Add(partId)) {
                    // Still generating: keep the pending notes and run once more when it finishes.
                    rerunParts.Add(partId);
                    return;
                }
            }
            try {
                await Execution.AppSession.Current.Lanes.Inference
                    .RunAsync(() => RunForPart(partId, token), token)
                    .ConfigureAwait(false);
            } catch (OperationCanceledException) {
            } finally {
                if (cost == LivePitchCost.Heavy) {
                    bool rerun;
                    lock (scheduleLock) {
                        runningParts.Remove(partId);
                        rerun = rerunParts.Remove(partId);
                    }
                    if (rerun) {
                        SchedulePart(partId, 0);
                    }
                }
            }
        }

        void RunForPart(Guid partId, CancellationToken cancellationToken) {
            if (cancellationToken.IsCancellationRequested || !IsEnabled) {
                return;
            }
            var settings = GetSettings(partId);
            var doc = DocManager.Inst.ProjectDoc;
            if (GetLivePitchCost(doc, partId) == LivePitchCost.Unsupported) {
                return;
            }
            List<Guid> affectedNoteIds;
            lock (scheduleLock) {
                if (!pendingNotesByPart.TryGetValue(partId, out var set) || set.Count == 0) {
                    return;
                }
                affectedNoteIds = set.ToList();
                pendingNotesByPart.Remove(partId);
            }
            try {
                pitchLoader.RunLive(
                    doc, partId, affectedNoteIds,
                    DocManager.Inst,
                    cancellationToken,
                    settings.Options);
            } catch (Exception e) {
                Log.Warning(e, "Real-time pitch generation failed.");
            }
        }

        static IRenderer? GetRenderer(Doc.ProjectDoc doc, Guid partId) {
            return doc.TryGetPart(partId, out var partDoc)
                ? Renderers.ResolveRenderer(doc.GetTrackByNo(partDoc.TrackNo))
                : null;
        }

        static LivePitchCost GetLivePitchCost(Doc.ProjectDoc doc, Guid partId) {
            var renderer = GetRenderer(doc, partId);
            if (renderer == null || !renderer.SupportsRenderPitch) {
                return LivePitchCost.Unsupported;
            }
            return renderer.LivePitchCost;
        }
    }
}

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

namespace OpenUtau.Core.DiffSinger {
    /// <summary>
    /// When enabled, regenerates DiffSinger pitch curves (Ctrl+R) after relevant piano roll edits.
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
        readonly Dictionary<Guid, HashSet<UNote>> pendingNotesByPart = new();
        readonly HashSet<Guid> lyricPendingParts = new();
        readonly LoadRenderedPitch pitchLoader = new();

        readonly struct RealtimePitchSettings {
            public double PitchSteps { get; init; }
            public int DebounceMs { get; init; }
            public int LyricFallbackMs { get; init; }
            public int AfterPhonemizeMs { get; init; }
            public bool FastRealtime { get; init; }
        }

        static LivePitchMode ActiveMode =>
            (LivePitchMode)Preferences.Default.RealTimePitchMode;

        static bool IsEnabled => ActiveMode != LivePitchMode.Off;

        static RealtimePitchSettings GetSettings() => ActiveMode switch {
            LivePitchMode.Normal => new RealtimePitchSettings {
                PitchSteps = 2,
                DebounceMs = 200,
                LyricFallbackMs = 1200,
                AfterPhonemizeMs = 50,
                FastRealtime = false,
            },
            LivePitchMode.Fast => new RealtimePitchSettings {
                PitchSteps = 0.1,
                DebounceMs = 80,
                LyricFallbackMs = 800,
                AfterPhonemizeMs = 30,
                FastRealtime = true,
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
            var settings = GetSettings();
            if (cmd is ChangeNoteLyricCommand lyricCmd) {
                var partId = lyricCmd.Part.Id;
                lock (scheduleLock) {
                    lyricPendingParts.Add(partId);
                    TrackAffectedNotes(partId, lyricCmd.Notes);
                }
                SchedulePart(partId, settings.LyricFallbackMs);
                return;
            }
            if (cmd is PhonemizedNotification phonemized) {
                bool schedule;
                lock (scheduleLock) {
                    schedule = lyricPendingParts.Remove(phonemized.PartId);
                }
                if (schedule) {
                    SchedulePart(phonemized.PartId, settings.AfterPhonemizeMs);
                }
                return;
            }
            if (cmd is NoteCommand noteCmd && TriggerCommandTypes.Contains(cmd.GetType())) {
                var partId = noteCmd.Part.Id;
                lock (scheduleLock) {
                    TrackAffectedNotes(partId, noteCmd.Notes);
                }
                SchedulePart(partId, settings.DebounceMs);
            }
        }

        void TrackAffectedNotes(Guid partId, UNote[] notes) {
            if (notes == null || notes.Length == 0) {
                return;
            }
            if (!pendingNotesByPart.TryGetValue(partId, out var set)) {
                set = new HashSet<UNote>();
                pendingNotesByPart[partId] = set;
            }
            foreach (var note in notes) {
                set.Add(note);
            }
        }

        void SchedulePart(Guid partId, int delayMs) {
            if (!IsDiffSingerPart(DocManager.Inst.ProjectDoc, partId)) {
                return;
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
            _ = SchedulePartAsync(partId, cts, token, delayMs);
        }

        async Task SchedulePartAsync(Guid partId, CancellationTokenSource cts, CancellationToken token, int delayMs) {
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
            }
            try {
                await Execution.AppSession.Current.Lanes.Inference
                    .RunAsync(() => RunForPart(partId, token), token)
                    .ConfigureAwait(false);
            } catch (OperationCanceledException) {
            }
        }

        void RunForPart(Guid partId, CancellationToken cancellationToken) {
            if (cancellationToken.IsCancellationRequested || !IsEnabled) {
                return;
            }
            var settings = GetSettings();
            var doc = DocManager.Inst.ProjectDoc;
            if (!IsDiffSingerPart(doc, partId)) {
                return;
            }
            var project = DocManager.Inst.Project;
            if (project == null) {
                return;
            }
            UVoicePart? part;
            lock (project) {
                part = project.parts.OfType<UVoicePart>().FirstOrDefault(p => p.Id == partId);
            }
            if (part == null) {
                return;
            }
            List<UNote> affectedNotes;
            lock (scheduleLock) {
                if (!pendingNotesByPart.TryGetValue(partId, out var set) || set.Count == 0) {
                    return;
                }
                affectedNotes = set.ToList();
                pendingNotesByPart.Remove(partId);
            }
            affectedNotes = affectedNotes
                .Where(n => n != null)
                .Distinct()
                .ToList();
            if (affectedNotes.Count == 0) {
                return;
            }
            try {
                pitchLoader.RunLive(
                    project, part, affectedNotes,
                    DocManager.Inst,
                    cancellationToken,
                    settings.PitchSteps,
                    settings.FastRealtime);
            } catch (Exception e) {
                Log.Warning(e, "Real-time pitch generation failed.");
            }
        }

        static bool IsDiffSingerPart(Doc.ProjectDoc doc, Guid partId) {
            if (doc.TryGetPart(partId, out var partDoc) && doc.GetTrackByNo(partDoc.TrackNo) is { } trackDoc) {
                var rendererName = trackDoc.RendererSettings.Renderer;
                if (string.IsNullOrEmpty(rendererName)) {
                    return !string.IsNullOrEmpty(trackDoc.SingerId)
                        && Execution.AppSession.Current.Singers.TryGet(trackDoc.SingerId, out var singerSnap)
                        && singerSnap.SingerType == USingerType.DiffSinger;
                }
                var renderer = Render.Renderers.GetOrCreate(rendererName);
                return renderer != null
                    && renderer.SupportsRenderPitch
                    && renderer.SingerType == USingerType.DiffSinger;
            }
            return false;
        }
    }
}

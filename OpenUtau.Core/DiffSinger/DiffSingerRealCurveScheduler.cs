using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    internal static class DiffSingerRealCurveScheduler {
        // Coalesce drag-generated curve commands without adding pointer-level preview logic.
        const int DebounceMs = 200;
        static readonly object lockObj = new object();
        static readonly Dictionary<Guid, CancellationTokenSource> pending = new Dictionary<Guid, CancellationTokenSource>();

        public static void TrySchedule(UProject project, UVoicePart part, UCommand command) {
            if (command is not ExpCommand expCommand ||
                !IsCurveEditCommand(command) ||
                string.IsNullOrEmpty(expCommand.Key) ||
                expCommand.PartId != part.Id ||
                !DiffSingerRenderer.ShouldRefreshRealCurvesOnCurveEdit(expCommand.Key) ||
                !project.parts.Contains(part) ||
                part.trackNo < 0 ||
                part.trackNo >= project.tracks.Count ||
                project.tracks[part.trackNo].RendererSettings.Renderer is not DiffSingerRenderer) {
                return;
            }
            Schedule(part.Id);
        }

        public static void TrySchedule(Doc.ProjectDoc doc, Guid partId, UCommand command) {
            if (command is not ExpCommand expCommand ||
                !IsCurveEditCommand(command) ||
                string.IsNullOrEmpty(expCommand.Key) ||
                expCommand.PartId != partId ||
                !DiffSingerRenderer.ShouldRefreshRealCurvesOnCurveEdit(expCommand.Key) ||
                !doc.TryGetVoicePart(partId, out var partDoc) ||
                doc.GetTrackByNo(partDoc.TrackNo) is not { } trackDoc ||
                Renderers.ResolveRenderer(trackDoc) is not DiffSingerRenderer) {
                return;
            }
            Schedule(partId);
        }

        static bool IsCurveEditCommand(UCommand command) {
            return command is SetCurveCommand ||
                command is MergedSetCurveCommand ||
                command is PasteCurveCommand ||
                command is ClearCurveCommand;
        }

        static void Schedule(Guid partId) {
            var cancellation = new CancellationTokenSource();
            lock (lockObj) {
                if (pending.TryGetValue(partId, out var previous)) {
                    previous.Cancel();
                }
                pending[partId] = cancellation;
            }
            _ = RefreshAsync(partId, cancellation);
        }

        static async Task RefreshAsync(Guid partId, CancellationTokenSource cancellation) {
            var ct = cancellation.Token;
            try {
                await Task.Delay(DebounceMs, ct).ConfigureAwait(false);
                var updates = await AppSession.Current.Lanes.Inference
                    .RunAsync(() => LoadPartUpdates(partId, ct), ct)
                    .ConfigureAwait(false);
                if (updates.Count > 0 && !ct.IsCancellationRequested) {
                    DocManager.Inst.Post(new RealCurvesUpdatedNotification(partId, updates));
                }
            } catch (OperationCanceledException) {
            } catch (Exception e) {
                Log.Debug(e, "Failed to refresh DiffSinger real curves after curve edit.");
            } finally {
                lock (lockObj) {
                    if (pending.TryGetValue(partId, out var current) && current == cancellation) {
                        pending.Remove(partId);
                    }
                }
                cancellation.Dispose();
            }
        }

        static IReadOnlyList<RealCurveUpdate> LoadPartUpdates(Guid partId, CancellationToken cancellationToken) {
            var doc = AppSession.Current.DocStore.Doc;
            if (!doc.TryGetVoicePart(partId, out var partDoc) ||
                doc.GetTrackByNo(partDoc.TrackNo) == null) {
                return Array.Empty<RealCurveUpdate>();
            }
            if (!AppSession.Current.WorkGraph.TryGetRenderPhrases(partId, out var phrases) ||
                phrases.IsDefaultOrEmpty || !phrases.Any(p => p.renderer is DiffSingerRenderer)) {
                return Array.Empty<RealCurveUpdate>();
            }
            var updates = new List<RealCurveUpdate>();
            foreach (var phrase in phrases) {
                if (cancellationToken.IsCancellationRequested) {
                    return Array.Empty<RealCurveUpdate>();
                }
                updates.AddRange(RealCurveUpdater.LoadPhraseUpdates(partDoc.Position, phrase));
            }
            return updates;
        }
        public static void CancelAll() {
            lock (lockObj) {
                foreach (var cts in pending.Values) {
                    cts.Cancel();
                }
                pending.Clear();
            }
        }
    }
}

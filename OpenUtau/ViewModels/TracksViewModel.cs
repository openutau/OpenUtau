using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using DynamicData.Binding;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public class TracksRefreshEvent { }
    public class TracksSoloEvent {
        public readonly int trackNo;
        public readonly bool solo;
        public readonly bool additionally;
        public TracksSoloEvent(int trackNo, bool solo, bool additionally) {
            this.trackNo = trackNo;
            this.solo = solo;
            this.additionally = additionally;
        }
    }
    public class TracksMuteEvent {
        public readonly int trackNo;
        public readonly bool allmute; // use only when track number is -1
        public TracksMuteEvent(int trackNo, bool allmute) {
            this.trackNo = trackNo;
            this.allmute = allmute;
        }
    }
    public class MixFxChangedNotification {
        public readonly int trackNo;
        public MixFxChangedNotification(int trackNo) {
            this.trackNo = trackNo;
        }
    }
    public class TrackSelectionEvent {
        public readonly HashSet<Guid> selectedTrackIds;
        public TrackSelectionEvent(IEnumerable<Guid> selectedTrackIds) {
            this.selectedTrackIds = new HashSet<Guid>(selectedTrackIds);
        }
    }
    public class PartsSelectionEvent {
        public readonly HashSet<Guid> selectedPartIds;
        public readonly HashSet<Guid> tempSelectedPartIds;
        public PartsSelectionEvent(IEnumerable<Guid> selectedPartIds, IEnumerable<Guid> tempSelectedPartIds) {
            this.selectedPartIds = new HashSet<Guid>(selectedPartIds);
            this.tempSelectedPartIds = new HashSet<Guid>(tempSelectedPartIds);
        }
    }
    public class PartRefreshEvent {
        public Guid PartId { get; }
        public PartRefreshEvent(Guid partId) { PartId = partId; }
    }
    public class PartRedrawEvent {
        public Guid PartId { get; }
        public PartRedrawEvent(Guid partId) { PartId = partId; }
    }

    /// <summary>Raised when the voice part loaded in the piano roll changes (including null).</summary>
    public partial class PianoRollOpenPartChangedEvent {
        public Guid? PartId { get; }
        public PianoRollOpenPartChangedEvent(Guid? partId) {
            PartId = partId;
        }
    }

    /// <summary>Raised when the piano roll horizontal viewport changes (part-local ticks).</summary>
    public partial class PianoRollViewportChangedEvent {
        public readonly double TickOffset;
        public readonly double ViewportTicks;
        public PianoRollViewportChangedEvent(double tickOffset, double viewportTicks) {
            TickOffset = tickOffset;
            ViewportTicks = viewportTicks;
        }
    }

    public partial class TracksViewModel : ViewModelBase, ICmdSubscriber {
        [Reactive] public partial Rect Bounds { get; set; }
        public int TickCount => Math.Max(DocManager.Inst.ProjectDoc.TimeAxis.BarBeatToTickPos(32, 0), DocManager.Inst.ProjectDoc.EndTick + 23040);
        public int TrackCount => Math.Max(20, DocManager.Inst.ProjectDoc.Tracks.Length + 1);
        [Reactive] public partial double TickWidth { get; set; }
        public double TrackHeightMin => ViewConstants.TrackHeightMin;
        public double TrackHeightMax => ViewConstants.TrackHeightMax;
        [Reactive] public partial double TrackHeight { get; set; }
        [Reactive] public partial double TickOffset { get; set; }
        [Reactive] public partial double TrackOffset { get; set; }
        [Reactive] public partial int SnapDiv { get; set; }
        [Reactive] public partial int SnapUnit { get; set; }
        public ObservableCollectionExtended<int> SnapTicks { get; } = new ObservableCollectionExtended<int>();
        [Reactive] public partial double PlayPosX { get; set; }
        [Reactive] public partial double PlayPosHighlightX { get; set; }
        [Reactive] public partial double PlayPosHighlightWidth { get; set; }
        [Reactive] public partial bool PlayPosWaitingRendering { get; set; }
        /// <summary>Voice part currently open in the piano roll; null if none.</summary>
        [Reactive] public partial Guid? PianoRollOpenPartId { get; set; }
        /// <summary>Piano roll viewport start in part-local ticks.</summary>
        [Reactive] public partial double PianoRollViewTickOffset { get; set; }
        /// <summary>Piano roll viewport width in part-local ticks.</summary>
        [Reactive] public partial double PianoRollViewViewportTicks { get; set; }
        public double ViewportTicks => viewportTicks.Value;
        public double ViewportTracks => viewportTracks.Value;
        public double SmallChangeX => smallChangeX.Value;
        public double SmallChangeY => smallChangeY.Value;
        public double HScrollBarMax => Math.Max(0, TickCount - ViewportTicks);
        public double VScrollBarMax => Math.Max(0, TrackCount - ViewportTracks);
        public ObservableCollectionExtended<Guid> PartIds { get; } = new ObservableCollectionExtended<Guid>();
        public ObservableCollectionExtended<Guid> TrackIds { get; } = new ObservableCollectionExtended<Guid>();

        // There are two kinds of values here. Let's call them PlayPosX values and TickOffset values.
        // Bounds.Width (which binds to the TrackBackground control) belongs to the former, and
        // ViewportTicks (which binds to the horizontal scroll bar) belongs to the latter. Remember
        // these two categories, and when you're reading the auto-scroll-related code, try to figure
        // out which category each value falls into. If you do so, you will find reading that part of
        // the code easier.
        //
        // ViewportTicks and Bounds.Width are chosen here to calculate the ratio between these two
        // kinds of values.
        //
        // These values could be better named so as to make the code more readable.
        private double playPosXToTickOffset => Bounds.Width != 0 ? ViewportTicks / Bounds.Width : 0;

        private readonly ObservableAsPropertyHelper<double> viewportTicks;
        private readonly ObservableAsPropertyHelper<double> viewportTracks;
        private readonly ObservableAsPropertyHelper<double> smallChangeX;
        private readonly ObservableAsPropertyHelper<double> smallChangeY;

        private readonly HashSet<Guid> selectedPartIds = new HashSet<Guid>();
        private readonly HashSet<Guid> selectedTrackIds = new HashSet<Guid>();
        private readonly HashSet<Guid> tempSelectedPartIds = new HashSet<Guid>();

        public IReadOnlySet<Guid> SelectedPartIds => selectedPartIds;
        public IReadOnlySet<Guid> SelectedTrackIds => selectedTrackIds;

        public TracksViewModel() {
            viewportTicks = this.WhenAnyValue(x => x.Bounds, x => x.TickWidth)
                .Select(v => v.Item1.Width / v.Item2)
                .ToProperty(this, x => x.ViewportTicks);
            viewportTracks = this.WhenAnyValue(x => x.Bounds, x => x.TrackHeight)
                .Select(v => v.Item1.Height / v.Item2)
                .ToProperty(this, x => x.ViewportTracks);
            smallChangeX = this.WhenAnyValue(x => x.ViewportTicks)
                .Select(w => w / 8)
                .ToProperty(this, x => x.SmallChangeX);
            smallChangeY = this.WhenAnyValue(x => x.ViewportTracks)
                .Select(h => h / 8)
                .ToProperty(this, x => x.SmallChangeY);
            this.WhenAnyValue(x => x.Bounds)
                .Subscribe(_ => {
                    OnXZoomed(new Point(), 0);
                    OnYZoomed(new Point(), 0);
                });

            this.WhenAnyValue(x => x.TickWidth)
                .Subscribe(tickWidth => {
                    UpdateSnapDiv();
                    SetPlayPos(DocManager.Inst.playPosTick, false);
                });
            this.WhenAnyValue(x => x.TickOffset)
                .Subscribe(tickOffset => {
                    SetPlayPos(DocManager.Inst.playPosTick, false);
                });

            TickWidth = ViewConstants.TickWidthDefault;
            TrackHeight = ViewConstants.TrackHeightDefault;
            Notify();

            MessageBus.Current.Listen<PianoRollOpenPartChangedEvent>()
                .Subscribe(e => {
                    PianoRollOpenPartId = e.PartId;
                });

            MessageBus.Current.Listen<PianoRollViewportChangedEvent>()
                .Subscribe(e => {
                    PianoRollViewTickOffset = e.TickOffset;
                    PianoRollViewViewportTicks = e.ViewportTicks;
                });

            DocManager.Inst.AddSubscriber(this);
        }

        private void UpdateSnapDiv() {
            int resolution = DocManager.Inst.ProjectDoc.Resolution;
            MusicMath.GetSnapUnit(
                resolution,
                ViewConstants.PianoRollMinTicklineWidth / TickWidth,
                false,
                out int ticks,
                out int div);
            SnapDiv = div;
            int snapUnit = resolution * 4 / SnapDiv;
            while (snapUnit * TickWidth < ViewConstants.MinTicklineWidth) {
                snapUnit *= 2; // Avoid drawing too dense.
            }
            SnapUnit = snapUnit;
        }

        public void OnXZoomed(Point position, double delta) {
            bool recenter = true;
            if (TickOffset == 0 && position.X < 0.1) {
                recenter = false;
            }
            double center = TickOffset + position.X * ViewportTicks;
            double tickWidth = TickWidth * (1.0 + delta * 2);
            tickWidth = Math.Clamp(tickWidth, ViewConstants.TickWidthMin, ViewConstants.TickWidthMax);
            tickWidth = Math.Max(tickWidth, Bounds.Width / TickCount);
            TickWidth = tickWidth;
            double tickOffset = recenter
                    ? center - position.X * ViewportTicks
                    : TickOffset;
            TickOffset = Math.Clamp(tickOffset, 0, HScrollBarMax);
            Notify();
        }

        public void OnYZoomed(Point position, double delta) {
            SetTrackHeight(TrackHeight + Math.Sign(delta) * ViewConstants.TrackHeightDelta);
        }

        public void SetTrackHeight(double trackHeight) {
            trackHeight = Math.Clamp(trackHeight, ViewConstants.TrackHeightMin, ViewConstants.TrackHeightMax);
            trackHeight = Math.Max(trackHeight, TrackCount);
            TrackHeight = trackHeight;
            TrackOffset = Math.Clamp(TrackOffset, 0, VScrollBarMax);
            Notify();
        }

        private void Notify() {
            this.RaisePropertyChanged(nameof(TickCount));
            this.RaisePropertyChanged(nameof(HScrollBarMax));
            this.RaisePropertyChanged(nameof(ViewportTicks));
            this.RaisePropertyChanged(nameof(TrackCount));
            this.RaisePropertyChanged(nameof(VScrollBarMax));
            this.RaisePropertyChanged(nameof(ViewportTracks));
        }

        public int PointToTick(Point point) {
            return (int)(point.X / TickWidth + TickOffset);
        }

        public void TickToLineTick(int tick, out int left, out int right) {
            if(tick < 0 || SnapUnit <= 0){
                left = right = 0;
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            double minLineTick = ViewConstants.MinTicklineWidth / TickWidth;
            var timeSig = doc.TimeAxis.TimeSignatureAtTick(tick);
            doc.TimeAxis.TickPosToBarBeat(tick, out int bar, out int beat, out int remainingTicks);
            int barTick = doc.TimeAxis.BarBeatToTickPos(bar, 0);
            int nextBarTick = doc.TimeAxis.BarBeatToTickPos(bar + 1, 0);
            int ticksPerBeat = doc.Resolution * 4 * timeSig.BeatPerBar / timeSig.BeatUnit;
            int ticksPerLine = SnapUnit;
            if (ticksPerBeat < SnapUnit) {
                ticksPerLine = ticksPerBeat;
            } else if (ticksPerBeat % SnapUnit != 0) {
                if (ticksPerBeat > minLineTick) {
                    ticksPerLine = ticksPerBeat;
                } else {
                    ticksPerLine = nextBarTick - barTick;
                }
            }
            left = barTick + (tick - barTick) / ticksPerLine * ticksPerLine;
            right = left + ticksPerLine;
        }

        public void PointToLineTick(Point point, out int left, out int right) {
            int tick = PointToTick(point);
            TickToLineTick(tick, out left, out right);
        }

        public int PointToTrackNo(Point point) {
            return (int)(point.Y / TrackHeight + TrackOffset);
        }

        public Point TickTrackToPoint(int tick, int trackNo) {
            return new Point(
                (tick - TickOffset) * TickWidth,
                (trackNo - TrackOffset) * TrackHeight);
        }

        public Size TickTrackToSize(int ticks, int tracks) {
            return new Size(ticks * TickWidth, tracks * TrackHeight);
        }

        public void AddTrack() {
            var doc = DocManager.Inst.ProjectDoc;
            int trackNo = doc.Tracks.Length;
            var newTrack = Core.Doc.TrackDoc.CreateDefault(doc, trackNo);
            DocManager.Inst.StartUndoGroup("command.track.add");
            DocManager.Inst.ExecuteCmd(new AddTrackCommand(newTrack, trackNo));
            DocManager.Inst.EndUndoGroup();
        }

        public Guid? MaybeAddPart(Point point) {
            int trackNo = PointToTrackNo(point);
            var doc = DocManager.Inst.ProjectDoc;
            if (trackNo < 0 || trackNo >= doc.Tracks.Length) {
                return null;
            }
            PointToLineTick(point, out int left, out int right);
            doc.TimeAxis.TickPosToBarBeat(left, out int bar, out int beat, out int remainingTicks);
            var durTick = doc.TimeAxis.BarBeatToTickPos(bar + 4, beat) + remainingTicks - left;
            var partDoc = new Core.Doc.VoicePartDoc(
                Id: Guid.NewGuid(),
                Name: "New Part",
                Comment: string.Empty,
                TrackNo: trackNo,
                Position: left,
                Duration: durTick,
                Notes: System.Collections.Immutable.ImmutableArray<Core.Doc.NoteDoc>.Empty,
                Curves: System.Collections.Immutable.ImmutableArray<Core.Doc.CurveDoc>.Empty,
                MaskedCurves: System.Collections.Immutable.ImmutableArray<Core.Doc.MaskedCurveDoc>.Empty);
            DocManager.Inst.StartUndoGroup("command.part.add");
            DocManager.Inst.ExecuteCmd(new AddPartCommand(partDoc));
            DocManager.Inst.EndUndoGroup();
            return partDoc.Id;
        }

        public void DeselectParts() {
            selectedPartIds.Clear();
            tempSelectedPartIds.Clear();
            MessageBus.Current.SendMessage(
                new PartsSelectionEvent(Array.Empty<Guid>(), Array.Empty<Guid>()));
        }

        public void DeselectTracks() {
            selectedTrackIds.Clear();
            MessageBus.Current.SendMessage(new TrackSelectionEvent(Array.Empty<Guid>()));
        }

        public void SelectTrack(Guid trackId) {
            if (selectedTrackIds.Count == 1 && selectedTrackIds.Contains(trackId)) {
                return;
            }
            selectedTrackIds.Clear();
            selectedTrackIds.Add(trackId);
            MessageBus.Current.SendMessage(new TrackSelectionEvent(selectedTrackIds));
        }

        public void ToggleSelectTrack(Guid trackId) {
            if (!selectedTrackIds.Remove(trackId)) {
                selectedTrackIds.Add(trackId);
            }
            MessageBus.Current.SendMessage(new TrackSelectionEvent(selectedTrackIds));
        }

        public void SelectTracksUntil(Guid trackId) {
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetTrack(trackId, out var target)) {
                return;
            }
            int? minTrackNo = null;
            for (int i = 0; i < doc.Tracks.Length; i++) {
                if (selectedTrackIds.Contains(doc.Tracks[i].Id)) {
                    minTrackNo = minTrackNo.HasValue ? Math.Min(minTrackNo.Value, doc.Tracks[i].TrackNo) : doc.Tracks[i].TrackNo;
                }
            }
            if (!minTrackNo.HasValue) {
                SelectTrack(trackId);
                return;
            }
            int start = minTrackNo.Value;
            int end = target.TrackNo;
            if (start > end) {
                (start, end) = (end, start);
            }
            selectedTrackIds.Clear();
            for (int i = 0; i < doc.Tracks.Length; i++) {
                if (start <= doc.Tracks[i].TrackNo && doc.Tracks[i].TrackNo <= end) {
                    selectedTrackIds.Add(doc.Tracks[i].Id);
                }
            }
            MessageBus.Current.SendMessage(new TrackSelectionEvent(selectedTrackIds));
        }

        public void SelectPart(Guid partId) {
            tempSelectedPartIds.Clear();
            selectedPartIds.Add(partId);
            MessageBus.Current.SendMessage(
                new PartsSelectionEvent(selectedPartIds, Array.Empty<Guid>()));
        }

        public void SelectAllParts() {
            var doc = DocManager.Inst.ProjectDoc;
            DeselectParts();
            for (int i = 0; i < doc.Parts.Length; i++) {
                selectedPartIds.Add(doc.Parts[i].Id);
            }
            MessageBus.Current.SendMessage(
                new PartsSelectionEvent(selectedPartIds, Array.Empty<Guid>()));
        }

        public void TempSelectParts(int x0, int x1, int y0, int y1) {
            var doc = DocManager.Inst.ProjectDoc;
            tempSelectedPartIds.Clear();
            for (int i = 0; i < doc.Parts.Length; i++) {
                var part = doc.Parts[i];
                if (part.End > x0 && part.Position < x1 && part.TrackNo >= y0 && part.TrackNo < y1) {
                    tempSelectedPartIds.Add(part.Id);
                }
            }
            MessageBus.Current.SendMessage(
                new PartsSelectionEvent(selectedPartIds, tempSelectedPartIds));
        }

        public void CommitTempSelectParts() {
            selectedPartIds.UnionWith(tempSelectedPartIds);
            tempSelectedPartIds.Clear();
            MessageBus.Current.SendMessage(
                new PartsSelectionEvent(selectedPartIds, Array.Empty<Guid>()));
        }

        public void DeleteSelectedParts() {
            if (selectedPartIds.Count <= 0) {
                return;
            }
            var toDelete = selectedPartIds.ToArray();
            DocManager.Inst.StartUndoGroup("command.part.delete");
            foreach (var partId in toDelete) {
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(partId));
            }
            DocManager.Inst.EndUndoGroup();
            DeselectParts();
        }

        public void CopyParts() {
            var doc = DocManager.Inst.ProjectDoc;
            var selectedParts = doc.Parts.Where(p => selectedPartIds.Contains(p.Id)).ToList();
            if (selectedParts.Count > 0) {
                DocManager.Inst.PartsClipboard = selectedParts;
            }
        }

        public void CutParts() {
            var doc = DocManager.Inst.ProjectDoc;
            var toRemove = doc.Parts.Where(p => selectedPartIds.Contains(p.Id)).ToList();
            if (toRemove.Count > 0) {
                DocManager.Inst.PartsClipboard = toRemove;
                DocManager.Inst.StartUndoGroup("command.part.delete");
                selectedPartIds.Clear();
                foreach (var part in toRemove) {
                    DocManager.Inst.ExecuteCmd(new RemovePartCommand(part.Id));
                }
                DocManager.Inst.EndUndoGroup();
            }
        }

        public void PasteParts() {
            if (DocManager.Inst.PartsClipboard == null || DocManager.Inst.PartsClipboard.Count == 0) {
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            var sourceParts = DocManager.Inst.PartsClipboard
                .OrderBy(part => part.TrackNo).ToList();
            int newTrackNo = doc.Parts.Length > 0 ? doc.Parts.Max(part => part.TrackNo) : -1;
            int oldTrackNo = -1;
            var pastedParts = new List<(Core.Doc.PartDoc NewPart, Guid SourceId)>(sourceParts.Count);
            foreach (var part in sourceParts) {
                if (part.TrackNo > oldTrackNo) {
                    oldTrackNo = part.TrackNo;
                    newTrackNo++;
                }
                Core.Doc.PartDoc cloned;
                if (part is Core.Doc.VoicePartDoc vp) {
                    var notes = System.Collections.Immutable.ImmutableArray.CreateBuilder<Core.Doc.NoteDoc>(vp.Notes.Length);
                    for (int i = 0; i < vp.Notes.Length; i++) {
                        notes.Add(vp.Notes[i] with { Id = Guid.NewGuid() });
                    }
                    cloned = vp with { Id = Guid.NewGuid(), TrackNo = newTrackNo, Notes = notes.MoveToImmutable() };
                } else {
                    cloned = part with { Id = Guid.NewGuid(), TrackNo = newTrackNo };
                }
                pastedParts.Add((cloned, part.Id));
            }
            DocManager.Inst.StartUndoGroup("command.part.paste");
            int trackCount = doc.Tracks.Length;
            while (trackCount <= newTrackNo) {
                var newTrack = Core.Doc.TrackDoc.CreateDefault(DocManager.Inst.ProjectDoc, trackCount);
                DocManager.Inst.ExecuteCmd(new AddTrackCommand(newTrack, trackCount));
                trackCount++;
            }
            foreach (var (cloned, sourceId) in pastedParts) {
                DocManager.Inst.ExecuteCmd(new AddPartCommand(cloned));
                if (cloned is Core.Doc.WavePartDoc &&
                    Core.Execution.AppSession.Current.WorkGraph.TryGetWaveData(sourceId, out var existingWave) && existingWave != null) {
                    Core.Execution.AppSession.Current.WorkGraph.PublishWaveData(new Core.WorkGraph.WavePartData(
                        cloned.Id, existingWave.Key, existingWave.SampleRate, existingWave.Channels,
                        existingWave.Samples, existingWave.Peaks, existingWave.Missing));
                }
            }
            DocManager.Inst.EndUndoGroup();
            DeselectParts();
            foreach (var (cloned, _) in pastedParts) {
                selectedPartIds.Add(cloned.Id);
            }
            MessageBus.Current.SendMessage(
                new PartsSelectionEvent(selectedPartIds, Array.Empty<Guid>()));
        }


        private void SetPlayPos(int tick, bool waitingRendering) {
            PlayPosWaitingRendering = waitingRendering;
            if (waitingRendering) {
                return;
            }
            PlayPosX = TickTrackToPoint(tick, 0).X;
            UpdateHighlight();
        }

        private void UpdateHighlight() {
            if (DocManager.Inst.rangeEndTick > DocManager.Inst.rangeStartTick) {
                int left = DocManager.Inst.rangeStartTick;
                int right = DocManager.Inst.rangeEndTick;
                PlayPosHighlightX = TickTrackToPoint(left, 0).X;
                PlayPosHighlightWidth = (right - left) * TickWidth;
            } else {
                TickToLineTick((int)(PlayPosX / TickWidth + TickOffset), out int left, out int right);
                PlayPosHighlightX = TickTrackToPoint(left, 0).X;
                PlayPosHighlightWidth = (right - left) * TickWidth;
            }
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is NoteCommand noteCommand) {
                if (noteCommand is ResizeNoteCommand || noteCommand is AddNoteCommand || noteCommand is MoveNoteCommand) {
                    MessageBus.Current.SendMessage(new PartRefreshEvent(noteCommand.PartId));
                }
                MessageBus.Current.SendMessage(new PartRedrawEvent(noteCommand.PartId));
            } else if (cmd is PartCommand partCommand) {
                if (partCommand is AddPartCommand) {
                    if (!isUndo) {
                        PartIds.Add(partCommand.PartId);
                    } else {
                        PartIds.Remove(partCommand.PartId);
                        selectedPartIds.Remove(partCommand.PartId);
                    }
                } else if (partCommand is RemovePartCommand) {
                    if (!isUndo) {
                        PartIds.Remove(partCommand.PartId);
                        selectedPartIds.Remove(partCommand.PartId);
                    } else {
                        PartIds.Add(partCommand.PartId);
                    }
                } else if (partCommand is ReplacePartCommand replacePart) {
                    if (!isUndo) {
                        PartIds.Remove(replacePart.PartId);
                        selectedPartIds.Remove(replacePart.PartId);
                        PartIds.Add(replacePart.NewPartId);
                    } else {
                        PartIds.Remove(replacePart.NewPartId);
                        selectedPartIds.Remove(replacePart.NewPartId);
                        PartIds.Add(replacePart.PartId);
                    }
                }
                MessageBus.Current.SendMessage(new PartRefreshEvent(partCommand.PartId));
                Notify();
            } else if (cmd is TrackCommand) {
                if (cmd is AddTrackCommand addTrack) {
                    if (!isUndo) {
                        TrackIds.Add(addTrack.TrackId);
                    } else {
                        TrackIds.Remove(addTrack.TrackId);
                        selectedTrackIds.Remove(addTrack.TrackId);
                    }
                } else if (cmd is RemoveTrackCommand removeTrack) {
                    if (!isUndo) {
                        TrackIds.Remove(removeTrack.TrackId);
                        selectedTrackIds.Remove(removeTrack.TrackId);
                        foreach (var partId in removeTrack.RemovedPartIds) {
                            PartIds.Remove(partId);
                            selectedPartIds.Remove(partId);
                            if (PianoRollOpenPartId == partId) {
                                PianoRollOpenPartId = null;
                            }
                        }
                    } else {
                        TrackIds.Add(removeTrack.TrackId);
                        foreach (var partId in removeTrack.RemovedPartIds) {
                            if (!PartIds.Contains(partId)) {
                                PartIds.Add(partId);
                            }
                        }
                    }
                    MessageBus.Current.SendMessage(new PartsSelectionEvent(selectedPartIds, tempSelectedPartIds));
                }
                Notify();
                MessageBus.Current.SendMessage(new TracksRefreshEvent());
                MessageBus.Current.SendMessage(new TrackSelectionEvent(selectedTrackIds));
            } else if (cmd is UNotification) {
                if (cmd is LoadProjectNotification) {
                    PartIds.Clear();
                    PartIds.AddRange(DocManager.Inst.ProjectDoc.Parts.Select(p => p.Id));
                    TrackIds.Clear();
                    TrackIds.AddRange(DocManager.Inst.ProjectDoc.Tracks.Select(t => t.Id));
                    selectedPartIds.Clear();
                    tempSelectedPartIds.Clear();
                    selectedTrackIds.Clear();
                    PianoRollOpenPartId = null;
                    MessageBus.Current.SendMessage(new TracksRefreshEvent());
                    MessageBus.Current.SendMessage(new TrackSelectionEvent(Array.Empty<Guid>()));
                } else if (cmd is ValidateProjectNotification) {
                    var doc = DocManager.Inst.ProjectDoc;
                    SyncTrackAndPartIds(doc);
                    var docParts = doc.Parts;
                    for (int i = 0; i < docParts.Length; i++) {
                        MessageBus.Current.SendMessage(new PartRefreshEvent(docParts[i].Id));
                    }
                } else if (cmd is SetPlayPosTickNotification setPlayPosTick) {
                    SetPlayPos(setPlayPosTick.playPosTick, setPlayPosTick.waitingRendering);
                    if (!setPlayPosTick.pause || Preferences.Default.LockStartTime == 1) {
                        MaybeAutoScroll();
                    }
                } else if (cmd is SetRangeSelectionNotification) {
                    UpdateHighlight();
                } else if (cmd is LoadPartNotification loadPartNotif) {
                    var partId = loadPartNotif.PartId;
                    if (selectedPartIds.Count != 1 || !selectedPartIds.Contains(partId)) {
                        DeselectParts();
                        SelectPart(partId);
                    }
                    var doc = DocManager.Inst.ProjectDoc;
                    if (doc.TryGetPart(partId, out var loadedPart) && doc.GetTrackByNo(loadedPart.TrackNo) is { } loadedTrack) {
                        SelectTrack(loadedTrack.Id);
                    }
                }
                Notify();
            }
        }

        private void SyncTrackAndPartIds(Core.Doc.ProjectDoc doc) {
            bool tracksMatch = TrackIds.Count == doc.Tracks.Length;
            if (tracksMatch) {
                for (int i = 0; i < doc.Tracks.Length; i++) {
                    if (TrackIds[i] != doc.Tracks[i].Id) {
                        tracksMatch = false;
                        break;
                    }
                }
            }
            bool partsMatch = PartIds.Count == doc.Parts.Length;
            if (partsMatch) {
                for (int i = 0; i < doc.Parts.Length; i++) {
                    if (PartIds[i] != doc.Parts[i].Id) {
                        partsMatch = false;
                        break;
                    }
                }
            }
            if (!tracksMatch) {
                TrackIds.Clear();
                TrackIds.AddRange(doc.Tracks.Select(t => t.Id));
                var validTracks = doc.Tracks.Select(t => t.Id).ToHashSet();
                selectedTrackIds.RemoveWhere(id => !validTracks.Contains(id));
                MessageBus.Current.SendMessage(new TracksRefreshEvent());
                MessageBus.Current.SendMessage(new TrackSelectionEvent(selectedTrackIds));
            }
            if (!partsMatch) {
                PartIds.Clear();
                PartIds.AddRange(doc.Parts.Select(p => p.Id));
                var validParts = doc.Parts.Select(p => p.Id).ToHashSet();
                selectedPartIds.RemoveWhere(id => !validParts.Contains(id));
                tempSelectedPartIds.RemoveWhere(id => !validParts.Contains(id));
                if (PianoRollOpenPartId is Guid openId && !validParts.Contains(openId)) {
                    PianoRollOpenPartId = null;
                }
                MessageBus.Current.SendMessage(new PartsSelectionEvent(selectedPartIds, tempSelectedPartIds));
            }
        }

        private void MaybeAutoScroll() {
            var autoScrollPreference = Convert.ToBoolean(Preferences.Default.PlaybackAutoScroll);
            if (autoScrollPreference) {
                AutoScroll();
            }
        }

        private void AutoScroll() {
            double scrollDelta = GetScrollValueDelta();
            TickOffset = Math.Clamp(TickOffset + scrollDelta, 0, HScrollBarMax);
        }

        private double GetScrollValueDelta() {
            var pageScroll = Preferences.Default.PlaybackAutoScroll == 2;
            if (pageScroll) {
                return GetPageScrollScrollValueDelta();
            }
            return GetStationaryCursorScrollValueDelta();
        }

        private double GetStationaryCursorScrollValueDelta() {
            double rightMargin = Preferences.Default.PlayPosMarkerMargin * Bounds.Width;
            if (PlayPosX > rightMargin) {
                return (PlayPosX - rightMargin) * playPosXToTickOffset;
            } else if (PlayPosX < 0) {
                return PlayPosX * playPosXToTickOffset;
            }
            return 0;
        }

        private double GetPageScrollScrollValueDelta() {
            double leftMargin = (1 - Preferences.Default.PlayPosMarkerMargin) * Bounds.Width;
            if (PlayPosX > Bounds.Width) {
                return (Bounds.Width - leftMargin) * playPosXToTickOffset;
            } else if (PlayPosX < 0) {
                return (PlayPosX - leftMargin) * playPosXToTickOffset;
            }
            return 0;
        }
    }
}

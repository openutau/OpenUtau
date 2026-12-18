using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public abstract class TrackCommand : DocEditCommand {
        public UProject? project;
        public UTrack? track;
        public Guid TrackId { get; protected set; }
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
        };
    }

    public class AddTrackCommand : TrackCommand {
        private readonly TrackDoc? trackDocInput;
        private readonly int insertAtOverride = -1;

        public AddTrackCommand(UProject project, UTrack track) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
        }
        public AddTrackCommand(TrackDoc trackDoc, int insertAt = -1) {
            trackDocInput = trackDoc;
            insertAtOverride = insertAt;
            TrackId = trackDoc.Id;
        }
        public override string ToString() => "Add track";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (trackDocInput != null) {
                var td = trackDocInput;
                if (td.Id == Guid.Empty || doc.Tracks.Any(t => t.Id == td.Id)) {
                    td = td with { Id = Guid.NewGuid() };
                }
                TrackId = td.Id;
                int targetIndex = insertAtOverride >= 0 ? insertAtOverride : td.TrackNo;
                int insertAt = targetIndex >= 0 && targetIndex < doc.Tracks.Length
                    ? targetIndex
                    : doc.Tracks.Length;
                return ProjectDocReducers.InsertTrack(doc, td with { TrackNo = insertAt }, insertAt);
            }
            if (doc.Tracks.Any(t => t.Id == track!.Id)) {
                track!.Id = Guid.NewGuid();
            }
            TrackId = track!.Id;
            int mutInsertAt = track.TrackNo >= 0 && track.TrackNo < doc.Tracks.Length
                ? track.TrackNo
                : doc.Tracks.Length;
            var trackDoc = MutableProjectBridge.FromMutable(track, mutInsertAt);
            return ProjectDocReducers.InsertTrack(doc, trackDoc, mutInsertAt);
        }
    }

    public class RemoveTrackCommand : TrackCommand {
        public List<UPart> removedParts = new List<UPart>();
        public List<Guid> RemovedPartIds { get; } = new List<Guid>();
        public RemoveTrackCommand(UProject project, UTrack track) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            foreach (var part in project.parts) {
                if (part.trackNo == track.TrackNo) {
                    removedParts.Add(part);
                    RemovedPartIds.Add(part.Id);
                }
            }
        }
        public RemoveTrackCommand(Guid trackId) {
            TrackId = trackId;
        }
        public override string ToString() => "Remove track";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (RemovedPartIds.Count == 0 && doc.TryGetTrack(TrackId, out var td)) {
                for (int i = 0; i < doc.Parts.Length; i++) {
                    if (doc.Parts[i].TrackNo == td.TrackNo) {
                        RemovedPartIds.Add(doc.Parts[i].Id);
                    }
                }
            }
            return ProjectDocReducers.RemoveTrack(doc, TrackId);
        }
    }

    public class MoveTrackCommand : TrackCommand {
        public readonly int index;
        public MoveTrackCommand(UProject project, UTrack track, bool up) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            index = track.TrackNo + (up ? -1 : 0);
        }
        public MoveTrackCommand(Guid trackId, int trackNo, bool up) {
            TrackId = trackId;
            index = trackNo + (up ? -1 : 0);
        }
        public override string ToString() => "Move track";
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.SwapTracks(doc, index, index + 1);
    }

    public class SetTrackNoCommand : TrackCommand {
        public readonly int oldIndex;
        public readonly int newIndex;
        public SetTrackNoCommand(UProject project, UTrack track, int idx) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            newIndex = idx;
            oldIndex = track.TrackNo;
        }
        public SetTrackNoCommand(Guid trackId, int oldIndex, int newIndex) {
            TrackId = trackId;
            this.oldIndex = oldIndex;
            this.newIndex = newIndex;
        }
        public override string ToString() => "Set track number";
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.MoveTrack(doc, oldIndex, newIndex);
    }

    public class RenameTrackCommand : TrackCommand {
        readonly string newName;
        public RenameTrackCommand(UProject project, UTrack track, string name) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            newName = name;
        }
        public RenameTrackCommand(Guid trackId, string name) {
            TrackId = trackId;
            newName = name;
        }
        public override string ToString() => "Rename track";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateTrack(doc, TrackId, t => t.TrackName == newName ? t : t with { TrackName = newName });
    }

    public class ChangeTrackColorCommand : TrackCommand {
        readonly string newName;
        public ChangeTrackColorCommand(UProject project, UTrack track, string colorName) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            newName = colorName;
        }
        public ChangeTrackColorCommand(Guid trackId, string colorName) {
            TrackId = trackId;
            newName = colorName;
        }
        public override string ToString() => "Change track color";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateTrack(doc, TrackId, t => t.TrackColor == newName ? t : t with { TrackColor = newName });
    }

    public class TrackChangeSingerCommand : TrackCommand {
        readonly USinger? newSinger;
        public TrackChangeSingerCommand(UProject project, UTrack track, USinger newSinger) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            this.newSinger = newSinger;
        }
        public TrackChangeSingerCommand(Guid trackId, USinger? newSinger) {
            TrackId = trackId;
            this.newSinger = newSinger;
        }
        public override string ToString() => "Change singer";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            string? singerId = newSinger?.Id;
            return ProjectDocReducers.UpdateTrack(doc, TrackId, t => t.SingerId == singerId ? t : t with { SingerId = singerId });
        }
    }

    public class TrackChangePhonemizerCommand : TrackCommand {
        readonly Phonemizer? newPhonemizer;
        readonly string? newPhonemizerId;
        public TrackChangePhonemizerCommand(UProject project, UTrack track, Phonemizer newPhonemizer) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            this.newPhonemizer = newPhonemizer;
            newPhonemizerId = newPhonemizer?.Id;
        }
        public TrackChangePhonemizerCommand(Guid trackId, string? phonemizerId) {
            TrackId = trackId;
            newPhonemizerId = phonemizerId;
        }
        public override string ToString() => "Change phonemizer";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            return ProjectDocReducers.UpdateTrack(doc, TrackId,
                t => t.PhonemizerName == newPhonemizerId ? t : t with { PhonemizerName = newPhonemizerId });
        }
    }

    public class TrackChangeRenderSettingCommand : TrackCommand {
        public RenderSettingsDoc NewSettings { get; }
        public TrackChangeRenderSettingCommand(UProject project, UTrack track, URenderSettings newSettings) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            NewSettings = new RenderSettingsDoc(newSettings.renderer, newSettings.resampler, newSettings.wavtool);
        }
        public TrackChangeRenderSettingCommand(Guid trackId, RenderSettingsDoc newSettings) {
            TrackId = trackId;
            NewSettings = newSettings;
        }
        public override string ToString() => "Change render setting";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateTrack(doc, TrackId,
                t => t.RendererSettings.Equals(NewSettings) ? t : t with { RendererSettings = NewSettings });
    }
}

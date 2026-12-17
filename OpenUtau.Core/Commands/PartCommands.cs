using System;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public abstract class PartCommand : DocEditCommand {
        public readonly UProject? project;
        public readonly UPart? part;
        public Guid PartId { get; protected set; }
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
        };
        public PartCommand(UProject project, UPart part) {
            this.project = project;
            this.part = part;
            PartId = part.Id;
        }
        protected PartCommand(Guid partId) {
            PartId = partId;
        }
    }

    public class AddPartCommand : PartCommand {
        public AddPartCommand(UProject project, UPart part) : base(project, part) { }
        public override string ToString() => "Add part";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (doc.Parts.Any(other => other.Id == part!.Id)) {
                part!.Id = Guid.NewGuid();
            }
            PartId = part!.Id;
            if (part is UVoicePart voicePart) {
                project!.EnsureUniqueNoteIds(voicePart.notes);
                MutableProjectBridge.RegisterNoteInstances(project, voicePart.notes);
            }
            MutableProjectBridge.RegisterPartInstance(project!, part);
            return ProjectDocReducers.AddPart(doc, MutableProjectBridge.FromMutable(part));
        }
    }

    public class RemovePartCommand : PartCommand {
        public RemovePartCommand(UProject project, UPart part) : base(project, part) { }
        public RemovePartCommand(Guid partId) : base(partId) { }
        public override string ToString() => "Remove parts";
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.RemovePart(doc, PartId);
    }

    public class MovePartCommand : PartCommand {
        public readonly int newPos;
        public readonly int newTrackNo;
        public MovePartCommand(UProject project, UPart part, int position, int trackNo) : base(project, part) {
            newPos = position;
            newTrackNo = trackNo;
        }
        public MovePartCommand(Guid partId, int position, int trackNo) : base(partId) {
            newPos = position;
            newTrackNo = trackNo;
        }
        public override string ToString() => "Move parts";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.MovePart(doc, PartId, newPos, newTrackNo);
    }

    public class ResizeVoicePartCommand : PartCommand {
        public readonly new UVoicePart? part;
        readonly int deltaDur;
        readonly bool fromStart;
        public ResizeVoicePartCommand(UProject project, UVoicePart part, int deltaDur, bool fromStart) : base(project, part) {
            this.part = part;
            this.deltaDur = deltaDur;
            this.fromStart = fromStart;
        }
        public ResizeVoicePartCommand(Guid partId, int deltaDur, bool fromStart) : base(partId) {
            this.deltaDur = deltaDur;
            this.fromStart = fromStart;
        }
        public override string ToString() => "Change parts duration";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.ResizeVoicePart(doc, PartId, deltaDur, fromStart);
    }

    public class ResizeWavePartCommand : PartCommand {
        public readonly new UWavePart? part;
        readonly int deltaDur;
        readonly bool fromStart;
        public ResizeWavePartCommand(UProject project, UWavePart part, int deltaDur, bool fromStart) : base(project, part) {
            this.part = part;
            this.deltaDur = deltaDur;
            this.fromStart = fromStart;
        }
        public ResizeWavePartCommand(Guid partId, int deltaDur, bool fromStart) : base(partId) {
            this.deltaDur = deltaDur;
            this.fromStart = fromStart;
        }
        public override string ToString() => "Change parts duration";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateWavePart(doc, PartId, wp =>
                fromStart
                    ? wp with { Position = wp.Position - deltaDur, Duration = Math.Max(0, wp.Duration + deltaDur), Skip = wp.Skip - deltaDur }
                    : wp with { Duration = Math.Max(0, wp.Duration + deltaDur), Trim = wp.Trim - deltaDur });
    }

    public class PartFadeInCommand : PartCommand {
        public readonly new UWavePart? part;
        readonly int fadeTick;
        public PartFadeInCommand(UProject project, UWavePart part, int fadeTick) : base(project, part) {
            this.part = part;
            this.fadeTick = fadeTick;
        }
        public PartFadeInCommand(Guid partId, int fadeTick) : base(partId) {
            this.fadeTick = fadeTick;
        }
        public override string ToString() => "Fade in part";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateWavePart(doc, PartId,
                wp => wp.FadeIn == fadeTick ? wp : wp with { FadeIn = fadeTick });
    }

    public class PartFadeOutCommand : PartCommand {
        public readonly new UWavePart? part;
        readonly int fadeTick;
        public PartFadeOutCommand(UProject project, UWavePart part, int fadeTick) : base(project, part) {
            this.part = part;
            this.fadeTick = fadeTick;
        }
        public PartFadeOutCommand(Guid partId, int fadeTick) : base(partId) {
            this.fadeTick = fadeTick;
        }
        public override string ToString() => "Fade out part";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateWavePart(doc, PartId,
                wp => wp.FadeOut == fadeTick ? wp : wp with { FadeOut = fadeTick });
    }

    public class RenamePartCommand : PartCommand {
        readonly string newName;
        public RenamePartCommand(UProject project, UPart part, string name) : base(project, part) {
            newName = name;
        }
        public RenamePartCommand(Guid partId, string name) : base(partId) {
            newName = name;
        }
        public override string ToString() => "Rename part";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.RenamePart(doc, PartId, newName);
    }

    public class ReplacePartCommand : PartCommand {
        public readonly UPart newPart;
        public Guid NewPartId { get; private set; }
        public ReplacePartCommand(UProject project, UPart part, UPart newPart) : base(project, part) {
            this.newPart = newPart;
            NewPartId = newPart.Id;
        }
        public override string ToString() => "Replace part";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (newPart != part && doc.Parts.Any(other => other.Id == newPart.Id)) {
                newPart.Id = Guid.NewGuid();
            }
            NewPartId = newPart.Id;
            if (newPart is UVoicePart newVoice) {
                project!.EnsureUniqueNoteIds(newVoice.notes);
                MutableProjectBridge.RegisterNoteInstances(project, newVoice.notes);
            }
            MutableProjectBridge.RegisterPartInstance(project!, newPart);
            return ProjectDocReducers.ReplacePart(doc, PartId, MutableProjectBridge.FromMutable(newPart));
        }
    }
}

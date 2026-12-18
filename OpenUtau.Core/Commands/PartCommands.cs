using System;
using System.Collections.Generic;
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
            PartId = PartId,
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
        private readonly PartDoc? partDocInput;
        public AddPartCommand(UProject project, UPart part) : base(project, part) { }
        public AddPartCommand(PartDoc partDoc) : base(partDoc.Id) {
            partDocInput = partDoc;
        }
        public override string ToString() => "Add part";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (partDocInput != null) {
                var pd = partDocInput;
                if (pd.Id == Guid.Empty || doc.Parts.Any(other => other.Id == pd.Id)) {
                    pd = pd with { Id = Guid.NewGuid() };
                }
                PartId = pd.Id;
                if (pd is VoicePartDoc vp) {
                    pd = DeduplicateNoteIds(doc, vp);
                }
                return ProjectDocReducers.AddPart(doc, pd);
            }
            if (doc.Parts.Any(other => other.Id == part!.Id)) {
                part!.Id = Guid.NewGuid();
            }
            PartId = part!.Id;
            if (part is UVoicePart voicePart) {
                DeduplicateNoteIds(doc, voicePart.notes);
            }
            return ProjectDocReducers.AddPart(doc, MutableProjectBridge.FromMutable(part));
        }

        private static VoicePartDoc DeduplicateNoteIds(ProjectDoc doc, VoicePartDoc vp) {
            if (vp.Notes.IsDefaultOrEmpty) {
                return vp;
            }
            var existingIds = new HashSet<Guid>();
            for (int p = 0; p < doc.Parts.Length; p++) {
                if (doc.Parts[p] is VoicePartDoc existingVp) {
                    for (int i = 0; i < existingVp.Notes.Length; i++) {
                        existingIds.Add(existingVp.Notes[i].Id);
                    }
                }
            }
            bool changed = false;
            var builder = System.Collections.Immutable.ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
            for (int i = 0; i < vp.Notes.Length; i++) {
                var n = vp.Notes[i];
                if (n.Id == Guid.Empty || !existingIds.Add(n.Id)) {
                    Guid next;
                    do {
                        next = Guid.NewGuid();
                    } while (!existingIds.Add(next));
                    builder.Add(n with { Id = next });
                    changed = true;
                } else {
                    builder.Add(n);
                }
            }
            return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
        }

        internal static void DeduplicateNoteIds(ProjectDoc doc, IEnumerable<UNote> notes) {
            var existingIds = new HashSet<Guid>();
            for (int p = 0; p < doc.Parts.Length; p++) {
                if (doc.Parts[p] is VoicePartDoc vp) {
                    for (int i = 0; i < vp.Notes.Length; i++) {
                        existingIds.Add(vp.Notes[i].Id);
                    }
                }
            }
            foreach (var note in notes) {
                if (note.Id == Guid.Empty || !existingIds.Add(note.Id)) {
                    Guid next;
                    do {
                        next = Guid.NewGuid();
                    } while (!existingIds.Add(next));
                    note.Id = next;
                }
            }
        }
    }

    public class RemovePartCommand : PartCommand {
        public RemovePartCommand(UProject project, UPart part) : base(project, part) { }
        public RemovePartCommand(Guid partId) : base(partId) { }
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            PartId = PartId,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };
        public override string ToString() => "Remove parts";
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.RemovePart(doc, PartId);
    }

    public class MovePartCommand : PartCommand {
        public readonly int newPos;
        public readonly int newTrackNo;
        private bool skipPhonemize;
        private bool skipPhoneme;
        public bool InvalidatesRender { get; private set; } = true;

        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            PartId = PartId,
            SkipPhonemizer = skipPhonemize,
            SkipPhoneme = skipPhoneme,
        };
        public MovePartCommand(UProject project, UPart part, int position, int trackNo) : base(project, part) {
            newPos = position;
            newTrackNo = trackNo;
        }
        public MovePartCommand(Guid partId, int position, int trackNo) : base(partId) {
            newPos = position;
            newTrackNo = trackNo;
        }
        public override string ToString() => "Move parts";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (doc.TryGetPart(PartId, out var existing)) {
                if (existing is VoicePartDoc) {
                    bool trackChanged = existing.TrackNo != newTrackNo;
                    bool multiTempo = doc.TimeAxis.Tempos.Length > 1;
                    var oldTrack = doc.GetTrackByNo(existing.TrackNo);
                    var newTrack = doc.GetTrackByNo(newTrackNo);
                    bool sameRenderTrack = !trackChanged || (oldTrack != null && newTrack != null
                        && oldTrack.SingerId == newTrack.SingerId
                        && oldTrack.PhonemizerName == newTrack.PhonemizerName
                        && oldTrack.RendererSettings.Equals(newTrack.RendererSettings)
                        && oldTrack.ExpressionGraph == newTrack.ExpressionGraph
                        && oldTrack.TrackExpressions.SequenceEqual(newTrack.TrackExpressions));
                    skipPhonemize = sameRenderTrack && !multiTempo;
                    // Recompute absolute PhonemeDoc.PositionMs when a voice part moves.
                    skipPhoneme = false;
                    InvalidatesRender = !sameRenderTrack || multiTempo;
                } else {
                    skipPhonemize = true;
                    skipPhoneme = true;
                    InvalidatesRender = false;
                }
            }
            return ProjectDocReducers.MovePart(doc, PartId, newPos, newTrackNo);
        }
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
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            PartId = PartId,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };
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
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            PartId = PartId,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };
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
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            PartId = PartId,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };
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
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            PartId = PartId,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };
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
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            PartId = NewPartId,
        };
        public ReplacePartCommand(UProject project, UPart part, UPart newPart) : base(project, part) {
            this.newPart = newPart;
            NewPartId = newPart.Id;
        }
        public ReplacePartCommand(Guid partId, UPart newPart) : base(partId) {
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
                AddPartCommand.DeduplicateNoteIds(doc, newVoice.notes);
            }
            return ProjectDocReducers.ReplacePart(doc, PartId, MutableProjectBridge.FromMutable(newPart));
        }
    }
}

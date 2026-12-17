using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public abstract class TrackCommand : DocEditCommand {
        public UProject project;
        public UTrack track;
        protected override UProject? TargetProject => project;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
        };
    }

    public class AddTrackCommand : TrackCommand {
        public AddTrackCommand(UProject project, UTrack track) {
            this.project = project;
            this.track = track;
        }
        public override string ToString() => "Add track";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (doc.Tracks.Any(t => t.Id == track.Id)) {
                track.Id = Guid.NewGuid();
            }
            MutableProjectBridge.RegisterTrackInstance(project, track);
            int insertAt = track.TrackNo >= 0 && track.TrackNo < doc.Tracks.Length
                ? track.TrackNo
                : doc.Tracks.Length;
            var trackDoc = MutableProjectBridge.FromMutable(track, insertAt);
            return ProjectDocReducers.InsertTrack(doc, trackDoc, insertAt);
        }
    }

    public class RemoveTrackCommand : TrackCommand {
        public List<UPart> removedParts = new List<UPart>();
        public RemoveTrackCommand(UProject project, UTrack track) {
            this.project = project;
            this.track = track;
            foreach (var part in project.parts) {
                if (part.trackNo == track.TrackNo) {
                    removedParts.Add(part);
                }
            }
        }
        public override string ToString() => "Remove track";
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.RemoveTrack(doc, track.Id);
    }

    public class MoveTrackCommand : TrackCommand {
        public readonly int index;
        public MoveTrackCommand(UProject project, UTrack track, bool up) {
            this.project = project;
            this.track = track;
            index = track.TrackNo + (up ? -1 : 0);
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
            newIndex = idx;
            oldIndex = track.TrackNo;
        }
        public override string ToString() => "Set track number";
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.MoveTrack(doc, oldIndex, newIndex);
    }

    public class RenameTrackCommand : TrackCommand {
        readonly string newName;
        public RenameTrackCommand(UProject project, UTrack track, string name) {
            this.project = project;
            this.track = track;
            newName = name;
        }
        public override string ToString() => "Rename track";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateTrack(doc, track.Id, t => t.TrackName == newName ? t : t with { TrackName = newName });
    }

    public class ChangeTrackColorCommand : TrackCommand {
        readonly string newName;
        public ChangeTrackColorCommand(UProject project, UTrack track, string colorName) {
            this.project = project;
            this.track = track;
            newName = colorName;
        }
        public override string ToString() => "Change track color";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateTrack(doc, track.Id, t => t.TrackColor == newName ? t : t with { TrackColor = newName });
    }

    public class TrackChangeSingerCommand : TrackCommand {
        readonly USinger? newSinger;
        public TrackChangeSingerCommand(UProject project, UTrack track, USinger newSinger) {
            this.project = project;
            this.track = track;
            this.newSinger = newSinger;
        }
        public override string ToString() => "Change singer";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            MutableProjectBridge.RegisterSingerInstance(project, track.Singer);
            MutableProjectBridge.RegisterSingerInstance(project, newSinger);
            string? singerId = newSinger?.Id;
            return ProjectDocReducers.UpdateTrack(doc, track.Id, t => t.SingerId == singerId ? t : t with { SingerId = singerId });
        }
    }

    public class TrackChangePhonemizerCommand : TrackCommand {
        readonly Phonemizer? newPhonemizer;
        public TrackChangePhonemizerCommand(UProject project, UTrack track, Phonemizer newPhonemizer) {
            this.project = project;
            this.track = track;
            this.newPhonemizer = newPhonemizer;
        }
        public override string ToString() => "Change phonemizer";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            MutableProjectBridge.RegisterPhonemizerInstance(project, track.Id, track.Phonemizer);
            MutableProjectBridge.RegisterPhonemizerInstance(project, track.Id, newPhonemizer);
            string? phonemizerId = newPhonemizer?.Id;
            return ProjectDocReducers.UpdateTrack(doc, track.Id,
                t => t.PhonemizerName == phonemizerId ? t : t with { PhonemizerName = phonemizerId });
        }
    }

    public class TrackChangeRenderSettingCommand : TrackCommand {
        readonly RenderSettingsDoc newSettings;
        readonly ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>> addedExpressions;
        public TrackChangeRenderSettingCommand(UProject project, UTrack track, URenderSettings newSettings) {
            this.project = project;
            this.track = track;
            // A renderer the user explicitly selected must load now, or the
            // command is refused before any doc edit is recorded. Suggested
            // expressions are collected here as well so Reduce stays a pure
            // transform.
            var settings = newSettings.Clone();
            var added = ImmutableArray.CreateBuilder<KeyValuePair<string, ExpressionDescriptorDoc>>();
            try {
                settings.Validate(track, fallbackUnavailableRenderer: false);
                if (settings.Renderer != null && track.Singer?.Found == true) {
                    foreach (var descriptor in settings.Renderer.GetSuggestedExpressions(track.Singer, settings)
                            ?? Array.Empty<UExpressionDescriptor>()) {
                        if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.abbr)) {
                            continue;
                        }
                        if (project.expressions.Keys.Any(abbr => string.Equals(abbr, descriptor.abbr,
                                StringComparison.OrdinalIgnoreCase))) {
                            continue;
                        }
                        added.Add(new(descriptor.abbr, MutableProjectBridge.FromMutable(descriptor)));
                    }
                }
            } catch {
                if (settings.Renderer is IDisposable disposable) disposable.Dispose();
                throw;
            }
            this.newSettings = new RenderSettingsDoc(settings.renderer, settings.resampler, settings.wavtool);
            addedExpressions = added.MoveToImmutable();
        }
        public override string ToString() => "Change render setting";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var next = ProjectDocReducers.UpdateTrack(doc, track.Id,
                t => t.RendererSettings.Equals(newSettings) ? t : t with { RendererSettings = newSettings });
            if (addedExpressions.Length > 0) {
                var builder = next.Expressions.ToBuilder();
                foreach (var pair in addedExpressions) {
                    if (!builder.Any(existing => string.Equals(existing.Key, pair.Key,
                            StringComparison.OrdinalIgnoreCase))) {
                        builder.Add(pair);
                    }
                }
                next = next with { Expressions = builder.MoveToImmutable() };
            }
            return next;
        }
    }
}

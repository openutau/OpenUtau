using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Render;
using OpenUtau.Classic;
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
        private TrackDoc trackDocInput;
        private readonly int insertAtOverride = -1;

        public AddTrackCommand(TrackDoc trackDoc, int insertAt = -1) {
            trackDocInput = trackDoc;
            insertAtOverride = insertAt;
            TrackId = trackDoc.Id;
        }
        public override string ToString() => "Add track";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var td = trackDocInput;
            if (td.Id == Guid.Empty || doc.Tracks.Any(t => t.Id == td.Id)) {
                td = td with { Id = Guid.NewGuid() };
            }
            trackDocInput = td;
            TrackId = td.Id;
            int targetIndex = insertAtOverride >= 0 ? insertAtOverride : td.TrackNo;
            int insertAt = targetIndex >= 0 && targetIndex < doc.Tracks.Length
                ? targetIndex
                : doc.Tracks.Length;
            return ProjectDocReducers.InsertTrack(doc, td with { TrackNo = insertAt }, insertAt);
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
        readonly ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>> addedExpressions;

        // Explicit renderer change: the selected renderer must load now, or the
        // command is refused before any doc edit is recorded. Suggested
        // expressions are collected here as well so Reduce stays a pure
        // transform.
        public TrackChangeRenderSettingCommand(UProject project, UTrack track, URenderSettings newSettings) {
            this.project = project;
            this.track = track;
            TrackId = track.Id;
            var settings = newSettings.Clone();
            var added = ImmutableArray.CreateBuilder<KeyValuePair<string, ExpressionDescriptorDoc>>();
            IRenderer? renderer = null;
            try {
                renderer = Renderers.CreateRenderer(settings.renderer);
                if (renderer == null) {
                    throw new KeyNotFoundException(
                        $"Renderer '{settings.renderer}' is not installed.");
                }
                settings.Renderer = renderer;
                settings.renderer = Renderers.GetRendererId(renderer);
                if (renderer is ClassicRenderer) {
                    var (resamplerName, _) = Renderers.ResolveClassicTools(
                        new RenderSettingsDoc(settings.renderer, settings.resampler, settings.wavtool));
                    settings.Resampler = ToolsManager.Inst.GetResampler(resamplerName);
                }
                if (track.Singer?.Found == true) {
                    foreach (var descriptor in renderer.GetSuggestedExpressions(track.Singer, settings)
                            ?? Array.Empty<ExpressionDescriptorDoc>()) {
                        if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.Abbr)) {
                            continue;
                        }
                        if (project.expressions.Keys.Any(abbr => string.Equals(abbr, descriptor.Abbr,
                                StringComparison.OrdinalIgnoreCase))) {
                            continue;
                        }
                        added.Add(new(descriptor.Abbr, descriptor));
                    }
                }
            } catch {
                if (renderer is IDisposable disposable) disposable.Dispose();
                throw;
            }
            NewSettings = new RenderSettingsDoc(settings.renderer, settings.resampler, settings.wavtool,
                settings.rendererSettings is { Count: > 0 }
                    ? ImmutableDictionary.CreateRange(settings.rendererSettings)
                    : null);
            addedExpressions = added.ToImmutable();
        }

        // Doc-only constructor for automatic renderer switches (singer change,
        // reset to default). Load failures surface permissively through
        // Renderers.ResolveRenderer's fallback instead of refusing the edit.
        public TrackChangeRenderSettingCommand(Guid trackId, RenderSettingsDoc newSettings) {
            TrackId = trackId;
            NewSettings = newSettings;
            addedExpressions = ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>>.Empty;
        }
        public override string ToString() => "Change render setting";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var next = ProjectDocReducers.UpdateTrack(doc, TrackId,
                t => t.RendererSettings.Equals(NewSettings) ? t : t with { RendererSettings = NewSettings });
            if (addedExpressions.Length > 0) {
                var builder = next.Expressions.ToBuilder();
                foreach (var pair in addedExpressions) {
                    if (!builder.Any(existing => string.Equals(existing.Key, pair.Key,
                            StringComparison.OrdinalIgnoreCase))) {
                        builder.Add(pair);
                    }
                }
                next = next with { Expressions = builder.ToImmutable() };
            }
            return next;
        }
    }

    /// <summary>
    /// A mixer edit. It is undone like any other edit, but phonemes and phrases don't depend on it,
    /// so it skips validation; a fader drag runs one per pointer move.
    /// </summary>
    public abstract class TrackMixCommand : TrackCommand {
        public override bool SkipsValidation => true;
    }

    public class SetTrackVolumeCommand : TrackMixCommand {
        public double Volume { get; }
        public SetTrackVolumeCommand(Guid trackId, double volume) {
            TrackId = trackId;
            Volume = volume;
        }
        public override string ToString() => "Change track volume";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateTrack(doc, TrackId, t => t.Volume == Volume ? t : t with { Volume = Volume });
        // A drag's steps collapse into its last, so undo republishes one command.
        public override bool CanMerge(IList<UCommand> commands) =>
            commands.All(c => c is SetTrackVolumeCommand v && v.TrackId == TrackId);
        public override UCommand Merge(IList<UCommand> commands) => commands.Last();
    }

    public class SetTrackPanCommand : TrackMixCommand {
        public double Pan { get; }
        public SetTrackPanCommand(Guid trackId, double pan) {
            TrackId = trackId;
            Pan = pan;
        }
        public override string ToString() => "Change track pan";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateTrack(doc, TrackId, t => t.Pan == Pan ? t : t with { Pan = Pan });
        public override bool CanMerge(IList<UCommand> commands) =>
            commands.All(c => c is SetTrackPanCommand p && p.TrackId == TrackId);
        public override UCommand Merge(IList<UCommand> commands) => commands.Last();
    }

    /// <summary>Mutes, unmutes, solos or unsolos any number of tracks at once.</summary>
    public class SetTracksMuteSoloCommand : TrackMixCommand {
        readonly IReadOnlyDictionary<Guid, bool>? mutes;
        readonly IReadOnlyDictionary<Guid, bool>? solos;
        public SetTracksMuteSoloCommand(IReadOnlyDictionary<Guid, bool>? mutes, IReadOnlyDictionary<Guid, bool>? solos) {
            this.mutes = mutes;
            this.solos = solos;
            TrackId = mutes?.Keys.FirstOrDefault() ?? solos?.Keys.FirstOrDefault() ?? Guid.Empty;
        }
        public override string ToString() => solos != null ? "Solo tracks" : "Mute tracks";
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.SetTracksMuteSolo(doc, mutes, solos);
    }

    public class SetTrackMixFxCommand : TrackMixCommand {
        public MixFxDoc? MixFx { get; }
        public SetTrackMixFxCommand(Guid trackId, MixFxDoc? mixFx) {
            TrackId = trackId;
            MixFx = mixFx;
        }
        public override string ToString() => "Change track effects";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateTrack(doc, TrackId, t => Equals(t.MixFx, MixFx) ? t : t with { MixFx = MixFx });
    }
}

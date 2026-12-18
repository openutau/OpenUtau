using System;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public abstract class ProjectCommand : DocEditCommand {
        public readonly UProject? project;
        public ProjectCommand(UProject? project) {
            this.project = project;
        }
    }

    public class BpmCommand : ProjectCommand {
        public readonly double newBpm;
        public readonly double oldBpm;
        public BpmCommand(UProject? project, double bpm) : base(project) {
            newBpm = Math.Clamp(bpm, 10, 1000);
            oldBpm = project?.tempos is { Count: > 0 } ? project.tempos[0].bpm : 0;
        }
        public BpmCommand(double bpm) : this(null, bpm) { }
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.SetTempo(doc, 0, newBpm);
        public override string ToString() => $"Change BPM from {newBpm} to {oldBpm}";
    }

    public class AddTempoChangeCommand : ProjectCommand {
        protected int tick;
        protected double bpm;
        public AddTempoChangeCommand(UProject? project, int tick, double bpm) : base(project) {
            this.tick = tick;
            this.bpm = bpm;
        }
        public AddTempoChangeCommand(int tick, double bpm) : this(null, tick, bpm) { }
        protected AddTempoChangeCommand(UProject? project) : base(project) { }
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.SetTempo(doc, tick, bpm);
        public override string ToString() => $"Add tempo change {bpm} at {tick}";
    }

    public class DelTempoChangeCommand : AddTempoChangeCommand {
        public DelTempoChangeCommand(UProject? project, int tick) : base(project) {
            this.tick = tick;
            var tempo = project?.tempos?.Find(tempo => tempo.position == tick);
            bpm = tempo?.bpm ?? 0;
        }
        public DelTempoChangeCommand(int tick) : this(null, tick) { }
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.RemoveTempo(doc, tick);
        public override string ToString() => $"Del tempo change {bpm} at {tick}";
    }

    public class AddTimeSigCommand : ProjectCommand {
        protected int bar;
        protected int beatPerBar;
        protected int beatUnit;
        public AddTimeSigCommand(UProject? project, int bar, int beatPerBar, int beatUnit) : base(project) {
            this.bar = bar;
            this.beatPerBar = beatPerBar;
            this.beatUnit = beatUnit;
        }
        public AddTimeSigCommand(int bar, int beatPerBar, int beatUnit) : this(null, bar, beatPerBar, beatUnit) { }
        protected AddTimeSigCommand(UProject? project) : base(project) { }
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.SetTimeSignature(doc, bar, beatPerBar, beatUnit);
        public override string ToString() => $"Add time sig change {beatPerBar}/{beatUnit} at bar {bar}";
    }

    public class DelTimeSigCommand : AddTimeSigCommand {
        public DelTimeSigCommand(UProject? project, int bar) : base(project) {
            this.bar = bar;
            var timeSig = project?.timeSignatures?.Find(timSig => timSig.barPosition == bar);
            beatPerBar = timeSig?.beatPerBar ?? 0;
            beatUnit = timeSig?.beatUnit ?? 0;
        }
        public DelTimeSigCommand(int bar) : this(null, bar) { }
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.RemoveTimeSignature(doc, bar);
        public override string ToString() => $"Del time sig change {beatPerBar}/{beatUnit} at bar {bar}";
    }

    public class TimeSignatureCommand : ProjectCommand {
        public readonly int oldBeatPerBar;
        public readonly int oldBeatUnit;
        public readonly int newBeatPerBar;
        public readonly int newBeatUnit;
        public TimeSignatureCommand(UProject? project, int beatPerBar, int beatUnit) : base(project) {
            oldBeatPerBar = project?.timeSignatures is { Count: > 0 } ? project.timeSignatures[0].beatPerBar : 0;
            oldBeatUnit = project?.timeSignatures is { Count: > 0 } ? project.timeSignatures[0].beatUnit : 0;
            newBeatPerBar = beatPerBar;
            newBeatUnit = beatUnit;
        }
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.SetTimeSignature(doc, 0, newBeatPerBar, newBeatUnit);
        public override string ToString() => $"Change time signature for {oldBeatPerBar}/{oldBeatUnit} to {newBeatPerBar}/{newBeatUnit}";
    }

    public class KeyCommand : ProjectCommand {
        public readonly int oldKey;
        public readonly int newKey;
        public KeyCommand(UProject? project, int key) : base(project) {
            oldKey = project?.key ?? 0;
            newKey = key;
        }
        public override ProjectDoc Reduce(ProjectDoc doc) => ProjectDocReducers.SetKey(doc, newKey);
        public override string ToString() => $"Change key from {oldKey} to {newKey}";
    }

    public class ConfigureExpressionsCommand : ProjectCommand {
        readonly UExpressionDescriptor[] newProjectDescriptors;
        readonly UExpressionDescriptor[]? newTrackDescriptors;
        readonly UTrack? track;
        readonly Guid? trackId;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
        };
        public ConfigureExpressionsCommand(
            UProject? project,
            UExpressionDescriptor[] descriptors) : base(project) {
            newProjectDescriptors = descriptors;
        }
        public ConfigureExpressionsCommand(
            UProject? project,
            UExpressionDescriptor[] projectDescriptors,
            UTrack track,
            UExpressionDescriptor[] trackDescriptors) : base(project) {
            newProjectDescriptors = projectDescriptors;
            newTrackDescriptors = trackDescriptors;
            this.track = track;
            trackId = track.Id;
        }
        public ConfigureExpressionsCommand(
            UExpressionDescriptor[] projectDescriptors,
            Guid? trackId = null,
            UExpressionDescriptor[]? trackDescriptors = null) : base(null) {
            newProjectDescriptors = projectDescriptors;
            newTrackDescriptors = trackDescriptors;
            this.trackId = trackId;
        }
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var tempProject = new UProject {
                expressions = newProjectDescriptors.ToDictionary(d => d.abbr),
            };
            Format.Ustx.AddDefaultExpressions(tempProject);
            var exprBuilder = ImmutableArray.CreateBuilder<System.Collections.Generic.KeyValuePair<string, ExpressionDescriptorDoc>>(tempProject.expressions.Count);
            foreach (var kv in tempProject.expressions) {
                exprBuilder.Add(new System.Collections.Generic.KeyValuePair<string, ExpressionDescriptorDoc>(
                    kv.Key, MutableProjectBridge.FromMutable(kv.Value)));
            }
            ImmutableArray<ExpressionDescriptorDoc>? trackExprs = newTrackDescriptors == null
                ? null
                : newTrackDescriptors.Select(d => MutableProjectBridge.FromMutable(d)).ToImmutableArray();
            return ProjectDocReducers.ConfigureExpressions(
                doc,
                exprBuilder.MoveToImmutable(),
                trackId ?? track?.Id,
                trackExprs);
        }
        public override string ToString() => "Configure expressions";
    }
}

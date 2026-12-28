using System;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    /// <summary>A change to one masked curve of a part, undone by restoring a snapshot of the document.</summary>
    public abstract class MaskedCurveCommand : ExpCommand {
        protected MaskedCurveCommand(UVoicePart part, string abbr) : base(part) {
            Key = abbr;
        }

        protected MaskedCurveCommand(Guid partId, string abbr) : base(partId) {
            Key = abbr;
        }

        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };

        public override ProjectDoc Reduce(ProjectDoc doc) {
            return ProjectDocReducers.UpdateVoicePart(doc, PartId, vp =>
                vp.WithMaskedCurve(Key, ReduceCurve(vp.FindMaskedCurve(Key))));
        }

        protected abstract MaskedCurveDoc? ReduceCurve(MaskedCurveDoc? existing);
    }

    /// <summary>Draws a straight line of values on a masked curve.</summary>
    public class SetMaskedCurveCommand : MaskedCurveCommand {
        readonly int x0, x1;
        readonly float y0, y1;
        // The line lies outside the part, where values would have no effect.
        readonly bool outside;

        /// <param name="withinPart">
        /// Cut the line to the part's ticks, as for drawing in the piano roll, which shows the track around the part.
        /// </param>
        public SetMaskedCurveCommand(UVoicePart part, string abbr, int x0, float y0, int x1, float y1, bool withinPart = false) : base(part, abbr) {
            double clippedY0 = y0;
            double clippedY1 = y1;
            outside = withinPart && !part.ClipToPart(ref x0, ref clippedY0, ref x1, ref clippedY1);
            (this.x0, this.y0, this.x1, this.y1) = (x0, (float)clippedY0, x1, (float)clippedY1);
        }

        /// <param name="withinPart">
        /// Cut the line to the part's ticks, as for drawing in the piano roll, which shows the track around the part.
        /// </param>
        public SetMaskedCurveCommand(VoicePartDoc part, string abbr, int x0, float y0, int x1, float y1, bool withinPart = false) : base(part.Id, abbr) {
            double clippedY0 = y0;
            double clippedY1 = y1;
            outside = withinPart && !part.ClipToPart(ref x0, ref clippedY0, ref x1, ref clippedY1);
            (this.x0, this.y0, this.x1, this.y1) = (x0, (float)clippedY0, x1, (float)clippedY1);
        }

        public override string ToString() => "Edit masked curve";
        protected override MaskedCurveDoc? ReduceCurve(MaskedCurveDoc? existing) =>
            outside ? existing : MaskedCurveDoc.WithLine(Key, existing, x0, y0, x1, y1);
    }

    /// <summary>Sets values of a masked curve at their ticks.</summary>
    public class SetMaskedCurveValuesCommand : MaskedCurveCommand {
        readonly (int x, float y)[] values;

        /// <param name="withinPart">
        /// Leave out ticks outside the part, as for drawing in the piano roll, which shows the track around the part.
        /// </param>
        public SetMaskedCurveValuesCommand(UVoicePart part, string abbr, System.Collections.Generic.IEnumerable<(int x, float y)> values, bool withinPart = false) : base(part, abbr) {
            this.values = values.Where(value => !withinPart || part.ContainsTick(value.x)).ToArray();
        }

        /// <param name="withinPart">
        /// Leave out ticks outside the part, as for drawing in the piano roll, which shows the track around the part.
        /// </param>
        public SetMaskedCurveValuesCommand(VoicePartDoc part, string abbr, System.Collections.Generic.IEnumerable<(int x, float y)> values, bool withinPart = false) : base(part.Id, abbr) {
            this.values = values.Where(value => !withinPart || part.ContainsTick(value.x)).ToArray();
        }

        public override string ToString() => "Edit masked curve";
        protected override MaskedCurveDoc? ReduceCurve(MaskedCurveDoc? existing) =>
            MaskedCurveDoc.WithValues(Key, existing, values);
    }

    /// <summary>Removes the values of a masked curve between two ticks.</summary>
    public class ClearMaskedCurveCommand : MaskedCurveCommand {
        readonly int x0, x1;

        public ClearMaskedCurveCommand(UVoicePart part, string abbr, int x0, int x1) : base(part, abbr) {
            (this.x0, this.x1) = (x0, x1);
        }

        public ClearMaskedCurveCommand(Guid partId, string abbr, int x0, int x1) : base(partId, abbr) {
            (this.x0, this.x1) = (x0, x1);
        }

        public override string ToString() => "Clear masked curve";
        protected override MaskedCurveDoc? ReduceCurve(MaskedCurveDoc? existing) =>
            MaskedCurveDoc.WithCleared(Key, existing, x0, x1);
    }

    /// <summary>Replaces all values of a masked curve.</summary>
    public class ReplaceMaskedCurveCommand : MaskedCurveCommand {
        readonly MaskedCurveDoc value;

        public ReplaceMaskedCurveCommand(UVoicePart part, string abbr, MaskedCurveDoc value) : base(part, abbr) {
            this.value = value with { Abbr = abbr };
        }

        public ReplaceMaskedCurveCommand(Guid partId, string abbr, MaskedCurveDoc value) : base(partId, abbr) {
            this.value = value with { Abbr = abbr };
        }

        public ReplaceMaskedCurveCommand(UVoicePart part, string abbr, UMaskedCurve value) : base(part, abbr) {
            this.value = new MaskedCurveDoc(
                abbr,
                value.runs.Select(r => new MaskedRunDoc(r.x, ImmutableArray.Create(r.ys))).ToImmutableArray());
        }

        public override string ToString() => "Replace masked curve";
        protected override MaskedCurveDoc? ReduceCurve(MaskedCurveDoc? existing) => value;
    }
}

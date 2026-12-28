using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Render {
    public class NoResamplerException : Exception { }
    public class NoWavtoolException : Exception { }
    public class ResamplerFailedException : Exception {
        public ResamplerFailedException(string message) : base(message) {}
    }

    /// <summary>
    /// Render result of a phrase.
    /// </summary>
    public class RenderResult {
        public float[] samples;

        /// <summary>
        /// The length of leading samples.
        /// </summary>
        public double leadingMs;

        /// <summary>
        /// Start position of non-leading samples.
        /// </summary>
        public double positionMs;

        /// <summary>
        /// Length estimated before actual render.
        /// </summary>
        public double estimatedLengthMs;
    }

    public class RenderPitchResult {
        /// <summary>
        /// Ticks relative to the start of the phrase.
        /// </summary>
        public float[] ticks;

        /// <summary>
        /// Semitone values in MIDI scale.
        /// </summary>
        public float[] tones;

        /// <summary>
        /// Per-frame mask indicating retaken frames. Null means full retake.
        /// </summary>
        public bool[]? retakeMask;

        /// <summary>
        /// Per-frame flag: true when the frame belongs to a voiced segment.
        /// Padding and inter-phoneme gap frames carry no meaningful pitch even
        /// when the model returns a positive value for them, so callers must
        /// not turn those frames into curve points. Null means every frame is
        /// voiced (renderers that do not report rests).
        /// </summary>
        public bool[]? voiced;
    }

    public class RenderRealCurveResult {
        /// <summary>
        /// Abbreviation of the expression.
        /// </summary>
        public string abbr;

        /// <summary>
        /// Ticks relative to the start of the phrase.
        /// </summary>
        public float[] ticks;

        /// <summary>
        /// Values normalized between 0 and 1.
        /// </summary>
        public float[] values;
    }

    public class RenderPhraseEvents {
        readonly Action<IReadOnlyList<RenderRealCurveResult>>? realCurvesCallback;

        public RenderPhraseEvents(Action<IReadOnlyList<RenderRealCurveResult>>? realCurvesCallback = null) {
            this.realCurvesCallback = realCurvesCallback;
        }

        public void ReportRealCurves(IReadOnlyList<RenderRealCurveResult> realCurves) {
            if (realCurves.Count > 0) {
                realCurvesCallback?.Invoke(realCurves);
            }
        }
    }

    public readonly record struct RenderPhraseWorkInput(
        RenderPhrase Phrase,
        Progress Progress,
        int TrackNo,
        CancellationTokenSource Cancellation,
        bool IsPreRender,
        RenderPhraseEvents? Events = null,
        int CpuBatchConcurrency = 1);

    /// <summary>
    /// How expensive pitch generation is when it runs automatically after edits (live pitch).
    /// </summary>
    public enum LivePitchCost {
        /// <summary>Live pitch is not available for this renderer.</summary>
        Unsupported,
        /// <summary>Fast enough to regenerate shortly after each edit.</summary>
        Light,
        /// <summary>Slow: waits longer after edits and never runs twice at once for the same part.</summary>
        Heavy,
    }

    /// <summary>
    /// Sampling options for pitch generation. Renderers that cannot tune sampling ignore them.
    /// </summary>
    public sealed record PitchGenerationOptions(double? Steps = null, bool FastRealtime = false);

    /// <summary>
    /// Interface of phrase-based renderer.
    /// </summary>
    public interface IRenderer : IWorkUnit<RenderPhraseWorkInput, RenderResult> {
        USingerType SingerType { get; }
        WorkLaneId IWorkUnit<RenderPhraseWorkInput, RenderResult>.Lane =>
            SingerType == USingerType.Classic ? WorkLaneId.CpuRender : WorkLaneId.Inference;

        ValueTask<RenderResult> IWorkUnit<RenderPhraseWorkInput, RenderResult>.RunAsync(
                RenderPhraseWorkInput input,
                CancellationToken ct) {
            ThreadGuard.AssertLane(((IWorkUnit<RenderPhraseWorkInput, RenderResult>)this).Lane);
            ct.ThrowIfCancellationRequested();
            using (RenderEngine.EnterCpuBatchConcurrency(input.CpuBatchConcurrency)) {
                return ValueTask.FromResult(
                    Render(input.Phrase, input.Progress, input.TrackNo, input.Cancellation, input.IsPreRender, input.Events));
            }
        }

        bool SupportsRenderPitch => false;
        bool SupportsRealCurve => false;
        bool SupportsPhonemeEnvelope => true;
        LivePitchCost LivePitchCost => LivePitchCost.Unsupported;
        /// <summary>
        /// Whether live pitch Fast mode (fewer sampling steps) makes a difference.
        /// When false, Fast mode runs as Normal for this renderer.
        /// </summary>
        bool SupportsFastLivePitch => false;
        /// <summary>
        /// Whether <see cref="LoadRenderedPitch(RenderPhrase, HashSet{int})"/> regenerates only the selected notes.
        /// When false, the whole phrase is regenerated and only the selected notes are written back.
        /// </summary>
        bool SupportsPartialRetake => false;
        bool SupportsExpression(Doc.ExpressionDescriptorDoc descriptor);
        RenderResult Layout(RenderPhrase phrase);

        /// <summary>
        /// How much (ms) this renderer pads the rendered audio before the first
        /// phoneme (head) and after the last phoneme (tail) of a phrase.
        /// </summary>
        (double HeadMs, double TailMs) PhrasePadding(USinger singer) { return (0, 0); }

        /// <summary>
        /// Whether two adjacent phoneme groups (prev then next, separated by a
        /// gap) should stay in one phrase because their padded audio overlaps.
        /// </summary>
        bool ShouldMergePhrases(USinger singer, WorkGraph.PhonemeDoc prev, WorkGraph.PhonemeDoc next)
            => GapOverlapsPadding(this, singer, prev, next);

        /// <summary>
        /// Shared test behind <see cref="ShouldMergePhrases"/>: true when the gap
        /// between two phoneme groups is smaller than the renderer's tail + head
        /// padding, so their padded audio would overlap.
        /// </summary>
        static bool GapOverlapsPadding(IRenderer renderer, USinger singer, WorkGraph.PhonemeDoc prev, WorkGraph.PhonemeDoc next) {
            if (prev == null || next == null) {
                return false;
            }
            double gapMs = next.PositionMs - prev.EndMs;
            var (headMs, tailMs) = renderer.PhrasePadding(singer);
            return gapMs < headMs + tailMs;
        }

        RenderResult Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender = false, RenderPhraseEvents? renderEvents = null);
        RenderPitchResult LoadRenderedPitch(RenderPhrase phrase);
        RenderPitchResult LoadRenderedPitch(RenderPhrase phrase, HashSet<int> selectedNotePositions) { return LoadRenderedPitch(phrase); }
        RenderPitchResult LoadRenderedPitch(RenderPhrase phrase, HashSet<int> selectedNotePositions, PitchGenerationOptions options) { return LoadRenderedPitch(phrase, selectedNotePositions); }
        List<RenderRealCurveResult> LoadRenderedRealCurves(RenderPhrase phrase) { return new List<RenderRealCurveResult>(0);}
        void ScheduleRealCurveRefresh(UProject project, UVoicePart part, UCommand command) { }
        void ScheduleRealCurveRefresh(Doc.ProjectDoc doc, Guid partId, UCommand command) { }
        Doc.ExpressionDescriptorDoc[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings);

        /// <summary>
        /// The renderer id whose expression graphs this renderer uses: its own by default.
        /// Renderers that render the same expressions can share one slot.
        /// </summary>
        string ExpressionGraphSlot => ToString()!;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Pipeline {
    /// <summary>
    /// Exercises the phrase source builder: off-UI-thread build, coalescing to
    /// the latest snapshot per part, and stale-result dropping through the
    /// generation gate. Serialized with the other DocManager-touching tests.
    /// </summary>
    [Collection(RenderSingletonCollection.Name)]
    public class PhraseSourceBuilderTest : IDisposable {
        class TestSinger : USinger {
            readonly UOto otoA;
            public TestSinger(UOto a) {
                otoA = a;
                found = true;
                loaded = true;
            }
            public override string Id => "builder-test-singer";
            public override IList<USubbank> Subbanks => new USubbank[0];
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = phoneme == "A" ? otoA : (UOto)null;
                return oto != null;
            }
            public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto) {
                oto = null;
                return false;
            }
        }

        class TestRenderer : IRenderer {
            public USingerType SingerType => USingerType.Classic;
            public bool SupportsRenderPitch => false;
            public bool SupportsExpression(Doc.ExpressionDescriptorDoc descriptor) => false;
            public RenderResult Layout(RenderPhrase phrase) => new RenderResult() {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = phrase.durationMs + phrase.leadingMs,
            };
            public RenderResult Render(RenderPhrase phrase, Progress progress, int trackNo,
                    CancellationTokenSource cancellation, bool isPreRender = false,
                    RenderPhraseEvents? renderEvents = null) => throw new NotImplementedException();
            public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null;
            public Doc.ExpressionDescriptorDoc[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
                Array.Empty<Doc.ExpressionDescriptorDoc>();
        }

        static (UProject Project, UTrack Track, UVoicePart Part) BuildFixture() {
            var project = new UProject();
            project.RegisterExpression(new UExpressionDescriptor("engine", "eng", 0, 100, 0) {
                options = new[] { "" },
            });
            project.RegisterExpression(new UExpressionDescriptor("volume", "vol", 0, 100, 100));
            project.RegisterExpression(new UExpressionDescriptor("velocity", "vel", 0, 100, 100));
            project.RegisterExpression(new UExpressionDescriptor("modulation", "mod", 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("direct", "dir", 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("shift", "shft", 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("attack", "atk", 0, 100, 100));
            project.RegisterExpression(new UExpressionDescriptor("decay", "dec", 0, 100, 100));
            var track = project.tracks[0];
            track.Singer = new TestSinger(UOto.OfDummy("A"));
            track.RendererSettings.Renderer = new TestRenderer();

            var part = new UVoicePart { trackNo = 0, position = 0 };
            project.parts.Add(part);

            var note0 = UNote.Create();
            note0.position = 0;
            note0.duration = 480;
            note0.tone = 60;
            note0.lyric = "a";
            note0.ExtendedDuration = 480;
            var note1 = UNote.Create();
            note1.position = 480;
            note1.duration = 480;
            note1.tone = 62;
            note1.lyric = "u";
            note1.ExtendedDuration = 480;
            note0.Next = note1;
            note1.Prev = note0;
            part.notes.Add(note0);
            part.notes.Add(note1);

            var phoneme0 = new UPhoneme { position = 0, phoneme = "A", Parent = note0 };
            var phoneme1 = new UPhoneme { position = 480, phoneme = "A", Parent = note1 };
            part.phonemes.AddRange(new[] { phoneme0, phoneme1 });
            phoneme0.Next = phoneme1;
            phoneme1.Prev = phoneme0;
            phoneme0.Validate(new ValidateOptions(), project, track, part, note0);
            phoneme1.Validate(new ValidateOptions(), project, track, part, note1);
            Assert.False(phoneme0.Error);
            Assert.False(phoneme1.Error);
            return (project, track, part);
        }

        readonly bool previousBackgroundEnabled;
        readonly UProject previousProject;

        public PhraseSourceBuilderTest() {
            var workGraph = Execution.AppSession.Current.WorkGraph;
            previousBackgroundEnabled = workGraph.BackgroundDocWorkerEnabled;
            workGraph.BackgroundDocWorkerEnabled = true;
            var (project, _, _) = BuildFixture();
            previousProject = DocManager.Inst.TakeProjectForTest(project);
        }

        public void Dispose() {
            DocManager.Inst.TakeProjectForTest(previousProject);
            var workGraph = Execution.AppSession.Current.WorkGraph;
            workGraph.BackgroundDocWorkerEnabled = previousBackgroundEnabled;
            workGraph.ClearAll();
        }

        static bool PushPhraseBuild(PhraseSource source, UVoicePart part) {
            return Execution.AppSession.Current.WorkGraph.SchedulePhraseBuild(source, (s, phrases) => {
                if (!DocManager.Inst.ProjectDoc.TryGetPart(part.Id, out _)) {
                    return;
                }
                WorkGraph.DocValidationPipeline.ApplyPhraseSourceResult(Execution.AppSession.Current.WorkGraph, s, phrases);
            });
        }

        static bool WaitUntil(Func<bool> condition, int timeoutMs) {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline) {
                if (condition()) {
                    return true;
                }
                Thread.Sleep(10);
            }
            return condition();
        }

        [Fact]
        public void BuildsOffThreadAndAppliesToBackReferenceSlot() {
            var (project, track, part) = BuildFixture();
            // Register the fixture project so the part exists in DocManager.Inst.ProjectDoc.
            DocManager.Inst.TakeProjectForTest(project);
            part.trackNo = 0;

            long generation = Execution.AppSession.Current.NextPhraseGeneration();
            var source = Doc.MutableProjectBridge.BuildPhraseSource(project, track, part, generation);
            Assert.NotNull(source);
            var expected = source.BuildPhrases()[0].hash;
            var workGraph = Execution.AppSession.Current.WorkGraph;
            workGraph.MarkPhraseBuildPending(part.Id, generation);
            Assert.True(PushPhraseBuild(source, part));

            Assert.True(WaitUntil(() => workGraph.GetAppliedPhraseGeneration(part.Id) == generation
                    && workGraph.GetRenderPhrases(part).Count == 1
                    && workGraph.GetRenderPhrases(part)[0].hash == expected, 5000),
                $"build did not land: gen={workGraph.GetAppliedPhraseGeneration(part.Id)} "
                + $"count={workGraph.GetRenderPhrases(part).Count}");
        }

        [Fact]
        public void CoalescesToLatestSnapshotPerPart() {
            var (project, track, part) = BuildFixture();
            DocManager.Inst.TakeProjectForTest(project);
            part.trackNo = 0;

            long generation1 = Execution.AppSession.Current.NextPhraseGeneration();
            var source1 = Doc.MutableProjectBridge.BuildPhraseSource(project, track, part, generation1);
            // Edit the part and take a newer snapshot.
            part.notes.First().tone = 70;
            long generation2 = Execution.AppSession.Current.NextPhraseGeneration();
            var source2 = Doc.MutableProjectBridge.BuildPhraseSource(project, track, part, generation2);
            Assert.NotNull(source1);
            Assert.NotNull(source2);
            Assert.NotEqual(source1.BuildPhrases()[0].hash, source2.BuildPhrases()[0].hash);

            var workGraph = Execution.AppSession.Current.WorkGraph;
            workGraph.MarkPhraseBuildPending(part.Id, generation2);
            PushPhraseBuild(source1, part);
            PushPhraseBuild(source2, part);

            var latestHash = source2.BuildPhrases()[0].hash;
            Assert.True(WaitUntil(() => workGraph.GetAppliedPhraseGeneration(part.Id) == generation2
                    && workGraph.GetRenderPhrases(part).Count > 0
                    && workGraph.GetRenderPhrases(part)[0].hash == latestHash, 5000),
                $"latest build did not land: gen={workGraph.GetAppliedPhraseGeneration(part.Id)} "
                + $"count={workGraph.GetRenderPhrases(part).Count}");
        }

        [Fact]
        public void DropsResultForDeletedPart() {
            var (project, track, part) = BuildFixture();
            long generation = Execution.AppSession.Current.NextPhraseGeneration();
            var source = Doc.MutableProjectBridge.BuildPhraseSource(project, track, part, generation);
            Assert.NotNull(source);
            // The part is not in the installed project, so the result is dropped.
            Assert.False(DocManager.Inst.ProjectDoc.TryGetPart(part.Id, out _));
            var workGraph = Execution.AppSession.Current.WorkGraph;
            workGraph.MarkPhraseBuildPending(part.Id, generation);
            PushPhraseBuild(source, part);
            // Let the worker run and drain.
            Thread.Sleep(1000);
            Assert.NotEqual(generation, workGraph.GetAppliedPhraseGeneration(part.Id));
            Assert.Empty(workGraph.GetRenderPhrases(part));
        }
    }

    public sealed class PhraseBuildGateTest {
        [Fact]
        public void WaitsForCompletion() {
            var gate = new PhraseBuildGate();
            Assert.True(gate.IsCurrent(0));
            gate.MarkPending(1);
            Assert.False(gate.WaitFor(1, TimeSpan.FromMilliseconds(50)));
            Assert.False(gate.IsCurrent(1));
            gate.MarkCompleted(1);
            Assert.True(gate.WaitFor(1, TimeSpan.FromMilliseconds(100)));
            Assert.True(gate.IsCurrent(1));
            gate.MarkPending(2);
            Assert.False(gate.IsCurrent(2));
        }

        [Fact]
        public void NewerGenerationSupersedesOlder() {
            var gate = new PhraseBuildGate();
            gate.MarkPending(1);
            gate.MarkCompleted(1);
            gate.MarkPending(3);
            // The superseded generation completing must not signal readiness
            // for the newer one.
            gate.MarkCompleted(2);
            Assert.False(gate.IsCurrent(3));
            gate.MarkCompleted(3);
            Assert.True(gate.IsCurrent(3));
        }
    }
}

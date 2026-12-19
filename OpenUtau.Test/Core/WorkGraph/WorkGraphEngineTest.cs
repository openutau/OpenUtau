#nullable enable
using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.WorkGraph;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.WorkGraph.Tests {
    public class WorkGraphEngineTest {
        private sealed class FakePhonemizeWorkUnit : IWorkUnit<PhonemizeInput, PartPhonemeData> {
            public WorkLaneId Lane => WorkLaneId.DocWorker;
            public int CallCount;
            public int? LastThreadId;

            public ValueTask<PartPhonemeData> RunAsync(PhonemizeInput input, CancellationToken ct) {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                Interlocked.Increment(ref CallCount);
                LastThreadId = Environment.CurrentManagedThreadId;

                var key = new PhonemeKey(input.Layout, input.Track.PhonemizerName, input.Singer);
                var builder = ImmutableArray.CreateBuilder<PhonemeDoc>(input.Part.Notes.Length);
                for (int i = 0; i < input.Part.Notes.Length; i++) {
                    var n = input.Part.Notes[i];
                    var entry = input.Layout.Entries[i];
                    builder.Add(new PhonemeDoc(
                        NoteId: n.Id,
                        NoteIndex: i,
                        PhonemeIndex: 0,
                        Phoneme: n.Lyric,
                        PhonemeMapped: n.Lyric,
                        Position: n.Position,
                        Duration: entry.ClampedDuration,
                        PositionMs: entry.PositionMs,
                        DurationMs: entry.DurationMs,
                        Preutter: 0,
                        Overlap: 0,
                        TailIntrude: 0,
                        TailOverlap: 0,
                        Error: entry.Error,
                        Oto: null));
                }
                return ValueTask.FromResult(new PartPhonemeData(input.Part.Id, key, builder.MoveToImmutable(), ImmutableArray<ImmutableArray<int>>.Empty));
            }
        }

        private sealed class FakePhraseBuildWorkUnit : IWorkUnit<PhraseBuildInput, PartRenderData> {
            public WorkLaneId Lane => WorkLaneId.DocWorker;
            public int CallCount;
            public int? LastThreadId;

            public ValueTask<PartRenderData> RunAsync(PhraseBuildInput input, CancellationToken ct) {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                Interlocked.Increment(ref CallCount);
                LastThreadId = Environment.CurrentManagedThreadId;

                var key = new PhraseKey(input.Phonemes, input.Part, input.Track, input.TimeAxis, input.Singer);
                var phrase = new RenderPhraseDoc(
                    ContentHash: (ulong)(input.Part.Notes.Length * 31 + input.Part.Curves.Length * 17 + (input.Singer?.GetHashCode() ?? 0)),
                    Position: input.Part.Position,
                    Duration: input.Part.Duration,
                    PositionMs: input.TimeAxis.TickPosToMsPos(input.Part.Position),
                    DurationMs: input.TimeAxis.MsBetweenTickPos(input.Part.Position, input.Part.End),
                    Phonemes: input.Phonemes.Phonemes);
                return ValueTask.FromResult(new PartRenderData(input.Part.Id, key, ImmutableArray.Create(phrase)));
            }
        }

        private sealed class FakePhraseRenderWorkUnit : IWorkUnit<RenderPhraseDoc, PhrasePcmData> {
            public WorkLaneId Lane { get; init; }
            public int CallCount;

            public async ValueTask<PhrasePcmData> RunAsync(RenderPhraseDoc phrase, CancellationToken ct) {
                Assert.True(ThreadGuard.IsOnLane(Lane));
                Interlocked.Increment(ref CallCount);
                await Task.Delay(10, ct);
                Assert.True(ThreadGuard.IsOnLane(Lane));
                return new PhrasePcmData(phrase.ContentHash, 44100, 1, new float[] { 0.1f, 0.2f });
            }
        }

        private sealed class FakeWaveLoadWorkUnit : IWorkUnit<WavePartDoc, WavePartData> {
            public WorkLaneId Lane => WorkLaneId.Io;
            public int CallCount;

            public ValueTask<WavePartData> RunAsync(WavePartDoc part, CancellationToken ct) {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.Io));
                Interlocked.Increment(ref CallCount);
                return ValueTask.FromResult(new WavePartData(
                    part.Id,
                    WavePartKey.FromPart(part),
                    44100,
                    2,
                    new float[] { 0.5f, -0.5f },
                    peaks: null,
                    missing: false));
            }
        }

        private static SingerSnapshot ReadySinger(string id = "singer-a") => new SingerSnapshot(
            id: id,
            name: id,
            singerType: USingerType.Classic,
            basePath: string.Empty,
            location: string.Empty,
            defaultPhonemizer: string.Empty,
            found: true,
            loaded: true,
            subbanks: ImmutableArray<SubbankSnapshot>.Empty,
            otos: ImmutableArray<OtoSnapshot>.Empty);

        private static NoteDoc MakeNote(int pos, int dur, int tone, string lyric, bool snapFirst = true) => new NoteDoc(
            Id: Guid.NewGuid(),
            Position: pos,
            Duration: dur,
            Tone: tone,
            Tuning: 0,
            Lyric: lyric,
            Pitch: new PitchDoc(ImmutableArray.Create(new PitchPointDoc(-40, 0, PitchPointShape.io)), snapFirst),
            Vibrato: default,
            PhonemizerOverride: null,
            PhonemeExpressions: ImmutableArray<NoteExpressionDoc>.Empty,
            PhonemeOverrides: ImmutableArray<PhonemeOverrideDoc>.Empty);

        private static (ProjectDoc doc, VoicePartDoc part) MakeSinglePartProject(params NoteDoc[] notes) {
            var track = new TrackDoc(
                Id: Guid.NewGuid(),
                TrackNo: 0,
                TrackName: "Track1",
                TrackColor: "Blue",
                SingerId: "singer-a",
                PhonemizerName: "Default",
                PrePhonemizerName: null,
                RendererSettings: RenderSettingsDoc.Empty,
                Mute: false,
                Solo: false,
                Muted: false,
                Volume: 0,
                Pan: 0,
                MixFx: null,
                TrackExpressions: ImmutableArray<ExpressionDescriptorDoc>.Empty,
                ExpressionGraph: null,
                VoiceColorNames: ImmutableArray<string>.Empty);

            var part = new VoicePartDoc(
                Id: Guid.NewGuid(),
                Name: "Part1",
                Comment: string.Empty,
                TrackNo: 0,
                Position: 480,
                Duration: 1920,
                Notes: ImmutableArray.Create(notes),
                Curves: ImmutableArray<CurveDoc>.Empty,
                MaskedCurves: ImmutableArray<MaskedCurveDoc>.Empty);

            var doc = ProjectDoc.Empty with {
                Id = Guid.NewGuid(),
                Tracks = ImmutableArray.Create(track),
                Parts = ImmutableArray.Create<PartDoc>(part),
            };
            return (doc, part);
        }

        [Fact]
        public void PartNoteLayoutComputesExtendersOverlapsSingerErrorsAndSnapFirst() {
            var n0 = MakeNote(0, 480, 60, "a");
            var n1 = MakeNote(480, 240, 62, "+");     // extends n0
            var n2 = MakeNote(720, 480, 64, "+~");    // extends n0 through n1
            var n3 = MakeNote(1000, 480, 65, "i");    // overlaps n2 (ends at 1200)
            var n4 = MakeNote(1600, 480, 67, "u");    // non-touching after n3

            var (doc, part) = MakeSinglePartProject(n0, n1, n2, n3, n4);
            var layout = PartNoteLayout.Build(part, doc.TimeAxis, ReadySinger());

            Assert.Equal(5, layout.Entries.Length);

            // Extender chain: n0 extended duration covers n0 + n1 + n2 = 1200.
            Assert.Equal(-1, layout.Entries[0].ExtendsIndex);
            Assert.Equal(1200, layout.Entries[0].ExtendedDuration);
            Assert.Equal(0, layout.Entries[1].ExtendsIndex);
            Assert.Equal(0, layout.Entries[2].ExtendsIndex);
            Assert.True(layout.Entries[1].IsExtender);

            // Overlap on n3.
            Assert.True(layout.Entries[3].OverlapError);
            Assert.True(layout.Entries[3].Error);
            Assert.Null(layout.Entries[3].SnappedFirstPitchY);

            // SnapFirst pitch Y: n1 touches n0 (60 - 62) * 10 = -20; n4 doesn't touch -> 0.
            Assert.Equal(0f, layout.Entries[0].SnappedFirstPitchY);
            Assert.Equal(-20f, layout.Entries[1].SnappedFirstPitchY);
            Assert.Equal(0f, layout.Entries[4].SnappedFirstPitchY);

            // Timing at default 120 BPM (480 ticks = 500 ms), part at 480 ticks.
            Assert.Equal(500.0, layout.Entries[0].PositionMs, precision: 3);
            Assert.Equal(1000.0, layout.Entries[0].EndMs, precision: 3);

            // Missing singer marks all notes with Error = true, OverlapError = false for valid notes.
            var noSingerLayout = PartNoteLayout.Build(part, doc.TimeAxis, singer: null);
            Assert.True(noSingerLayout.Entries[0].Error);
            Assert.False(noSingerLayout.Entries[0].OverlapError);
        }

        [Fact]
        public async Task CurveAndMixEditsAndUndoHitMemoizedCachesSelectively() {
            var ct = TestContext.Current.CancellationToken;
            await using var session = ProjectSession.CreateForTest();
            var phonemizer = new FakePhonemizeWorkUnit();
            var phraseBuilder = new FakePhraseBuildWorkUnit();
            var singer = ReadySinger();

            var (doc1, part1) = MakeSinglePartProject(MakeNote(0, 480, 60, "a"));
            var pub1 = session.DocStore.Publish(doc1);

            var render1 = await session.WorkGraph.SchedulePartAsync(pub1, part1.Id, phonemizer, phraseBuilder, singer, ct);
            Assert.NotNull(render1);
            Assert.Equal(1, phonemizer.CallCount);
            Assert.Equal(1, phraseBuilder.CallCount);
            // Phonemize and PhraseBuild must run on the exact same DocWorker thread.
            Assert.Equal(phonemizer.LastThreadId, phraseBuilder.LastThreadId);

            // 1. Curve-only edit: layout & phonemes MUST hit cache; only phrase build runs.
            var partWithCurve = part1 with {
                Curves = ImmutableArray.Create(new CurveDoc("dyn", ImmutableArray.Create(0, 100), ImmutableArray.Create(0, 50))),
            };
            var doc2 = doc1 with { Parts = ImmutableArray.Create<PartDoc>(partWithCurve) };
            var pub2 = session.DocStore.Publish(doc2);

            var render2 = await session.WorkGraph.SchedulePartAsync(pub2, part1.Id, phonemizer, phraseBuilder, singer, ct);
            Assert.NotNull(render2);
            Assert.NotSame(render1, render2);
            Assert.Equal(1, phonemizer.CallCount);    // cache hit!
            Assert.Equal(2, phraseBuilder.CallCount); // rebuilt for new curve

            // 2. Mix-only edit (Volume/Pan/Mute): BOTH phonemes and phrases hit cache (0 provider calls).
            var doc3 = doc2 with {
                Tracks = ImmutableArray.Create(doc2.Tracks[0] with { Volume = -6.0, Pan = 20.0, Mute = true }),
            };
            var pub3 = session.DocStore.Publish(doc3);

            var render3 = await session.WorkGraph.SchedulePartAsync(pub3, part1.Id, phonemizer, phraseBuilder, singer, ct);
            Assert.Same(render2, render3);
            Assert.Equal(1, phonemizer.CallCount);
            Assert.Equal(2, phraseBuilder.CallCount);

            // 3. Undo back to doc1: instant LRU cache hit with 0 provider calls!
            var pubUndo = session.DocStore.Publish(doc1);
            var renderUndo = await session.WorkGraph.SchedulePartAsync(pubUndo, part1.Id, phonemizer, phraseBuilder, singer, ct);
            Assert.Same(render1, renderUndo);
            Assert.Equal(1, phonemizer.CallCount);
            Assert.Equal(2, phraseBuilder.CallCount);

            // 4. Reloading singer publishes a new SingerSnapshot reference -> invalidates both.
            var reloadedSinger = ReadySinger();
            var pubReload = session.DocStore.Publish(doc1);
            var renderReload = await session.WorkGraph.SchedulePartAsync(pubReload, part1.Id, phonemizer, phraseBuilder, reloadedSinger, ct);
            Assert.NotNull(renderReload);
            Assert.Equal(2, phonemizer.CallCount);
            Assert.Equal(3, phraseBuilder.CallCount);

            // 5. Changing the project's expression definitions (a default, an option) feeds both
            // phonemizer notes and phrases, so it invalidates both.
            var docExp = doc1 with {
                Expressions = doc1.Expressions.Add(new System.Collections.Generic.KeyValuePair<string, ExpressionDescriptorDoc>(
                    "test", ExpressionDescriptorDoc.CreateNumerical("test", "test", 0, 100, 50))),
            };
            var pubExp = session.DocStore.Publish(docExp);
            var renderExp = await session.WorkGraph.SchedulePartAsync(pubExp, part1.Id, phonemizer, phraseBuilder, reloadedSinger, ct);
            Assert.NotNull(renderExp);
            Assert.Equal(3, phonemizer.CallCount);
            Assert.Equal(4, phraseBuilder.CallCount);
        }

        [Fact]
        public async Task PhrasePcmDeduplicatesConcurrentRendersAndCachesByHash() {
            var ct = TestContext.Current.CancellationToken;
            await using var session = ProjectSession.CreateForTest();
            var cpuRenderer = new FakePhraseRenderWorkUnit { Lane = WorkLaneId.CpuRender };
            var mlRenderer = new FakePhraseRenderWorkUnit { Lane = WorkLaneId.Inference };

            var phraseA = new RenderPhraseDoc(12345UL, 0, 480, 0, 500, ImmutableArray<PhonemeDoc>.Empty);
            var phraseB = new RenderPhraseDoc(67890UL, 480, 480, 500, 500, ImmutableArray<PhonemeDoc>.Empty);

            // Concurrent requests for the same hash render only once.
            var t1 = session.WorkGraph.GetOrRenderPhraseAsync(phraseA, cpuRenderer, ct).AsTask();
            var t2 = session.WorkGraph.GetOrRenderPhraseAsync(phraseA, cpuRenderer, ct).AsTask();
            var results = await Task.WhenAll(t1, t2);
            Assert.Same(results[0], results[1]);
            Assert.Equal(1, cpuRenderer.CallCount);

            // Subsequent request hits cache immediately.
            var cached = await session.WorkGraph.GetOrRenderPhraseAsync(phraseA, cpuRenderer, ct);
            Assert.Same(results[0], cached);
            Assert.Equal(1, cpuRenderer.CallCount);

            // Inference lane routing works and caches separately by hash.
            var mlResult = await session.WorkGraph.GetOrRenderPhraseAsync(phraseB, mlRenderer, ct);
            Assert.Equal(67890UL, mlResult.PhraseHash);
            Assert.Equal(1, mlRenderer.CallCount);
        }

        [Fact]
        public async Task WaveLoadRunsOnIoLaneAndPruneRemovesDeletedParts() {
            var ct = TestContext.Current.CancellationToken;
            await using var session = ProjectSession.CreateForTest();
            var loader = new FakeWaveLoadWorkUnit();

            var wavePart = new WavePartDoc(
                Id: Guid.NewGuid(),
                Name: "inst.wav",
                Comment: string.Empty,
                TrackNo: 0,
                Position: 0,
                Duration: 1920,
                FilePath: "inst.wav",
                RelativePath: "inst.wav",
                FileDurationMs: 4000,
                Skip: 0,
                Trim: 0,
                FadeIn: 0,
                FadeOut: 0);

            var doc1 = ProjectDoc.Empty with {
                Id = Guid.NewGuid(),
                Parts = ImmutableArray.Create<PartDoc>(wavePart),
            };
            var pub1 = session.DocStore.Publish(doc1);

            var data1 = await session.WorkGraph.ScheduleWaveLoadAsync(pub1, wavePart.Id, loader, ct);
            Assert.NotNull(data1);
            Assert.Equal(1, loader.CallCount);
            Assert.True(session.WorkGraph.TryGetWaveData(wavePart.Id, out _));

            // Moving part position without changing file/trim/skip/fade hits wave cache!
            var movedDoc = doc1 with {
                Parts = ImmutableArray.Create<PartDoc>(wavePart with { Position = 480 }),
            };
            var pubMoved = session.DocStore.Publish(movedDoc);
            var data2 = await session.WorkGraph.ScheduleWaveLoadAsync(pubMoved, wavePart.Id, loader, ct);
            Assert.Same(data1, data2);
            Assert.Equal(1, loader.CallCount);

            // Pruning after removing the part clears its cached entry.
            var emptyDoc = doc1 with { Parts = ImmutableArray<PartDoc>.Empty };
            session.WorkGraph.PruneMissingParts(emptyDoc);
            Assert.False(session.WorkGraph.TryGetWaveData(wavePart.Id, out _));
        }

        [Fact]
        public async Task DefaultWaveLoadProviderDecodesRealWavFileOnIoLane() {
            var ct = TestContext.Current.CancellationToken;
            await using var session = ProjectSession.CreateForTest();

            string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "OpenUtau_WaveLoadTest_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tmpDir);
            string wavPath = System.IO.Path.Combine(tmpDir, "tone.wav");
            try {
                // Write a real 100ms 44.1 kHz stereo WAV file.
                using (var writer = new NAudio.Wave.WaveFileWriter(wavPath, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2))) {
                    var buf = new float[4410 * 2];
                    for (int i = 0; i < 4410; i++) {
                        float s = (float)Math.Sin(2 * Math.PI * 440.0 * i / 44100.0) * 0.5f;
                        buf[i * 2] = s;
                        buf[i * 2 + 1] = s;
                    }
                    writer.WriteSamples(buf, 0, buf.Length);
                }

                var wavePartDoc = new WavePartDoc(
                    Id: Guid.NewGuid(),
                    Name: "tone.wav",
                    Comment: string.Empty,
                    TrackNo: 0,
                    Position: 0,
                    Duration: 480,
                    FilePath: wavPath,
                    RelativePath: "tone.wav",
                    FileDurationMs: 100,
                    Skip: 0,
                    Trim: 0,
                    FadeIn: 0,
                    FadeOut: 0);
                var doc = ProjectDoc.Empty with {
                    Id = Guid.NewGuid(),
                    Parts = ImmutableArray.Create<PartDoc>(wavePartDoc),
                };
                var pub = session.DocStore.Publish(doc);

                var data = await session.WorkGraph.ScheduleWaveLoadAsync(pub, wavePartDoc.Id, ct: ct);
                Assert.NotNull(data);
                Assert.False(data.Missing);
                Assert.Equal(44100, data.SampleRate);
                Assert.Equal(2, data.Channels);
                Assert.True(data.Samples.Length > 0);
                Assert.NotNull(data.Peaks);

                // Also verify UWavePart.Load decodes via WorkLanes.Io and publishes into AppSession.WorkGraph.
                var mutableProject = new UProject();
                var mutableWave = new UWavePart { FilePath = wavPath };
                mutableWave.Load(mutableProject);
                var peaks = await mutableWave.Peaks;
                Assert.NotNull(peaks);
                Assert.NotNull(mutableWave.Samples);
                Assert.True(AppSession.Current.WorkGraph.TryGetWaveData(mutableWave.Id, out var publishedWave));
                Assert.Equal(44100, publishedWave.SampleRate);
                Assert.Same(peaks, publishedWave.Peaks);
            } finally {
                try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        private sealed class AsyncPhonemizeWorkUnit : IWorkUnit<PhonemizeInput, PartPhonemeData> {
            public WorkLaneId Lane => WorkLaneId.DocWorker;
            public int? ThreadBeforeAwait;
            public int? ThreadAfterAwait;

            public async ValueTask<PartPhonemeData> RunAsync(PhonemizeInput input, CancellationToken ct) {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                ThreadBeforeAwait = Environment.CurrentManagedThreadId;
                await Task.Delay(20, ct);
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                ThreadAfterAwait = Environment.CurrentManagedThreadId;
                var key = new PhonemeKey(input.Layout, input.Track.PhonemizerName, input.Singer);
                return PartPhonemeData.Empty(input.Part.Id, key);
            }
        }

        private sealed class SyncFlakyRenderWorkUnit : IWorkUnit<RenderPhraseDoc, PhrasePcmData> {
            public WorkLaneId Lane => WorkLaneId.CpuRender;
            public bool ShouldThrow = true;
            public int CallCount;

            public ValueTask<PhrasePcmData> RunAsync(RenderPhraseDoc phrase, CancellationToken ct) {
                Interlocked.Increment(ref CallCount);
                if (ShouldThrow) {
                    throw new InvalidOperationException("Simulated sync render failure");
                }
                return ValueTask.FromResult(new PhrasePcmData(phrase.ContentHash, 44100, 1, new float[] { 0.5f }));
            }
        }

        [Fact]
        public async Task AsyncDocWorkerWorkUnitPreservesThreadAffinityAndDedupeReturnsResult() {
            var ct = TestContext.Current.CancellationToken;
            await using var session = ProjectSession.CreateForTest();
            var phonemizer = new AsyncPhonemizeWorkUnit();
            var phraseBuilder = new FakePhraseBuildWorkUnit();
            var singer = ReadySinger();

            var (doc, part) = MakeSinglePartProject(MakeNote(0, 480, 60, "a"));
            var pub = session.DocStore.Publish(doc);

            // Fire two concurrent requests for the same version: the second is deduped by KeyedCoalescer
            // and must still return the computed PartRenderData rather than null.
            var t1 = session.WorkGraph.SchedulePartAsync(pub, part.Id, phonemizer, phraseBuilder, singer, ct);
            var t2 = session.WorkGraph.SchedulePartAsync(pub, part.Id, phonemizer, phraseBuilder, singer, ct);
            var results = await Task.WhenAll(t1, t2);

            Assert.NotNull(results[0]);
            Assert.Same(results[0], results[1]);
            Assert.NotNull(phonemizer.ThreadBeforeAwait);
            Assert.Equal(phonemizer.ThreadBeforeAwait, phonemizer.ThreadAfterAwait);
            Assert.Equal(phonemizer.ThreadBeforeAwait, phraseBuilder.LastThreadId);
        }

        [Fact]
        public async Task SyncRenderFailureOnSameLaneDoesNotPoisonInFlightPcm() {
            var ct = TestContext.Current.CancellationToken;
            await using var session = ProjectSession.CreateForTest();
            var flaky = new SyncFlakyRenderWorkUnit();
            var phrase = new RenderPhraseDoc(0xBEEF, 0, 480, 0, 500, ImmutableArray<PhonemeDoc>.Empty);

            // Run directly on CpuRender lane so Lanes.RunAsync executes the sync work unit inline.
            await session.Lanes.CpuRender.RunAsync(async token => {
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await session.WorkGraph.GetOrRenderPhraseAsync(phrase, flaky, token));

                flaky.ShouldThrow = false;
                var pcm = await session.WorkGraph.GetOrRenderPhraseAsync(phrase, flaky, token);
                Assert.NotNull(pcm);
                Assert.Equal(2, flaky.CallCount);
            }, ct);
        }
    }
}

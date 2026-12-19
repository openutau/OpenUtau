#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Classic;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Doc.Tests {
    public class ProjectDocTest {
        private sealed class FakeSinger : USinger {
            private readonly string id;
            private readonly string name;
            private readonly List<UOto> otos;

            public FakeSinger(string id, string name, params UOto[] otos) {
                this.id = id;
                this.name = name;
                this.otos = otos.ToList();
                found = true;
                loaded = true;
            }

            public override string Id => id;
            public override string Name => name;
            public override USingerType SingerType => USingerType.Classic;
            public override IList<USubbank> Subbanks => Array.Empty<USubbank>();
            public override IList<UOto> Otos => otos;
        }

        private static UProject CreateSampleProject() {
            var project = new UProject {
                name = "Test Song",
                comment = "hello",
                key = 2,
            };
            project.RegisterExpression(new UExpressionDescriptor("dynamics", "dyn", -240, 120, 0));
            project.RegisterExpression(new UExpressionDescriptor("voice color", "clr", false, Array.Empty<string>()));
            project.tracks.Add(new UTrack("Track2") { Volume = -3.5, Pan = 15, Mute = true });

            var part1 = new UVoicePart {
                name = "Verse",
                trackNo = 0,
                position = 480,
                Duration = 1920,
            };
            var n1 = UNote.Create();
            n1.position = 0;
            n1.duration = 480;
            n1.tone = 60;
            n1.lyric = "a";
            n1.pitch.AddPoint(new PitchPoint(-40, 0));
            n1.pitch.AddPoint(new PitchPoint(40, 10));
            n1.vibrato.length = 50;
            n1.phonemeExpressions.Add(new UExpression { index = 0, abbr = "vel", value = 120 });
            n1.phonemeOverrides.Add(new UPhonemeOverride { index = 0, phoneme = "a", offset = 10 });

            var n2 = UNote.Create();
            n2.position = 480;
            n2.duration = 480;
            n2.tone = 62;
            n2.lyric = "i";
            n2.pitch.AddPoint(new PitchPoint(-40, 0));
            n2.pitch.AddPoint(new PitchPoint(40, 0));

            part1.notes.Add(n1);
            part1.notes.Add(n2);

            var curve = new UCurve(project.expressions["dyn"]);
            curve.xs.AddRange(new[] { 0, 100, 200 });
            curve.ys.AddRange(new[] { 0, 50, 0 });
            part1.curves.Add(curve);

            var masked = new UMaskedCurve("pit");
            masked.runs.Add(new UMaskedRun { x = 10, ys = new[] { 10f, 20f, 30f } });
            part1.maskedCurves.Add(masked);

            var part2 = new UVoicePart {
                name = "Chorus",
                trackNo = 1,
                position = 2400,
                Duration = 960,
            };
            var n3 = UNote.Create();
            n3.position = 0;
            n3.duration = 480;
            n3.tone = 64;
            n3.lyric = "u";
            n3.pitch.AddPoint(new PitchPoint(-40, 0));
            n3.pitch.AddPoint(new PitchPoint(40, 0));
            part2.notes.Add(n3);

            var wavePart = new UWavePart {
                name = "Inst.wav",
                trackNo = 1,
                position = 0,
                relativePath = "Inst.wav",
                fileDurationMs = 5000,
                skip = 10,
                trim = 20,
                fadein = 5,
                fadeout = 15,
            };

            project.parts.Add(part1);
            project.parts.Add(part2);
            project.parts.Add(wavePart);
            project.timeAxis.BuildSegments(project);
            return project;
        }

        [Fact]
        public void FromMutablePreservesAuthoredFieldsAndReusesUnchangedSubtrees() {
            var project = CreateSampleProject();
            var doc1 = MutableProjectBridge.FromMutable(project);

            Assert.Equal(project.Id, doc1.Id);
            Assert.Equal("Test Song", doc1.Name);
            Assert.Equal(2, doc1.Key);
            Assert.Equal(2, doc1.Tracks.Length);
            Assert.Equal(3, doc1.Parts.Length);

            var vp1Before = Assert.IsType<VoicePartDoc>(doc1.Parts[0]);
            var vp2Before = Assert.IsType<VoicePartDoc>(doc1.Parts[1]);
            var wpBefore = Assert.IsType<WavePartDoc>(doc1.Parts[2]);
            Assert.Equal(2, vp1Before.Notes.Length);
            Assert.Single(vp1Before.Curves);
            Assert.Single(vp1Before.MaskedCurves);
            Assert.Equal("Inst.wav", wpBefore.RelativePath);
            Assert.Equal(10, wpBefore.Skip);

            // Exact no-op re-projection returns the same root reference.
            var docSame = MutableProjectBridge.FromMutable(project, doc1);
            Assert.Same(doc1, docSame);

            // Mutate only the first note in Part 1.
            var mutablePart1 = (UVoicePart)project.parts[0];
            var firstNote = mutablePart1.notes.First();
            firstNote.lyric = "ka";

            var doc2 = MutableProjectBridge.FromMutable(project, doc1);
            Assert.NotSame(doc1, doc2);
            Assert.Same(doc1.TimeAxis, doc2.TimeAxis);
            Assert.True(doc1.Tracks == doc2.Tracks);
            Assert.Same(vp2Before, doc2.Parts[1]);
            Assert.Same(wpBefore, doc2.Parts[2]);

            var vp1After = Assert.IsType<VoicePartDoc>(doc2.Parts[0]);
            Assert.NotSame(vp1Before, vp1After);
            Assert.True(vp1Before.Curves == vp1After.Curves);
            Assert.True(vp1Before.MaskedCurves == vp1After.MaskedCurves);
            Assert.NotSame(vp1Before.Notes[0], vp1After.Notes[0]);
            Assert.Equal("ka", vp1After.Notes[0].Lyric);
            Assert.Same(vp1Before.Notes[1], vp1After.Notes[1]);

            // Old immutable snapshot must remain completely unchanged.
            Assert.Equal("a", vp1Before.Notes[0].Lyric);
        }

        [Fact]
        public void CurveAndMaskedCurveSamplingMatchesMutableImplementation() {
            var project = CreateSampleProject();
            var doc = MutableProjectBridge.FromMutable(project);
            var vp = Assert.IsType<VoicePartDoc>(doc.Parts[0]);
            var mutableVp = (UVoicePart)project.parts[0];

            var curveDoc = vp.FindCurve("dyn")!;
            var mutableCurve = mutableVp.curves[0];
            foreach (int tick in new[] { -10, 0, 50, 100, 150, 200, 300 }) {
                Assert.Equal(mutableCurve.Sample(tick), curveDoc.Sample(tick, 0));
            }

            var maskedDoc = vp.FindMaskedCurve("pit")!;
            var mutableMasked = mutableVp.maskedCurves[0];
            foreach (double tick in new[] { 0.0, 10.0, 12.5, 15.0, 20.0, 25.0 }) {
                bool expectedHit = mutableMasked.TrySample(tick, out float expectedVal);
                bool actualHit = maskedDoc.TrySample(tick, out float actualVal);
                Assert.Equal(expectedHit, actualHit);
                if (expectedHit) {
                    Assert.Equal(expectedVal, actualVal, precision: 4);
                }
            }
        }

        [Fact]
        public void TimeAxisDocIsolatesSnapshotsAcrossTempoEdits() {
            var project = CreateSampleProject();
            var doc1 = MutableProjectBridge.FromMutable(project);
            double msAt120 = doc1.TimeAxis.TickPosToMsPos(480);
            Assert.Equal(500.0, msAt120, precision: 3);

            project.tempos[0].bpm = 240;
            project.timeAxis.BuildSegments(project);
            var doc2 = MutableProjectBridge.FromMutable(project, doc1);

            Assert.NotSame(doc1.TimeAxis, doc2.TimeAxis);
            Assert.Equal(500.0, doc1.TimeAxis.TickPosToMsPos(480), precision: 3);
            Assert.Equal(250.0, doc2.TimeAxis.TickPosToMsPos(480), precision: 3);
        }

        [Fact]
        public async Task DocStorePublishesAtomicallyBeforeStateChangedAndIncrementsVersionOnUndo() {
            await using var session = ProjectSession.CreateForTest();
            var project = CreateSampleProject();

            long observedVersion = -1;
            ProjectDoc? observedDoc = null;
            session.StateChanged += version => {
                observedVersion = version;
                observedDoc = session.DocStore.Current.Doc;
                Assert.Equal(version, session.DocStore.Current.Version);
            };

            var p1 = session.DocStore.Publish(MutableProjectBridge.FromMutable(project));
            Assert.Equal(1, p1.Version);
            Assert.Equal(1, observedVersion);
            Assert.Same(p1.Doc, observedDoc);

            project.name = "Edited";
            var p2 = session.DocStore.Publish(MutableProjectBridge.FromMutable(project, p1.Doc));
            Assert.Equal(2, p2.Version);
            Assert.Equal("Edited", p2.Doc.Name);

            // Simulate Undo: re-publishing p1.Doc must still advance Version monotonically (3 > 2).
            var p3Undo = session.DocStore.Publish(p1.Doc);
            Assert.Equal(3, p3Undo.Version);
            Assert.Same(p1.Doc, p3Undo.Doc);
        }

        [Fact]
        public async Task SingerSnapshotStorePublishesNewImmutableReferencesOnReload() {
            await using var session = ProjectSession.CreateForTest();
            var singerV1 = new FakeSinger("singer-1", "TestVoice", UOto.OfDummy("a"), UOto.OfDummy("i"));

            var snap1 = session.Singers.Publish(singerV1);
            Assert.Equal("singer-1", snap1.Id);
            Assert.True(snap1.Found);
            Assert.True(snap1.Loaded);
            Assert.True(snap1.TryGetOto("a", out var otoA));
            Assert.Equal("a", otoA.Alias);
            Assert.False(snap1.TryGetOto("missing", out _));

            // GetOrCapture returns the cached immutable instance when state is unchanged.
            var cached = session.Singers.GetOrCapture(singerV1);
            Assert.Same(snap1, cached);

            // Publishing after an oto edit produces a new reference for work graph invalidation.
            var singerV2 = new FakeSinger("singer-1", "TestVoice", UOto.OfDummy("a"), UOto.OfDummy("u"));
            var snap2 = session.Singers.Publish(singerV2);
            Assert.NotSame(snap1, snap2);
            Assert.True(snap2.TryGetOto("u", out _));
            Assert.False(snap1.TryGetOto("u", out _));
        }

        [Fact]
        public void RecordWithExpressionUpdatesPartsWithoutStaleIndexCache() {
            var project = CreateSampleProject();
            var doc1 = MutableProjectBridge.FromMutable(project);
            var origPart = Assert.IsType<VoicePartDoc>(doc1.Parts[0]);
            Assert.True(doc1.TryGetPart(origPart.Id, out var found1));
            Assert.Same(origPart, found1);

            var editedPart = origPart with { Name = "Renamed" };
            var doc2 = doc1 with { Parts = doc1.Parts.SetItem(0, editedPart) };

            Assert.True(doc2.TryGetPart(origPart.Id, out var found2));
            Assert.Same(editedPart, found2);
            Assert.Equal("Renamed", found2.Name);
            // Original doc's index remains untouched.
            Assert.True(doc1.TryGetPart(origPart.Id, out var found1Again));
            Assert.Equal("Verse", found1Again.Name);
        }

        [Fact]
        public async Task AutoSaveFromProjectDocRoundTripsThroughUstxOnIoLane() {
            var ct = TestContext.Current.CancellationToken;
            await using var session = ProjectSession.CreateForTest();
            var project = CreateSampleProject();
            var pub = session.DocStore.Publish(MutableProjectBridge.FromMutable(project));

            string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "OpenUtau_DocAutoSaveTest_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tmpDir);
            string filePath = System.IO.Path.Combine(tmpDir, "test-autosave.ustx");
            try {
                await session.Lanes.RunAsync(Format.Ustx.SaveProjectWorkUnit.Shared, (filePath, pub.Doc), ct);

                Assert.True(System.IO.File.Exists(filePath));
                var reloaded = Format.Ustx.Load(filePath);
                Assert.Equal(project.Id, reloaded.Id);
                Assert.Equal(project.name, reloaded.name);
                Assert.Equal(project.tracks.Count, reloaded.tracks.Count);
                Assert.Equal(project.parts.Count, reloaded.parts.Count);
                var reloadedVp = Assert.IsType<UVoicePart>(reloaded.parts.First(p => p.Id == project.parts[0].Id));
                Assert.Equal(2, reloadedVp.notes.Count);
                Assert.Equal("a", reloadedVp.notes.First().lyric);
                Assert.Single(reloadedVp.curves);
                Assert.Single(reloadedVp.maskedCurves);
                Assert.NotNull(reloaded.expressions["clr"].options);
            } finally {
                try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void FromMutableHandlesUnsortedTimeSignaturesAndTempos() {
            var project = CreateSampleProject();
            // Simulate AddTimeSignatureCommand / AddTempoCommand inserting out-of-order before next-frame Validate.
            project.timeSignatures = new List<UTimeSignature> {
                new UTimeSignature(4, 3, 4),
                new UTimeSignature(0, 4, 4),
                new UTimeSignature(8, 6, 8),
            };
            project.tempos = new List<UTempo> {
                new UTempo(960, 140),
                new UTempo(0, 120),
                new UTempo(480, 130),
            };

            var doc = MutableProjectBridge.FromMutable(project);
            Assert.Equal(new[] { 0, 4, 8 }, doc.TimeAxis.TimeSignatures.Select(s => s.BarPosition));
            Assert.Equal(new[] { 0, 480, 960 }, doc.TimeAxis.Tempos.Select(t => t.Position));
            Assert.True(doc.TimeAxis.TickPosToMsPos(960) > 0);
        }

        [Fact]
        public void ToPhonemizerShellBuildsSinglePartWithoutNullCollections() {
            var project = CreateSampleProject();
            var doc = MutableProjectBridge.FromMutable(project);
            var vp = Assert.IsType<VoicePartDoc>(doc.Parts[0]);

            var (shell, track) = MutableProjectBridge.ToPhonemizerShell(doc, vp.Id, vp.TrackNo);
            Assert.NotNull(shell);
            Assert.NotNull(track);
            Assert.Equal(vp.TrackNo, shell.tracks.IndexOf(track!));
            Assert.Single(shell.parts);
            Assert.Single(shell.voiceParts);
            Assert.NotNull(shell.waveParts);
            Assert.Equal(vp.Notes.Length, shell.voiceParts[0].notes.Count);
            Assert.Empty(shell.voiceParts[0].curves);
            Assert.NotNull(track!.VoiceColorExp);
        }
    }
}

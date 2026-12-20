using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Doc.Tests {
    /// <summary>What a project read from a file goes through before the app uses it.</summary>
    [Collection(RenderSingletonCollection.Name)]
    public class LoadedProjectTest {
        static (UProject project, UVoicePart part) NewProject() {
            var project = new UProject();
            project.RegisterExpression(new UExpressionDescriptor("dynamics (curve)", "dyn", -60, 24, 0) {
                type = UExpressionType.Curve,
            });
            project.RegisterExpression(new UExpressionDescriptor("velocity", "vel", 0, 200, 100));
            var part = new UVoicePart { Duration = 1920 };
            project.parts.Add(part);
            return (project, part);
        }

        static (ProjectDoc doc, VoicePartDoc part) Normalize(UProject project) {
            var doc = ProjectDocReducers.NormalizeLoaded(MutableProjectBridge.FromMutable(project));
            return (doc, doc.Parts.OfType<VoicePartDoc>().First());
        }

        static UCurve Curve(string abbr) => new UCurve(abbr) { xs = { 0, 5 }, ys = { 10, 20 } };

        [Fact]
        public void DropsDataOfUnknownExpressions() {
            var (project, part) = NewProject();
            project.tracks[0].TrackExpressions.Add(new UExpressionDescriptor("track curve", "trkc", 0, 100, 0) {
                type = UExpressionType.Curve,
            });
            part.curves.AddRange(new[] { Curve("dyn"), Curve("gone"), Curve("trkc") });
            var note = UProject.CreateDefaultNote(60, 0, 480);
            note.phonemeExpressions.Add(new UExpression("vel") { index = 0, value = 80 });
            note.phonemeExpressions.Add(new UExpression("gone") { index = 0, value = 1 });
            part.notes.Add(note);

            var (_, loaded) = Normalize(project);

            Assert.Equal(new[] { "dyn", "trkc" }, loaded.Curves.Select(c => c.Abbr));
            Assert.Equal("vel", Assert.Single(loaded.Notes[0].PhonemeExpressions).Abbr);
        }

        [Fact]
        public void CleansUpNotes() {
            var (project, part) = NewProject();
            var note = UProject.CreateDefaultNote(60, 0, 3);
            note.phonemeOverrides.Add(new UPhonemeOverride { index = 0 });
            note.phonemeOverrides.Add(new UPhonemeOverride { index = 1, offset = 5 });
            part.notes.Add(note);

            var (_, loaded) = Normalize(project);

            Assert.Equal(10, loaded.Notes[0].Duration);
            Assert.Equal(1, Assert.Single(loaded.Notes[0].PhonemeOverrides).Index);
        }

        [Fact]
        public void PartsReachPastTheirNotesInTheProjectsOwnMeter() {
            var (project, part) = NewProject();
            project.timeSignatures = new() { new UTimeSignature(0, 3, 4) };
            part.Duration = 0;
            part.notes.Add(UProject.CreateDefaultNote(60, 0, 480 * 3));

            var (doc, loaded) = Normalize(project);

            // The note ends on bar 2, whose second beat is tick 4 * 480 in 3/4.
            Assert.Equal(480 * 4, loaded.Duration);
            Assert.Equal(loaded.GetMinDurTick(doc), loaded.Duration);
        }

        [Fact]
        public void UninstalledPhonemizersFallBackToTheDefault() {
            var (project, _) = NewProject();
            project.tracks[0].phonemizer = "Not.Installed";
            Assert.Equal(typeof(DefaultPhonemizer).FullName, Normalize(project).doc.Tracks[0].PhonemizerName);
        }

        [Fact]
        public void ACleanProjectIsLeftAlone() {
            var (project, part) = NewProject();
            part.notes.Add(UProject.CreateDefaultNote(60, 0, 480));
            var (doc, _) = Normalize(project);
            Assert.Same(doc, ProjectDocReducers.NormalizeLoaded(doc));
        }

        [Fact]
        public void KeepsTheRenderSettingsOfAMissingSinger() {
            var (project, _) = NewProject();
            project.tracks[0].Singer = USinger.CreateMissing("not installed");
            project.tracks[0].RendererSettings = new URenderSettings { renderer = Renderers.CLASSIC, resampler = "moresampler", wavtool = "wavtool" };

            var track = Normalize(project).doc.Tracks[0];

            Assert.Equal(new RenderSettingsDoc(Renderers.CLASSIC, "moresampler", "wavtool"), track.RendererSettings);
            // The settings are kept for when the singer is back, but nothing renders with them meanwhile.
            Assert.IsNotType<OpenUtau.Classic.ClassicRenderer>(Renderers.ResolveRenderer(track));
        }

        [Fact]
        public void ImportedTracksBringTheirExpressionsAndKeepTheirPhonemizers() {
            ProjectDoc Sample(string phonemizer, string expression, double bpm) {
                var (project, part) = NewProject();
                project.tempos = new() { new UTempo(0, bpm) };
                project.tracks[0].phonemizer = phonemizer;
                project.RegisterExpression(new UExpressionDescriptor(expression, expression, 0, 100, 0) { type = UExpressionType.Curve });
                part.curves.Add(Curve(expression));
                return MutableProjectBridge.FromMutable(project);
            }
            var open = Sample("a", "one", 100);
            var other = Sample("b", "two", 150);

            var merged = ProjectDocReducers.ImportTracks(open, new[] { other, other }, importTempo: false);

            Assert.Equal(new[] { "dyn", "vel", "one", "two" }, merged.Expressions.Select(kv => kv.Key));
            Assert.Equal(new[] { "a", "b", "b" }, merged.Tracks.Select(t => t.PhonemizerName));
            Assert.Equal(new[] { 0, 1, 2 }, merged.Tracks.Select(t => t.TrackNo));
            Assert.Equal(new[] { 0, 1, 2 }, merged.Parts.Select(p => p.TrackNo));
            Assert.Equal(100, merged.TimeAxis.Tempos[0].Bpm);
            Assert.Equal(150, ProjectDocReducers.ImportTracks(open, new[] { other }, importTempo: true).TimeAxis.Tempos[0].Bpm);
            // Imported expressions count as known, and the same project twice still gets unique ids.
            var loaded = ProjectDocReducers.NormalizeLoaded(merged);
            Assert.Equal(new[] { "one", "two", "two" }, loaded.Parts.Cast<VoicePartDoc>().Select(p => Assert.Single(p.Curves).Abbr));
            Assert.Equal(3, loaded.Parts.Select(p => p.Id).Distinct().Count());
        }

        static async Task<WorkGraph.WavePartData> WaitForWave(Guid partId) {
            var session = AppSession.Current;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            WorkGraph.WavePartData? data;
            while (!session.WorkGraph.TryGetWaveData(partId, out data)) {
                await Task.Delay(10, timeout.Token);
            }
            return data;
        }

        [Fact]
        public async Task WavePartsGetTheirAudioUnderTheirFinalIds() {
            string dir = Path.Combine(Path.GetTempPath(), $"OpenUtau.LoadedProject.{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try {
                // One second of silence.
                using (var writer = new NAudio.Wave.WaveFileWriter(Path.Combine(dir, "tone.wav"), new NAudio.Wave.WaveFormat(44100, 16, 2))) {
                    writer.Write(new byte[44100 * 4], 0, 44100 * 4);
                }
                var (project, _) = NewProject();
                var wave = new UWavePart { relativePath = "tone.wav" };
                var missing = new UWavePart { relativePath = "gone.wav", fileDurationMs = 500 };
                project.waveParts = new() { wave, missing };
                string file = Path.Combine(dir, "template.ustx");
                project.parts.Clear();
                project.ustxVersion = Format.Ustx.kUstxVersion;
                File.WriteAllText(file, Yaml.DefaultSerializer.Serialize(project));

                // A template's parts get new ids as it loads.
                Formats.LoadTemplate(file);

                var parts = DocManager.Inst.ProjectDoc.Parts.OfType<WavePartDoc>().ToArray();
                Assert.Equal(2, parts.Length);
                Assert.NotEqual(wave.Id, parts[0].Id);
                // At 120 BPM, 480 ticks are 500 ms.
                Assert.Equal(new[] { 960, 480 }, parts.Select(p => p.Duration));
                var data = await WaitForWave(parts[0].Id);
                Assert.False(data.Missing);
                Assert.Equal(44100 * 2, data.Samples.Length);
                Assert.True((await WaitForWave(parts[1].Id)).Missing);

                // Removing a part drops its audio; undo brings back both.
                DocManager.Inst.StartUndoGroup();
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(parts[0].Id));
                DocManager.Inst.EndUndoGroup();
                Assert.False(AppSession.Current.WorkGraph.TryGetWaveData(parts[0].Id, out _));
                DocManager.Inst.Undo();
                Assert.False((await WaitForWave(parts[0].Id)).Missing);
            } finally {
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(MutableProjectBridge.FromMutable(Format.Ustx.Create())));
                Directory.Delete(dir, true);
            }
        }
    }
}

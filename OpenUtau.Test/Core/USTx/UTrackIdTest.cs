using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.Core.USTx {
    /// <summary>
    /// Track ids: stable across save and load, unique within a project, and never shared by
    /// copies, imports or projects started from the same template.
    /// </summary>
    // ImportTracks publishes a LoadProjectNotification, swallowed here through DocManager's
    // command sink, which the render tests also own.
    [Collection(RenderSingletonCollection.Name)]
    public class UTrackIdTest : System.IDisposable {
        public void Dispose() => DocManager.Inst.CommandSink = null;

        static UProject RoundTrip(UProject project) {
            project.BeforeSave();
            string yaml = Yaml.DefaultSerializer.Serialize(project);
            project.AfterSave();
            var loaded = Yaml.DefaultDeserializer.Deserialize<UProject>(yaml);
            loaded.AfterLoad();
            return loaded;
        }

        static UProject ProjectWithTracks(params string[] names) {
            var project = new UProject();
            project.tracks.Clear();
            foreach (var name in names) {
                project.tracks.Add(new UTrack(name) { TrackNo = project.tracks.Count });
            }
            return project;
        }

        [Fact]
        public void NewTracksGetDistinctWellFormedIds() {
            var ids = Enumerable.Range(0, 200).Select(_ => new UTrack("x").Id).ToList();

            Assert.Equal(ids.Count, ids.Distinct().Count());
            Assert.All(ids, id => Assert.Matches("^t[a-z2-7]{10}$", id));
        }

        [Fact]
        public void IdsSurviveSaveAndLoad() {
            var project = ProjectWithTracks("Lead", "Harmony");
            var ids = project.tracks.Select(t => t.Id).ToList();

            var loaded = RoundTrip(project);

            Assert.Equal(ids, loaded.tracks.Select(t => t.Id));
            Assert.False(loaded.TrackIdsUnsaved);
        }

        /// <summary>The project as an older OpenUtau, without track ids, would have saved it.</summary>
        static string LegacyYaml(UProject project) {
            project.BeforeSave();
            string yaml = Yaml.DefaultSerializer.Serialize(project);
            project.AfterSave();
            string legacy = string.Join("\n", yaml.Replace("\r\n", "\n").Split('\n')
                .Where(line => !line.TrimStart(' ', '-').StartsWith("id: ")));
            Assert.DoesNotContain("id: t", legacy);
            return legacy;
        }

        [Fact]
        public void AProjectSavedWithoutIdsGetsThemOnLoadAndIsFlagged() {
            var project = ProjectWithTracks("Lead", "Harmony");

            var loaded = Yaml.DefaultDeserializer.Deserialize<UProject>(LegacyYaml(project));
            loaded.AfterLoad();

            Assert.All(loaded.tracks, t => Assert.True(t.HasId));
            Assert.Equal(2, loaded.tracks.Select(t => t.Id).Distinct().Count());
            Assert.True(loaded.TrackIdsUnsaved);
        }

        [Fact]
        public void ALegacyProjectIsUnmodifiedUntilItsIdsAreSharedAndSavingClearsBoth() {
            string directory = Path.Combine(Path.GetTempPath(), "OpenUtauTrackIdTest", System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "legacy.ustx");
            var original = ProjectWithTracks("Lead", "Harmony");
            // The header the format detection looks for, as in any saved file.
            original.ustxVersion = Ustx.kUstxVersion;
            File.WriteAllText(path, LegacyYaml(original));
            DocManager.Inst.CommandSink = _ => { };
            UProject? previous = null;
            // Ustx.Save also clears the recovery path and rewrites prefs.json, which outside
            // Windows lives in the user's real data directory: put both back afterwards.
            string prefsPath = PathManager.Inst.PrefsFilePath;
            byte[]? prefsBefore = File.Exists(prefsPath) ? File.ReadAllBytes(prefsPath) : null;
            string recoveryBefore = Preferences.Default.RecoveryPath;
            bool recoveredBefore = DocManager.Inst.Recovered;
            try {
                // Opened the way the app opens a file: ReadProject runs AfterLoad.
                var loaded = Formats.ReadProject(new[] { path })!;
                previous = DocManager.Inst.TakeProjectForTest(loaded);
                Assert.True(loaded.TrackIdsUnsaved);
                // Made-up ids alone are not a change: a plain open must not prompt on close.
                Assert.True(DocManager.Inst.ChangesSaved);

                // What the DAW manager does once a 1.3 plugin has been sent the ids.
                loaded.TrackIdsModified = true;
                Assert.False(DocManager.Inst.ChangesSaved);

                Ustx.Save(path, loaded);

                Assert.False(loaded.TrackIdsUnsaved);
                Assert.False(loaded.TrackIdsModified);
                Assert.True(DocManager.Inst.ChangesSaved);
                // And the saved file now carries the ids, so the next open keeps them.
                var reopened = Formats.ReadProject(new[] { path })!;
                Assert.Equal(loaded.tracks.Select(t => t.Id), reopened.tracks.Select(t => t.Id));
                Assert.False(reopened.TrackIdsUnsaved);
            } finally {
                if (previous != null) {
                    DocManager.Inst.TakeProjectForTest(previous);
                }
                Preferences.Default.RecoveryPath = recoveryBefore;
                DocManager.Inst.Recovered = recoveredBefore;
                if (prefsBefore != null) {
                    File.WriteAllBytes(prefsPath, prefsBefore);
                } else if (File.Exists(prefsPath)) {
                    File.Delete(prefsPath);
                }
                try {
                    Directory.Delete(directory, recursive: true);
                } catch (IOException) {
                    // A leftover temp directory is not worth failing a test over.
                }
            }
        }

        [Fact]
        public void DuplicateIdsAreResolvedOnLoadKeepingTheFirst() {
            var project = ProjectWithTracks("Lead", "Copy");
            project.tracks[1].Id = project.tracks[0].Id;

            var loaded = RoundTrip(project);

            Assert.Equal(project.tracks[0].Id, loaded.tracks[0].Id);
            Assert.NotEqual(loaded.tracks[0].Id, loaded.tracks[1].Id);
            Assert.True(loaded.TrackIdsUnsaved);
        }

        [Fact]
        public void ImportingTheSameProjectTwiceKeepsIdsUnique() {
            var target = ProjectWithTracks("Lead");
            string leadId = target.tracks[0].Id;
            var source = ProjectWithTracks("Imported");
            var first = RoundTrip(source);
            var second = RoundTrip(source);

            DocManager.Inst.CommandSink = _ => { };
            Formats.ImportTracks(target, new[] { first, second }, importTempo: false);

            Assert.Equal(3, target.tracks.Count);
            Assert.Equal(leadId, target.tracks[0].Id);
            Assert.Equal(3, target.tracks.Select(t => t.Id).Distinct().Count());
            // The replaced id is not in the undo history, so it has to make closing prompt.
            Assert.True(target.TrackIdsModified);
        }

        [Fact]
        public void ImportingDuplicateIdsMakesTheOpenProjectUnsaved() {
            var target = ProjectWithTracks("Lead");
            target.Saved = true;
            var copyOfItself = RoundTrip(target);
            DocManager.Inst.CommandSink = _ => { };
            var previous = DocManager.Inst.TakeProjectForTest(target);
            try {
                Assert.True(DocManager.Inst.ChangesSaved);

                Formats.ImportTracks(target, new[] { copyOfItself }, importTempo: false);

                Assert.NotEqual(target.tracks[0].Id, target.tracks[1].Id);
                Assert.False(DocManager.Inst.ChangesSaved);
            } finally {
                DocManager.Inst.TakeProjectForTest(previous);
            }
        }

        [Fact]
        public void ImportingDistinctIdsLeavesThemAlone() {
            var target = ProjectWithTracks("Lead");
            var other = RoundTrip(ProjectWithTracks("Other"));
            string otherId = other.tracks[0].Id;
            DocManager.Inst.CommandSink = _ => { };

            Formats.ImportTracks(target, new[] { other }, importTempo: false);

            Assert.Equal(otherId, target.tracks[1].Id);
            Assert.False(target.TrackIdsModified);
        }

        [Fact]
        public void ATrackAddedWithACopiedIdGetsItsOwn() {
            var project = ProjectWithTracks("Lead");
            var copy = new UTrack("Lead_copy") { Id = project.tracks[0].Id, TrackNo = 1 };

            new AddTrackCommand(project, copy).Execute();

            Assert.NotEqual(project.tracks[0].Id, copy.Id);
        }

        [Fact]
        public void UndoingATrackRemovalBringsBackTheSameId() {
            var project = ProjectWithTracks("Lead", "Harmony");
            var harmony = project.tracks[1];
            string id = harmony.Id;
            var remove = new RemoveTrackCommand(project, harmony);

            remove.Execute();
            remove.Unexecute();

            Assert.Same(harmony, project.tracks[1]);
            Assert.Equal(id, project.tracks[1].Id);
        }

        [Fact]
        public void ATemplateGetsNewIds() {
            var project = ProjectWithTracks("Lead", "Harmony");
            var before = new HashSet<string>(project.tracks.Select(t => t.Id));

            // As for a template saved before ids existed: its made-up ids are not changes.
            project.TrackIdsUnsaved = true;
            project.RegenerateTrackIds();

            Assert.False(project.TrackIdsUnsaved);
            Assert.DoesNotContain(project.tracks, t => before.Contains(t.Id));
            Assert.Equal(2, project.tracks.Select(t => t.Id).Distinct().Count());
        }
    }
}

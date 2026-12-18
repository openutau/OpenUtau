using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.Core.USTx {
    [Collection(RenderSingletonCollection.Name)]
    public class EntityIdTest : IDisposable {
        public void Dispose() => DocManager.Inst.CommandSink = null;

        static UProject SampleProject() {
            var project = new UProject();
            Ustx.AddDefaultExpressions(project);
            project.tracks.Clear();
            project.tracks.Add(new UTrack("Lead") { TrackNo = 0 });
            project.tracks.Add(new UTrack("Harmony") { TrackNo = 1 });

            var part0 = new UVoicePart { trackNo = 0, position = 0, Duration = 960, name = "LeadPart" };
            part0.notes.Add(project.CreateNote(60, 0, 240));
            part0.notes.Add(project.CreateNote(62, 240, 240));
            project.parts.Add(part0);

            var part1 = new UVoicePart { trackNo = 1, position = 480, Duration = 960, name = "HarmonyPart" };
            part1.notes.Add(project.CreateNote(64, 0, 240));
            project.parts.Add(part1);

            return project;
        }

        static UProject RoundTrip(UProject project) {
            project.BeforeSave();
            string yaml = Yaml.DefaultSerializer.Serialize(project);
            project.AfterSave();
            var loaded = Yaml.DefaultDeserializer.Deserialize<UProject>(yaml);
            loaded.AfterLoad();
            return loaded;
        }

        static string StripIds(UProject project) {
            project.BeforeSave();
            string yaml = Yaml.DefaultSerializer.Serialize(project);
            project.AfterSave();
            var lines = yaml.Replace("\r\n", "\n").Split('\n');
            var result = new List<string>();
            string? pendingBullet = null;
            foreach (var line in lines) {
                var trimmed = line.TrimStart(' ');
                if (trimmed.StartsWith("id: ")) {
                    continue;
                }
                if (trimmed.StartsWith("- id: ")) {
                    int indent = line.Length - trimmed.Length;
                    pendingBullet = new string(' ', indent) + "- ";
                    continue;
                }
                if (pendingBullet != null) {
                    result.Add(pendingBullet + line.Substring(pendingBullet.Length));
                    pendingBullet = null;
                } else {
                    result.Add(line);
                }
            }
            string legacy = string.Join("\n", result);
            Assert.DoesNotContain("id: ", legacy);
            return legacy;
        }

        [Fact]
        public void NewEntitiesGetDistinctNonEmptyUuids() {
            var project = SampleProject();

            Assert.NotEqual(Guid.Empty, project.Id);
            Assert.Equal(2, project.tracks.Select(t => t.Id).Where(id => id != Guid.Empty).Distinct().Count());
            Assert.Equal(2, project.parts.Select(p => p.Id).Where(id => id != Guid.Empty).Distinct().Count());
            var noteIds = project.parts.OfType<UVoicePart>().SelectMany(p => p.notes).Select(n => n.Id).ToList();
            Assert.Equal(3, noteIds.Where(id => id != Guid.Empty).Distinct().Count());
        }

        [Fact]
        public void IdsSurviveSaveAndLoad() {
            var project = SampleProject();
            var trackIds = project.tracks.Select(t => t.Id).ToList();
            var partIds = project.parts.Select(p => p.Id).ToList();
            var noteIds = project.parts.OfType<UVoicePart>().SelectMany(p => p.notes).Select(n => n.Id).ToList();

            var loaded = RoundTrip(project);

            Assert.Equal(project.Id, loaded.Id);
            Assert.Equal(trackIds, loaded.tracks.Select(t => t.Id));
            Assert.Equal(partIds, loaded.parts.Select(p => p.Id));
            Assert.Equal(noteIds, loaded.parts.OfType<UVoicePart>().SelectMany(p => p.notes).Select(n => n.Id));
        }

        [Fact]
        public void LegacyProjectWithoutIdsGetsUuidsOnLoadAndPersistsOnSave() {
            string dir = Path.Combine(Path.GetTempPath(), "OpenUtauEntityIdTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "legacy.ustx");
            var original = SampleProject();
            original.ustxVersion = Ustx.kUstxVersion;
            File.WriteAllText(path, StripIds(original));

            string prefsPath = PathManager.Inst.PrefsFilePath;
            byte[]? prefsBefore = File.Exists(prefsPath) ? File.ReadAllBytes(prefsPath) : null;
            string recoveryBefore = Preferences.Default.RecoveryPath;
            bool recoveredBefore = DocManager.Inst.Recovered;
            try {
                var loaded = Formats.ReadProject(new[] { path })!;
                Assert.Equal(Ustx.kUstxVersion, loaded.ustxVersion);
                Assert.NotEqual(Guid.Empty, loaded.Id);
                Assert.Equal(2, loaded.tracks.Select(t => t.Id).Where(id => id != Guid.Empty).Distinct().Count());
                Assert.Equal(2, loaded.parts.Select(p => p.Id).Where(id => id != Guid.Empty).Distinct().Count());
                var loadedNoteIds = loaded.parts.OfType<UVoicePart>().SelectMany(p => p.notes).Select(n => n.Id).ToList();
                Assert.Equal(3, loadedNoteIds.Where(id => id != Guid.Empty).Distinct().Count());

                Ustx.Save(path, loaded);

                var reopened = Formats.ReadProject(new[] { path })!;
                Assert.Equal(Ustx.kUstxVersion, reopened.ustxVersion);
                Assert.Equal(loaded.Id, reopened.Id);
                Assert.Equal(loaded.tracks.Select(t => t.Id), reopened.tracks.Select(t => t.Id));
                Assert.Equal(loaded.parts.Select(p => p.Id), reopened.parts.Select(p => p.Id));
                Assert.Equal(loadedNoteIds, reopened.parts.OfType<UVoicePart>().SelectMany(p => p.notes).Select(n => n.Id));
            } finally {
                Preferences.Default.RecoveryPath = recoveryBefore;
                DocManager.Inst.Recovered = recoveredBefore;
                if (prefsBefore != null) {
                    File.WriteAllBytes(prefsPath, prefsBefore);
                } else if (File.Exists(prefsPath)) {
                    File.Delete(prefsPath);
                }
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }

        [Fact]
        public void DuplicateIdsAreResolvedOnLoadKeepingTheFirst() {
            var project = SampleProject();
            project.tracks[1].Id = project.tracks[0].Id;
            project.parts[1].Id = project.parts[0].Id;
            var p0 = (UVoicePart)project.parts[0];
            var p1 = (UVoicePart)project.parts[1];
            p1.notes.First().Id = p0.notes.First().Id;

            var loaded = RoundTrip(project);

            Assert.Equal(project.tracks[0].Id, loaded.tracks[0].Id);
            Assert.NotEqual(loaded.tracks[0].Id, loaded.tracks[1].Id);
            Assert.Equal(project.parts[0].Id, loaded.parts[0].Id);
            Assert.NotEqual(loaded.parts[0].Id, loaded.parts[1].Id);
            var loadedNotes = loaded.parts.OfType<UVoicePart>().SelectMany(p => p.notes).ToList();
            Assert.Equal(p0.notes.First().Id, loadedNotes[0].Id);
            Assert.Equal(3, loadedNotes.Select(n => n.Id).Distinct().Count());
        }

        [Fact]
        public void ImportingTheSameProjectTwiceKeepsAllIdsUnique() {
            var target = SampleProject();
            var originalTrackIds = target.tracks.Select(t => t.Id).ToList();
            var originalPartIds = target.parts.Select(p => p.Id).ToList();
            var source = SampleProject();
            var first = RoundTrip(source);
            var second = RoundTrip(source);

            DocManager.Inst.CommandSink = _ => { };
            Formats.ImportTracks(target, new[] { first, second }, importTempo: false);

            Assert.Equal(originalTrackIds, target.tracks.Take(2).Select(t => t.Id));
            Assert.Equal(originalPartIds, target.parts.Take(2).Select(p => p.Id));
            Assert.Equal(6, target.tracks.Select(t => t.Id).Distinct().Count());
            Assert.Equal(6, target.parts.Select(p => p.Id).Distinct().Count());
            var noteIds = target.parts.OfType<UVoicePart>().SelectMany(p => p.notes).Select(n => n.Id).ToList();
            Assert.Equal(9, noteIds.Distinct().Count());
        }

        [Fact]
        public void CloningPartsAndNotesGeneratesFreshIds() {
            var project = SampleProject();
            var part = (UVoicePart)project.parts[0];
            var clone = (UVoicePart)part.Clone();

            Assert.NotEqual(part.Id, clone.Id);
            var origNotes = part.notes.Select(n => n.Id).ToHashSet();
            Assert.All(clone.notes, n => Assert.DoesNotContain(n.Id, origNotes));
        }

        [Fact]
        public void AddCommandsDeduplicateAndUndoPreservesOriginalIds() {
            var project = SampleProject();
            var dupTrack = new UTrack("Copy") { Id = project.tracks[0].Id, TrackNo = 2 };
            var addTrack = new AddTrackCommand(MutableProjectBridge.FromMutable(dupTrack, 2), 2);
            TestCommandRunner.Apply(project, addTrack);
            Assert.NotEqual(project.tracks[0].Id, addTrack.TrackId);

            var dupPart = new UVoicePart { Id = project.parts[0].Id, trackNo = 0, position = 1920, Duration = 480 };
            var part0 = (UVoicePart)project.parts[0];
            var existingNote = part0.notes.First();
            var dupNoteInPart = project.CreateNote(65, 0, 240);
            dupNoteInPart.Id = existingNote.Id;
            dupPart.notes.Add(dupNoteInPart);
            var addPart = new AddPartCommand(MutableProjectBridge.FromMutable(dupPart));
            TestCommandRunner.Apply(project, addPart);
            Assert.NotEqual(project.parts[0].Id, addPart.PartId);
            var addedPart = Assert.IsType<UVoicePart>(project.parts.First(p => p.Id == addPart.PartId));
            Assert.NotEqual(existingNote.Id, addedPart.notes.First().Id);

            // Cross-part note deduplication in AddNoteCommand (plus undo/redo preserving ID).
            var part1 = (UVoicePart)project.parts[1];
            var dupNoteCrossPart = NoteDoc.CreateDefault(67, 480, 240) with { Id = existingNote.Id };
            var addNote = new AddNoteCommand(part1.Id, dupNoteCrossPart);
            var addStep = TestCommandRunner.Apply(project, addNote);
            Assert.NotEqual(existingNote.Id, addNote.TargetNoteIds[0]);
            var assignedId = addNote.TargetNoteIds[0];
            TestCommandRunner.Revert(project, addStep);
            TestCommandRunner.Apply(project, addNote);
            Assert.Equal(assignedId, addNote.TargetNoteIds[0]);

            // Undo of removals keeps original ids intact.
            var trackToRemove = project.tracks[1];
            var trackId = trackToRemove.Id;
            var removeTrack = new RemoveTrackCommand(project, trackToRemove);
            var removeTrackStep = TestCommandRunner.Apply(project, removeTrack);
            TestCommandRunner.Revert(project, removeTrackStep);
            Assert.Equal(trackId, project.tracks[1].Id);

            var noteId = existingNote.Id;
            var removeNote = new RemoveNoteCommand(part0, existingNote);
            var removeNoteStep = TestCommandRunner.Apply(project, removeNote);
            TestCommandRunner.Revert(project, removeNoteStep);
            Assert.Equal(noteId, part0.notes.First(n => n == existingNote).Id);
        }

        [Fact]
        public void TemplateRegenerateIdsReplacesAllIds() {
            var project = SampleProject();
            var oldProjectId = project.Id;
            var oldTrackIds = project.tracks.Select(t => t.Id).ToHashSet();
            var oldPartIds = project.parts.Select(p => p.Id).ToHashSet();
            var oldNoteIds = project.parts.OfType<UVoicePart>().SelectMany(p => p.notes).Select(n => n.Id).ToHashSet();

            project.RegenerateIds();

            Assert.NotEqual(oldProjectId, project.Id);
            Assert.All(project.tracks, t => Assert.DoesNotContain(t.Id, oldTrackIds));
            Assert.All(project.parts, p => Assert.DoesNotContain(p.Id, oldPartIds));
            Assert.All(project.parts.OfType<UVoicePart>().SelectMany(p => p.notes), n => Assert.DoesNotContain(n.Id, oldNoteIds));
        }

        [Fact]
        public void LoadTemplateRegeneratesIdsBeforeLoadNotification() {
            string dir = Path.Combine(Path.GetTempPath(), "OpenUtauTemplateIdTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "template.ustx");
            var template = SampleProject();
            template.ustxVersion = Ustx.kUstxVersion;
            template.BeforeSave();
            File.WriteAllText(path, Yaml.DefaultSerializer.Serialize(template));
            template.AfterSave();

            LoadProjectNotification? received = null;
            DocManager.Inst.CommandSink = cmd => {
                if (cmd is LoadProjectNotification n) {
                    received = n;
                }
            };
            try {
                Formats.LoadTemplate(path);

                Assert.NotNull(received);
                var loaded = received!.project;
                Assert.False(loaded.Saved);
                Assert.Equal(string.Empty, loaded.FilePath);
                Assert.NotEqual(template.Id, loaded.Id);
                Assert.All(loaded.tracks, t => Assert.DoesNotContain(t.Id, template.tracks.Select(x => x.Id)));
                Assert.All(loaded.parts, p => Assert.DoesNotContain(p.Id, template.parts.Select(x => x.Id)));
                var templateNoteIds = template.parts.OfType<UVoicePart>().SelectMany(p => p.notes).Select(n => n.Id).ToHashSet();
                Assert.All(loaded.parts.OfType<UVoicePart>().SelectMany(p => p.notes), n => Assert.DoesNotContain(n.Id, templateNoteIds));
            } finally {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }
    }
}

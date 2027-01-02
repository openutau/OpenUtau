using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using OpenUtau.Core.DataBackup;
using Xunit;

namespace OpenUtau.Test.DataBackup {
    /// <summary>
    /// A backup is the data folder minus what is rebuilt anyway, and a restore puts it back over
    /// whatever is there. These cases cover the selection, the round trip, and the two ways an
    /// archive must be refused.
    /// </summary>
    public class DataFolderBackupTest : IDisposable {
        readonly string root = Path.Combine(Path.GetTempPath(), "openutau-backup-" + Guid.NewGuid().ToString("N"));

        public DataFolderBackupTest() {
            Directory.CreateDirectory(root);
        }

        public void Dispose() {
            try {
                Directory.Delete(root, true);
            } catch (IOException) {
                // A leftover temp folder is not worth failing a test over.
            }
        }

        string DataFolder() {
            var folder = Path.Combine(root, "data");
            Directory.CreateDirectory(folder);
            return folder;
        }

        string Touch(string folder, string relative, string content = "x") {
            var path = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        [Fact]
        public void BackupKeepsThePersonalFoldersAndDropsTheRebuiltOnes() {
            var data = DataFolder();
            Touch(data, Path.Combine("Singers", "singer", "character.txt"), "singer");
            Touch(data, "prefs.json", "{}");
            Touch(data, Path.Combine("Themes", "dark.yaml"), "theme");
            Touch(data, Path.Combine("Cache", "render.bin"), "cache");
            Touch(data, Path.Combine("Logs", "log.txt"), "log");
            Touch(data, Path.Combine("Dependencies", "python", "python.exe"), "runtime");

            var zip = Path.Combine(root, "backup.zip");
            DataFolderBackup.Create(data, zip);

            using var archive = ZipFile.OpenRead(zip);
            var names = archive.Entries.Select(entry => entry.FullName).ToList();
            Assert.Contains("Singers/singer/character.txt", names);
            Assert.Contains("prefs.json", names);
            Assert.Contains("Themes/dark.yaml", names);
            Assert.DoesNotContain(names, name => name.StartsWith("Cache/"));
            Assert.DoesNotContain(names, name => name.StartsWith("Logs/"));
            Assert.DoesNotContain(names, name => name.StartsWith("Dependencies/"));
            Assert.Contains(DataFolderBackup.MarkerEntry, names);
        }

        [Fact]
        public void BackupOfAnEmptyFolderIsStillABackup() {
            var data = DataFolder();
            var zip = Path.Combine(root, "empty.zip");

            var result = DataFolderBackup.Create(data, zip);

            Assert.Equal(0, result.Files);
            using var archive = ZipFile.OpenRead(zip);
            Assert.NotNull(archive.GetEntry(DataFolderBackup.MarkerEntry));
        }

        [Fact]
        public void RestorePutsTheFolderBack() {
            var data = DataFolder();
            Touch(data, Path.Combine("Singers", "singer", "character.txt"), "singer");
            Touch(data, "prefs.json", "{}");
            var zip = Path.Combine(root, "backup.zip");
            DataFolderBackup.Create(data, zip);

            var target = Path.Combine(root, "restored");
            var result = DataFolderBackup.Restore(zip, target);

            Assert.Equal(2, result.Files);
            Assert.Equal("singer", File.ReadAllText(Path.Combine(target, "Singers", "singer", "character.txt")));
            Assert.Equal("{}", File.ReadAllText(Path.Combine(target, "prefs.json")));
        }

        [Fact]
        public void RestoreOverwritesWhatItHasAndKeepsWhatItDoesNot() {
            var data = DataFolder();
            Touch(data, "prefs.json", "old");
            var zip = Path.Combine(root, "backup.zip");
            DataFolderBackup.Create(data, zip);

            var target = Path.Combine(root, "restored");
            Touch(target, "prefs.json", "current");
            Touch(target, "mine.txt", "keep");
            DataFolderBackup.Restore(zip, target);

            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "prefs.json")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "mine.txt")));
        }

        [Fact]
        public void RestoreRefusesAnArchiveThatIsNotABackup() {
            var data = DataFolder();
            Touch(data, "prefs.json", "{}");
            var zip = Path.Combine(root, "other.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) {
                var entry = archive.CreateEntry("something.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("not a backup");
            }

            Assert.Throws<InvalidDataException>(() => DataFolderBackup.Restore(zip, Path.Combine(root, "restored")));
        }

        [Fact]
        public void RestoreRefusesAnEntryThatPointsOutsideTheFolder() {
            var data = DataFolder();
            var zip = Path.Combine(root, "evil.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) {
                archive.CreateEntry(DataFolderBackup.MarkerEntry);
                var entry = archive.CreateEntry("../escaped.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("escaped");
            }

            var target = Path.Combine(root, "restored");
            Assert.Throws<InvalidDataException>(() => DataFolderBackup.Restore(zip, target));
            Assert.False(File.Exists(Path.Combine(root, "escaped.txt")));
        }

        [Fact]
        public void BackupWrittenInsideTheFolderDoesNotSwallowItself() {
            var data = DataFolder();
            Touch(data, "prefs.json", "{}");
            var zip = Path.Combine(data, "backup.zip");

            DataFolderBackup.Create(data, zip);

            using var archive = ZipFile.OpenRead(zip);
            Assert.DoesNotContain("backup.zip", archive.Entries.Select(entry => entry.FullName));
        }
    }
}

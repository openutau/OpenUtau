using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Serilog;

namespace OpenUtau.Core.DataBackup {
    /// <summary>
    /// The data folder as one zip, and back again.
    /// <para>
    /// The folder is what makes an installation personal — singers, resamplers, wavtools,
    /// dictionaries, templates, themes, preferences, note presets — and it is laid out
    /// differently on every platform, so until now moving to another machine meant knowing
    /// where the platform keeps it. A backup zip is the folder itself, relative to its root,
    /// which is the one piece of knowledge the restore needs.
    /// </para>
    /// <para>
    /// Three folders stay out: <c>Cache</c> and <c>Logs</c> are rebuilt and worthless, and
    /// <c>Dependencies</c> holds a prebuilt runtime for one platform (a Python, an ffmpeg), which
    /// would be wrong on the next machine rather than merely dead weight. The package manager
    /// re-creates it.
    /// </para>
    /// </summary>
    public static class DataFolderBackup {
        /// <summary>Marks a zip as a data folder backup rather than any other archive.</summary>
        public const string MarkerEntry = "OpenUtauDataBackup.txt";

        /// <summary>The first top-level folders the backup leaves out, in the order they are documented above.</summary>
        public static readonly IReadOnlyList<string> ExcludedFolders = new[] { "Cache", "Logs", "Dependencies" };

        /// <summary>What a backup or a restore touched.</summary>
        public readonly record struct Result(int Files, long Bytes);

        /// <summary>
        /// Writes <paramref name="dataPath"/> to <paramref name="zipPath"/>, relative to its root.
        /// </summary>
        /// <param name="progress">Receives the path of every file as it is written, for a progress line.</param>
        public static Result Create(string dataPath, string zipPath, Action<string>? progress = null) {
            if (!Directory.Exists(dataPath)) {
                throw new DirectoryNotFoundException($"Data folder not found: {dataPath}");
            }
            var folder = Path.GetFullPath(dataPath);
            var zip = Path.GetFullPath(zipPath);
            // Written next to the destination and moved at the end, so a failed backup never
            // replaces a good one with a half-written file.
            var partial = zip + ".part";
            int files = 0;
            long bytes = 0;
            try {
                using (var archive = ZipFile.Open(partial, ZipArchiveMode.Create)) {
                    var marker = archive.CreateEntry(MarkerEntry, CompressionLevel.NoCompression);
                    using (var writer = new StreamWriter(marker.Open())) {
                        writer.WriteLine("OpenUtau data folder backup");
                        writer.WriteLine($"Created {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                        writer.WriteLine($"From {folder}");
                    }
                    foreach (var file in Enumerate(folder, zip, partial)) {
                        var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
                        progress?.Invoke(relative);
                        archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
                        files++;
                        bytes += new FileInfo(file).Length;
                    }
                }
                File.Move(partial, zip, true);
                Log.Information($"Backed up data folder {folder} to {zip}: {files} files.");
                return new Result(files, bytes);
            } catch (Exception e) {
                Log.Error(e, $"Failed to back up data folder {folder}.");
                TryDelete(partial);
                throw;
            }
        }

        /// <summary>
        /// Copies a backup over <paramref name="dataPath"/>, overwriting what is there. Files the
        /// backup does not contain are kept, so a restore cannot delete something by omission.
        /// </summary>
        /// <param name="progress">Receives the path of every file as it is copied, for a progress line.</param>
        public static Result Restore(string zipPath, string dataPath, Action<string>? progress = null) {
            if (!File.Exists(zipPath)) {
                throw new FileNotFoundException($"Backup not found: {zipPath}", zipPath);
            }
            var folder = Path.GetFullPath(dataPath);
            var staging = Path.Combine(Path.GetTempPath(), "openutau-restore-" + Guid.NewGuid().ToString("N"));
            try {
                Extract(zipPath, staging);
                Directory.CreateDirectory(folder);
                int files = 0;
                long bytes = 0;
                foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)) {
                    var relative = Path.GetRelativePath(staging, file);
                    var target = Path.Combine(folder, relative);
                    progress?.Invoke(relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, true);
                    files++;
                    bytes += new FileInfo(file).Length;
                }
                Log.Information($"Restored data folder {folder} from {zipPath}: {files} files.");
                return new Result(files, bytes);
            } catch (Exception e) {
                Log.Error(e, $"Failed to restore data folder {folder} from {zipPath}.");
                throw;
            } finally {
                TryDeleteDirectory(staging);
            }
        }

        /// <summary>
        /// Unpacks into <paramref name="staging"/>, refusing anything that would land outside it and
        /// anything that is not one of these backups.
        /// </summary>
        static void Extract(string zipPath, string staging) {
            var root = Path.GetFullPath(staging);
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(root);
            using var archive = ZipFile.OpenRead(zipPath);
            if (archive.GetEntry(MarkerEntry) == null) {
                throw new InvalidDataException($"{zipPath} is not a data folder backup.");
            }
            foreach (var entry in archive.Entries) {
                if (entry.FullName == MarkerEntry) {
                    continue;
                }
                var name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/')) {
                    Directory.CreateDirectory(Path.Combine(root, name));
                    continue;
                }
                var path = Path.GetFullPath(Path.Combine(root, name));
                // A malformed archive must not be able to write outside the data folder.
                if (!path.StartsWith(prefix, StringComparison.Ordinal)) {
                    throw new InvalidDataException($"Backup entry {entry.FullName} points outside the data folder.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                entry.ExtractToFile(path, true);
            }
        }

        /// <summary>
        /// Every file of the folder except the excluded ones and the archive being written, which may
        /// sit inside the folder it describes.
        /// </summary>
        static IEnumerable<string> Enumerate(string folder, params string[] archives) {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) {
                var full = Path.GetFullPath(file);
                if (archives.Any(archive => string.Equals(full, archive, StringComparison.OrdinalIgnoreCase))) {
                    continue;
                }
                var relative = Path.GetRelativePath(folder, file);
                var first = relative.Split(Path.DirectorySeparatorChar, '/')[0];
                if (ExcludedFolders.Contains(first, StringComparer.OrdinalIgnoreCase)) {
                    continue;
                }
                yield return file;
            }
        }

        static void TryDelete(string file) {
            try {
                if (File.Exists(file)) {
                    File.Delete(file);
                }
            } catch (Exception e) {
                Log.Warning(e, $"Failed to delete {file}.");
            }
        }

        static void TryDeleteDirectory(string directory) {
            try {
                if (Directory.Exists(directory)) {
                    Directory.Delete(directory, true);
                }
            } catch (Exception e) {
                Log.Warning(e, $"Failed to delete {directory}.");
            }
        }
    }
}

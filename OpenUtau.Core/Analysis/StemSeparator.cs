using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Analysis {
    /// <summary>
    /// Manifest of a stem separator shipped inside an <c>.oudep</c> package, e.g. a vocal
    /// remover that turns a mixed song into a vocals-only track. The package declares a
    /// command, and OpenUtau runs it as a child process: that is the whole contract, so a
    /// separator can be a Python script, a native binary or anything else that can read a
    /// WAV and write one.
    ///
    /// <code>
    /// # stem-separator.yaml
    /// name: Vocal Remover
    /// command: python3
    /// args:
    ///   - scripts/separate.py
    ///   - "{input}"
    ///   - --stems
    ///   - vocals
    ///   - --format
    ///   - wav
    ///   - --out
    ///   - "{outdir}"
    /// timeout_seconds: 1800
    /// </code>
    ///
    /// <c>{input}</c> is the audio file of the part as it was imported, so a tool that only
    /// accepts WAV has to decode or convert it itself; <c>{outdir}</c> is a temporary
    /// directory the tool must write its result into, and <c>{package}</c> is the package
    /// root. The tool must leave exactly one file matching <see cref="output_glob"/> in
    /// <c>{outdir}</c>.
    /// </summary>
    public class StemSeparatorManifest {
        /// <summary>Display name shown in the transcribe dialog.</summary>
        public string name = string.Empty;
        /// <summary>Executable to run. A relative path is resolved against the package root.</summary>
        public string command = string.Empty;
        /// <summary>Optional override of <see cref="command"/> for one platform, e.g. <c>python</c> on Windows.</summary>
        public string command_linux = string.Empty;
        public string command_macos = string.Empty;
        public string command_windows = string.Empty;
        /// <summary>Arguments, one per list item. Placeholders are substituted, not shell-expanded.</summary>
        public string[] args = [];
        /// <summary>Upper bound for one separation; the process is killed when it expires.</summary>
        public double timeout_seconds = 1800;
        /// <summary>Pattern used to find the result inside <c>{outdir}</c>.</summary>
        public string output_glob = "*.wav";
    }

    /// <summary>
    /// A separator that was found in an installed package and is ready to run.
    /// </summary>
    public class StemSeparatorTool {
        public string PackageId = string.Empty;
        public string PackagePath = string.Empty;
        public StemSeparatorManifest Manifest = new StemSeparatorManifest();

        public string DisplayName => string.IsNullOrWhiteSpace(Manifest.name)
            ? PackageId
            : Manifest.name;

        /// <summary>
        /// Expands the placeholders of the manifest for one run. Kept separate from the
        /// process launch so it can be tested without spawning anything.
        /// </summary>
        public ProcessStartInfo CreateStartInfo(string inputPath, string outputDirectory) {
            var info = new ProcessStartInfo {
                FileName = ResolveCommand(PlatformCommand()),
                WorkingDirectory = PackagePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in Manifest.args ?? []) {
                info.ArgumentList.Add(Expand(arg, inputPath, outputDirectory));
            }
            return info;
        }

        /// <summary>The command to use on this platform, falling back to <see cref="StemSeparatorManifest.command"/>.</summary>
        public string PlatformCommand() {
            string overrideCommand =
                OperatingSystem.IsWindows() ? Manifest.command_windows :
                OperatingSystem.IsMacOS() ? Manifest.command_macos :
                Manifest.command_linux;
            return string.IsNullOrWhiteSpace(overrideCommand) ? Manifest.command : overrideCommand;
        }

        /// <summary>
        /// Resolves the command to something the OS can start. A bare name such as
        /// <c>python3</c> is looked up on PATH; anything with a separator must stay inside
        /// the package, so a manifest cannot point the launcher at an arbitrary path.
        /// </summary>
        public string ResolveCommand(string command) {
            var text = (command ?? string.Empty).Trim();
            if (text.Length == 0) throw new InvalidDataException("Stem separator has no command");
            if (Path.IsPathRooted(text)) {
                throw new InvalidDataException(
                    $"Stem separator command must be a name on PATH or a path inside the package: {text}");
            }
            // "python3" and friends are looked up on PATH; "scripts/run.py" belongs to the package.
            if (text.Contains('/') || text.Contains('\\')) {
                return RequireInsidePackage(Path.Combine(PackagePath, text), "command");
            }
            return text;
        }

        /// <summary>
        /// Full path of something that must live inside the package, rejecting <c>..</c> escapes.
        /// </summary>
        public string RequireInsidePackage(string path, string what) {
            var full = Path.GetFullPath(Path.Combine(PackagePath, path));
            if (!StemSeparatorRegistry.IsInside(PackagePath, full)) {
                throw new InvalidDataException(
                    $"Stem separator {what} resolves outside the package: {path}");
            }
            return full;
        }

        public string Expand(string arg, string inputPath, string outputDirectory) {
            return (arg ?? string.Empty)
                .Replace("{input}", inputPath, StringComparison.Ordinal)
                .Replace("{outdir}", outputDirectory, StringComparison.Ordinal)
                .Replace("{package}", PackagePath, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Separators of the installed packages. Filled by the package loader at startup, the
    /// same way themes and JavaScript phonemizers are.
    /// </summary>
    public static class StemSeparatorRegistry {
        static readonly List<StemSeparatorTool> tools = new List<StemSeparatorTool>();

        public static IReadOnlyList<StemSeparatorTool> Tools => tools;

        public static StemSeparatorTool? Default => tools.FirstOrDefault();

        public static void Register(StemSeparatorTool tool) {
            tools.RemoveAll(t => string.Equals(t.PackageId, tool.PackageId, StringComparison.Ordinal));
            tools.Add(tool);
            Log.Information("Registered stem separator {id} ({command})", tool.PackageId, tool.Manifest.command);
        }

        public static void Clear() => tools.Clear();

        /// <summary>
        /// True when <paramref name="path"/> is the directory or below it. Compares with a
        /// trailing separator so "stems2" is not treated as inside "stems", and ignores case
        /// where the file system does.
        /// </summary>
        public static bool IsInside(string directory, string path) {
            var root = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var target = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return target.StartsWith(root, comparison);
        }

        /// <summary>Reads a manifest and turns it into a runnable tool, or null when unusable.</summary>
        public static StemSeparatorTool? Load(string packagePath, string packageId, string manifestPath) {
            // The manifest path comes from oudep.yaml, so keep it inside the package.
            var path = Path.GetFullPath(Path.Combine(packagePath, manifestPath));
            if (!IsInside(packagePath, path)) {
                Log.Warning("Stem separator manifest escapes the package: {path}", manifestPath);
                return null;
            }
            if (!File.Exists(path)) {
                Log.Warning("Stem separator manifest not found: {path}", path);
                return null;
            }
            StemSeparatorManifest? manifest;
            try {
                manifest = Yaml.DefaultDeserializer.Deserialize<StemSeparatorManifest>(File.ReadAllText(path, Encoding.UTF8));
            } catch (Exception e) {
                Log.Error(e, "Failed to read stem separator manifest {path}", path);
                return null;
            }
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.command)) {
                Log.Warning("Stem separator manifest {path} has no command", path);
                return null;
            }
            if (manifest.args == null) manifest.args = [];
            if (manifest.timeout_seconds <= 0) manifest.timeout_seconds = 1800;
            if (string.IsNullOrWhiteSpace(manifest.output_glob)) manifest.output_glob = "*.wav";
            return new StemSeparatorTool {
                PackageId = packageId,
                PackagePath = packagePath,
                Manifest = manifest,
            };
        }
    }

    /// <summary>
    /// Runs a <see cref="StemSeparatorTool"/> over one audio file and returns the path of the
    /// vocals-only result. The result lives in a temporary directory that the caller owns
    /// and should delete.
    /// </summary>
    public static class StemSeparator {
        public static bool IsInstalled => StemSeparatorRegistry.Tools.Count > 0;

        public const string TempRootFolder = "stems";

        public static async Task<string> SeparateVocalsAsync(
            StemSeparatorTool tool,
            string inputPath,
            CancellationToken cancellationToken = default) {
            if (tool == null) throw new ArgumentNullException(nameof(tool));
            if (!File.Exists(inputPath)) throw new FileNotFoundException("Audio to separate not found", inputPath);

            var root = Path.Combine(PathManager.Inst.CachePath, TempRootFolder);
            var workDir = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            var outDir = Path.Combine(workDir, "out");
            Directory.CreateDirectory(outDir);

            using var process = new Process { StartInfo = tool.CreateStartInfo(inputPath, outDir) };

            var timeout = TimeSpan.FromSeconds(tool.Manifest.timeout_seconds);
            try {
                if (!process.Start()) throw new InvalidOperationException("Failed to start stem separator");
                // Both pipes are read to EOF rather than through DataReceived events: the reads
                // are then ordered with the exit, and nothing is appended from another thread.
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                using var timeoutCts = new CancellationTokenSource(timeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
                try {
                    await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    TryKill(process);
                    await TryReadAll(stdoutTask, stderrTask).ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested) throw;
                    throw new TimeoutException($"Stem separator timed out after {timeout.TotalSeconds:0}s");
                }

                string output = await stdoutTask.ConfigureAwait(false);
                string error = await stderrTask.ConfigureAwait(false);
                string detail = FirstLines(error + output, 4);

                if (process.ExitCode != 0) {
                    throw new InvalidOperationException(
                        $"Stem separator {tool.DisplayName} exited with code {process.ExitCode}" +
                        (detail.Length > 0 ? $": {detail}" : string.Empty));
                }

                var result = FindResult(outDir, tool.Manifest.output_glob);
                if (result == null) {
                    throw new InvalidOperationException(
                        $"Stem separator {tool.DisplayName} produced no {tool.Manifest.output_glob} in its output folder" +
                        (detail.Length > 0 ? $": {detail}" : string.Empty));
                }
                return result;
            } catch {
                // Only a successful run is worth keeping; a broken one leaves nothing behind.
                TryDelete(workDir);
                throw;
            }
        }

        /// <summary>Deletes the temporary folder a previous run returned a file from.</summary>
        public static void Cleanup(string resultPath) {
            if (string.IsNullOrEmpty(resultPath)) return;
            try {
                var dir = Path.GetDirectoryName(Path.GetDirectoryName(resultPath));
                var root = Path.Combine(PathManager.Inst.CachePath, TempRootFolder);
                if (dir != null && StemSeparatorRegistry.IsInside(root, dir)) {
                    TryDelete(dir);
                }
            } catch (Exception e) {
                Log.Warning(e, "Failed to clean up separated audio {path}", resultPath);
            }
        }

        /// <summary>
        /// The single file the tool produced. Several matches are an error rather than a
        /// guess: picking one would silently transcribe the wrong track.
        /// </summary>
        public static string? FindResult(string outputDirectory, string pattern) {
            if (!Directory.Exists(outputDirectory)) return null;
            var files = Directory.GetFiles(outputDirectory, string.IsNullOrWhiteSpace(pattern) ? "*.wav" : pattern)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToArray();
            if (files.Length == 0) return null;
            if (files.Length > 1) {
                throw new InvalidOperationException(
                    $"Stem separator wrote {files.Length} files matching {pattern} into its output folder, expected exactly one: " +
                    string.Join(", ", files.Select(Path.GetFileName)));
            }
            return files[0];
        }

        static async Task TryReadAll(Task<string> stdoutTask, Task<string> stderrTask) {
            try {
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            } catch (Exception e) {
                Log.Warning(e, "Failed to read stem separator output after killing it");
            }
        }

        static string FirstLines(string text, int count) {
            return string.Join(" / ", text
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Take(count));
        }

        static void TryKill(Process process) {
            try {
                if (!process.HasExited) process.Kill(true);
            } catch (Exception e) {
                Log.Warning(e, "Failed to kill stem separator process");
            }
        }

        static void TryDelete(string dir) {
            try {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            } catch (Exception e) {
                Log.Warning(e, "Failed to delete {dir}", dir);
            }
        }
    }
}

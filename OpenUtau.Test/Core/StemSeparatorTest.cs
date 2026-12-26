using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.Analysis;
using Xunit;

namespace OpenUtau.Core {
    /// <summary>
    /// A stem separator is a package that declares an external command, so the contract is
    /// just a manifest, placeholder expansion and a result file. These tests pin that
    /// contract: getting it wrong would surface as a silent "no vocals" transcription.
    /// </summary>
    public class StemSeparatorTest : IDisposable {
        readonly string root;

        public StemSeparatorTest() {
            root = Path.Combine(Path.GetTempPath(), "oudep-stem-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
        }

        public void Dispose() {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }

        string WriteManifest(string yaml, string name = "stem-separator.yaml") {
            var path = Path.Combine(root, name);
            File.WriteAllText(path, yaml);
            return path;
        }

        const string ManifestYaml = """
            name: Vocal Remover
            command: python3
            args:
              - scripts/separate.py
              - "{input}"
              - --stems
              - vocals
              - --format
              - wav
              - --out
              - "{outdir}"
            timeout_seconds: 900
            """;

        [Fact]
        public void ManifestIsRead() {
            WriteManifest(ManifestYaml);

            var tool = StemSeparatorRegistry.Load(root, "vocal-remover", "stem-separator.yaml");

            Assert.NotNull(tool);
            Assert.Equal("vocal-remover", tool!.PackageId);
            Assert.Equal("Vocal Remover", tool.DisplayName);
            Assert.Equal("python3", tool.Manifest.command);
            Assert.Equal(900, tool.Manifest.timeout_seconds);
            Assert.Equal(8, tool.Manifest.args.Length);
        }

        [Fact]
        public void MissingManifestIsIgnored() {
            Assert.Null(StemSeparatorRegistry.Load(root, "vocal-remover", "nope.yaml"));
        }

        [Theory]
        [InlineData("name: Broken\ncommand: ''\n")]
        [InlineData("name: Broken\n")]
        public void ManifestWithoutCommandIsRejected(string yaml) {
            WriteManifest(yaml);
            Assert.Null(StemSeparatorRegistry.Load(root, "broken", "stem-separator.yaml"));
        }

        [Fact]
        public void DefaultsAreFilledIn() {
            WriteManifest("name: Minimal\ncommand: runtool\n");
            var tool = StemSeparatorRegistry.Load(root, "minimal", "stem-separator.yaml");

            Assert.NotNull(tool);
            Assert.Empty(tool!.Manifest.args);
            Assert.Equal(1800, tool.Manifest.timeout_seconds);
            Assert.Equal("*.wav", tool.Manifest.output_glob);
        }

        [Fact]
        public void PlaceholdersAreExpandedPerRun() {
            WriteManifest(ManifestYaml);
            var tool = StemSeparatorRegistry.Load(root, "vocal-remover", "stem-separator.yaml")!;
            var input = Path.Combine(root, "song.wav");
            var outDir = Path.Combine(root, "out");

            var info = tool.CreateStartInfo(input, outDir);

            Assert.Equal("python3", info.FileName);
            Assert.Equal(
                new[] { "scripts/separate.py", input, "--stems", "vocals", "--format", "wav", "--out", outDir },
                info.ArgumentList.ToArray());
            // Runs with the package as its working directory, so relative paths in
            // the manifest point inside the package.
            Assert.Equal(tool.PackagePath, info.WorkingDirectory);
            Assert.False(info.UseShellExecute);
        }

        [Fact]
        public void RelativeCommandsLiveInThePackage() {
            WriteManifest("name: Native\ncommand: bin/separator\n");
            var tool = StemSeparatorRegistry.Load(root, "native", "stem-separator.yaml")!;

            Assert.Equal(Path.GetFullPath(Path.Combine(root, "bin", "separator")), tool.ResolveCommand("bin/separator"));
            Assert.True(Path.IsPathRooted(tool.ResolveCommand("bin/separator")));
        }

        [Fact]
        public void PlatformCommandOverridesTheDefault() {
            // Python is "python3" on Unix and "python" on Windows; one manifest serves both.
            WriteManifest("name: Py\ncommand: python3\ncommand_windows: python\n");
            var tool = StemSeparatorRegistry.Load(root, "py", "stem-separator.yaml")!;

            var expected = OperatingSystem.IsWindows() ? "python" : "python3";
            Assert.Equal(expected, tool.PlatformCommand());
            Assert.Equal(expected, tool.CreateStartInfo("/in.wav", "/out").FileName);
        }

        [Fact]
        public void MissingPlatformOverrideFallsBack() {
            WriteManifest(ManifestYaml);
            var tool = StemSeparatorRegistry.Load(root, "vocal-remover", "stem-separator.yaml")!;
            Assert.Equal("python3", tool.PlatformCommand());
        }

        [Fact]
        public void BareCommandsStayOnPath() {
            WriteManifest(ManifestYaml);
            var tool = StemSeparatorRegistry.Load(root, "vocal-remover", "stem-separator.yaml")!;
            Assert.Equal("python3", tool.ResolveCommand("python3"));
        }

        [Fact]
        public void ResultIsTheOnlyAudioTheToolWrote() {
            var outDir = Path.Combine(root, "out");
            Directory.CreateDirectory(outDir);

            Assert.Null(StemSeparator.FindResult(outDir, "*.wav"));

            var vocals = Path.Combine(outDir, "song_vocals.wav");
            File.WriteAllBytes(vocals, new byte[] { 0 });
            Assert.Equal(vocals, StemSeparator.FindResult(outDir, "*.wav"));

            // Anything else the tool wrote must not be mistaken for the vocals.
            File.WriteAllBytes(Path.Combine(outDir, "song_instrumental.wav"), new byte[] { 0 });
            Assert.Equal(vocals, StemSeparator.FindResult(outDir, "*_vocals.wav"));
        }

        [Fact]
        public void SeveralMatchesAreAnError() {
            var outDir = Path.Combine(root, "out");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(Path.Combine(outDir, "a_vocals.wav"), new byte[] { 0 });
            File.WriteAllBytes(Path.Combine(outDir, "b_vocals.wav"), new byte[] { 0 });

            // Picking one of them would silently transcribe the wrong track.
            var e = Assert.Throws<InvalidOperationException>(() => StemSeparator.FindResult(outDir, "*_vocals.wav"));
            Assert.Contains("expected exactly one", e.Message);
        }

        [Fact]
        public void ManifestCannotEscapeThePackage() {
            File.WriteAllText(Path.Combine(root, "..", "escape-stem.yaml"), "name: Outside\ncommand: python3\n");
            Assert.Null(StemSeparatorRegistry.Load(root, "escape", "../escape-stem.yaml"));
        }

        [Theory]
        [InlineData("../outside/tool")]
        [InlineData("/usr/bin/python3")]
        public void CommandMustStayInThePackageOrOnPath(string command) {
            WriteManifest("name: Sneaky\ncommand: python3\n");
            var tool = StemSeparatorRegistry.Load(root, "sneaky", "stem-separator.yaml")!;

            Assert.Throws<InvalidDataException>(() => tool.ResolveCommand(command));
        }

        [Fact]
        public void ContainmentIsNotAPrefixMatch() {
            var stems = Path.Combine(root, "stems");
            var sibling = Path.Combine(root, "stems2");

            // "stems2" starts with "stems" but is a different folder.
            Assert.False(StemSeparatorRegistry.IsInside(stems, Path.Combine(sibling, "x", "out")));
            Assert.True(StemSeparatorRegistry.IsInside(stems, Path.Combine(stems, "x", "out")));
            Assert.True(StemSeparatorRegistry.IsInside(stems, Path.Combine(stems, "out")));
        }

        [Fact]
        public void RegistryKeepsOneToolPerPackage() {
            StemSeparatorRegistry.Clear();
            try {
                WriteManifest(ManifestYaml);
                WriteManifest("name: Vocal Remover 2\ncommand: python3\n", "v2.yaml");

                StemSeparatorRegistry.Register(StemSeparatorRegistry.Load(root, "vocal-remover", "stem-separator.yaml")!);
                StemSeparatorRegistry.Register(StemSeparatorRegistry.Load(root, "vocal-remover", "v2.yaml")!);

                Assert.Single(StemSeparatorRegistry.Tools);
                Assert.Equal("Vocal Remover 2", StemSeparatorRegistry.Default!.DisplayName);
                Assert.True(StemSeparator.IsInstalled);
            } finally {
                StemSeparatorRegistry.Clear();
            }
            Assert.False(StemSeparator.IsInstalled);
        }

        [Fact]
        public void ExpansionToleratesUnknownPlaceholders() {
            WriteManifest("name: Odd\ncommand: tool\nargs:\n  - \"{input}|{outdir}|{package}|{other}\"\n");
            var tool = StemSeparatorRegistry.Load(root, "odd", "stem-separator.yaml")!;

            var expanded = tool.Expand(tool.Manifest.args[0], "/in.wav", "/out");

            Assert.Equal($"/in.wav|/out|{tool.PackagePath}|{{other}}", expanded);
        }
    }
}

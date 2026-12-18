using System;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using Xunit;

namespace OpenUtau.Test {
    /// <summary>
    /// The plugin scan itself is unchanged; these cases pin down which directories it now covers and
    /// that a directory declaring itself a plugin root still stops the walk.
    /// </summary>
    public class PluginSourcesTest : IDisposable {
        readonly string root = Path.Combine(Path.GetTempPath(), "openutau-plugins-" + Guid.NewGuid().ToString("N"));

        string plugins => Path.Combine(root, "Plugins");
        string dependencies => Path.Combine(root, "Dependencies");

        public PluginSourcesTest() {
            Directory.CreateDirectory(root);
        }

        public void Dispose() {
            try {
                Directory.Delete(root, true);
            } catch (IOException) {
                // A leftover temp folder is not worth failing a test over.
            }
        }

        // Separate segments, so the expected paths are built the same way as the scanned ones on
        // every platform.
        string Create(params string[] segments) {
            var path = Path.Combine(new[] { root }.Concat(segments).ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
            return path;
        }

        [Fact]
        public void DirectoriesStartWithPluginsThenPackagesInOrder() {
            Create("Dependencies", "b-package", "b.dll");
            Create("Dependencies", "a-package", "a.dll");

            var directories = PluginSources.Directories(plugins, dependencies);

            Assert.Equal(new[] { plugins, Path.Combine(dependencies, "a-package"), Path.Combine(dependencies, "b-package") },
                directories);
        }

        [Fact]
        public void DirectoriesIgnoreAMissingDependenciesFolder() {
            var directories = PluginSources.Directories(plugins, dependencies);

            Assert.Equal(new[] { plugins }, directories);
        }

        [Fact]
        public void AssembliesWalkNestedFolders() {
            var top = Create("Plugins", "top.dll");
            var nested = Create("Plugins", "nested", "singer", "voicebank.dll");

            var found = PluginSources.Assemblies(plugins).ToList();

            Assert.Equal(new[] { top, nested }, found);
        }

        [Fact]
        public void AssembliesStopAtAPluginRoot() {
            var top = Create("Plugins", "top.dll");
            Create("Plugins", "legacy", "plugin.txt");
            var hidden = Create("Plugins", "legacy", "hidden.dll");
            var deeper = Create("Plugins", "legacy", "data", "deeper.dll");

            var found = PluginSources.Assemblies(plugins).ToList();

            Assert.Equal(new[] { top }, found);
            Assert.DoesNotContain(hidden, found);
            Assert.DoesNotContain(deeper, found);
        }

        [Fact]
        public void AssembliesConcatenateInDirectoryOrder() {
            var pluginDll = Create("Plugins", "p.dll");
            var packageDll = Create("Dependencies", "pkg", "Package.dll");

            var found = PluginSources.Assemblies(PluginSources.Directories(plugins, dependencies)).ToList();

            Assert.Equal(new[] { pluginDll, packageDll }, found);
        }

        [Fact]
        public void AssembliesOfAMissingFolderAreEmpty() {
            Assert.Empty(PluginSources.Assemblies(Path.Combine(root, "nope")));
            Assert.Empty(PluginSources.Assemblies(""));
        }
    }
}

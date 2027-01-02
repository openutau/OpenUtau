using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Plugins;
using Xunit;

namespace OpenUtau.Test.Plugins {
    /// <summary>
    /// A package entry point points at an assembly; these cases cover resolving that path safely and
    /// reading what the assembly exports, which is all the loader does.
    /// </summary>
    public class PluginDllLoaderTest : IDisposable {
        readonly string package = Path.Combine(Path.GetTempPath(), "openutau-package-" + Guid.NewGuid().ToString("N"));

        public PluginDllLoaderTest() {
            Directory.CreateDirectory(package);
        }

        public void Dispose() {
            try {
                Directory.Delete(package, true);
            } catch (IOException) {
                // A leftover temp folder is not worth failing a test over.
            }
        }

        string Touch(params string[] segments) {
            var path = Path.Combine(new[] { package }.Concat(segments).ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
            return path;
        }

        [Fact]
        public void ResolveFindsTheFile() {
            var expected = Touch("lib", "MyPlugin.dll");

            Assert.Equal(Path.GetFullPath(expected), PluginDllLoader.Resolve(package, Path.Combine("lib", "MyPlugin.dll")));
        }

        [Theory]
        [InlineData("../outside.dll")]
        [InlineData("lib/../../outside.dll")]
        public void ResolveRefusesPathsOutsideThePackage(string relative) {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(package)!, "outside.dll"), "");

            Assert.Throws<ArgumentException>(() => PluginDllLoader.Resolve(package, relative));
        }

        [Fact]
        public void ResolveRefusesAMissingFile() {
            Assert.Throws<FileNotFoundException>(() => PluginDllLoader.Resolve(package, "lib/Missing.dll"));
        }

        [Fact]
        public void InspectFindsBatchEdits() {
            var assembly = typeof(SampleBatchEdit).Assembly.Location;

            var contents = PluginDllLoader.Inspect(assembly);

            // Compared by name: Assembly.LoadFile gives these types their own identity.
            Assert.Contains(typeof(SampleBatchEdit).FullName, contents.BatchEditTypes.Select(type => type.FullName));
        }

        [Fact]
        public void IsBuiltinRecognisesTheInTreeAssembly() {
            Assert.True(PluginDllLoader.IsBuiltin(Path.Combine("app", PluginDllLoader.BuiltinAssemblyName)));
            Assert.False(PluginDllLoader.IsBuiltin(Path.Combine("packages", "lib", "MyPlugin.dll")));
        }

        [Fact]
        public void InspectOfSomethingThatIsNotAnAssemblyIsEmpty() {
            var file = Touch("not-an-assembly.dll");

            var contents = PluginDllLoader.Inspect(file);

            Assert.Empty(contents.BatchEditTypes);
            Assert.Empty(contents.PhonemizerTypes);
        }
    }

    /// <summary>A minimal batch edit, so the export filters have something real to find.</summary>
    public class SampleBatchEdit : BatchEdit {
        public string Name => "Sample";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) { }
    }
}

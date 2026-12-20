using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using OpenUtau.Api;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Util;

namespace OpenUtau.Core {
    /// <summary>
    /// A package entry point that points at a managed assembly:
    /// <code>
    /// entrypoints:
    ///   - loader: PluginDll
    ///     path: lib/MyPlugin.dll
    /// </code>
    /// The assembly is then treated exactly like one dropped into the plugin folder: the exported
    /// batch edits show up in the note menu, the exported phonemizers in the singer dialog. There is
    /// no second scan and no second menu.
    /// </summary>
    public static class PluginDll {
        /// <summary>The loader name a package manifest uses to declare one.</summary>
        public const string LoaderName = "PluginDll";

        /// <summary>What one assembly exports, before anything has been registered.</summary>
        public class Contents {
            /// <summary>The loaded assembly, or null when the file is not a managed assembly.</summary>
            public Assembly? Assembly { get; init; }
            public IReadOnlyList<Type> PhonemizerTypes { get; init; } = Array.Empty<Type>();
            public IReadOnlyList<Type> BatchEditTypes { get; init; } = Array.Empty<Type>();
        }

        /// <summary>
        /// The absolute path of an entry point, refusing anything that resolves outside the package,
        /// the same way <see cref="Js.JsSandbox"/> guards a script entry point.
        /// </summary>
        public static string Resolve(string packagePath, string relativePath) {
            ArgumentException.ThrowIfNullOrEmpty(packagePath);
            ArgumentException.ThrowIfNullOrEmpty(relativePath);
            var root = Path.GetFullPath(packagePath);
            var path = Path.GetFullPath(Path.Combine(root, relativePath));
            var prefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) {
                throw new ArgumentException($"Entry point {relativePath} is outside of package {packagePath}.", nameof(relativePath));
            }
            if (!File.Exists(path)) {
                throw new FileNotFoundException($"Entry point {relativePath} not found in package {packagePath}.", path);
            }
            return path;
        }

        /// <summary>
        /// Reads what an assembly exports, without registering anything, so the filters can be
        /// exercised without a running application.
        /// </summary>
        /// <param name="file">The assembly to inspect.</param>
        /// <param name="isBuiltin">
        /// True for the built-in assembly, whose batch edits are already in the menu with localized
        /// names and must not be added a second time as external ones.
        /// </param>
        public static Contents Inspect(string file, bool isBuiltin = false) {
            var contents = new Contents();
            if (!LibraryLoader.IsManagedAssembly(file)) {
                return contents;
            }
            var phonemizers = new List<Type>();
            var batchEdits = new List<Type>();
            var assembly = Assembly.LoadFile(file);
            foreach (var type in assembly.GetExportedTypes()) {
                if (!type.IsAbstract && type.IsSubclassOf(typeof(Phonemizer))) {
                    phonemizers.Add(type);
                }
                if (!isBuiltin
                    && typeof(BatchEdit).IsAssignableFrom(type)
                    && !type.IsInterface
                    && !type.IsAbstract
                    && type.GetConstructor(Type.EmptyTypes) != null) {
                    batchEdits.Add(type);
                }
            }
            return new Contents { Assembly = assembly, PhonemizerTypes = phonemizers, BatchEditTypes = batchEdits };
        }
    }
}

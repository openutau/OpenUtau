using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OpenUtau.Core {
    /// <summary>
    /// Where managed plugin assemblies come from.
    ///
    /// `Plugins` has held them since the beginning: any assembly there is scanned for phonemizers
    /// and batch edits, and the batch edits end up in the piano roll's note menu. Packages in
    /// `Dependencies` can hold the same kind of assembly, so a package that ships one works after a
    /// restart with nothing copied by hand — no second loader, no second menu.
    ///
    /// The scanning itself is unchanged; only the set of roots grows. This type exists so the walk
    /// and the root list can be exercised without a running app.
    /// </summary>
    public static class PluginSources {
        /// <summary>
        /// A directory holding this file is a plugin root of its own: it is not descended into, and
        /// its own assemblies are ignored. Older plugins ship it to keep their data folders out of
        /// the scan.
        /// </summary>
        public const string StopFileName = "plugin.txt";

        /// <summary>
        /// Every directory whose assemblies are scanned: the plugin folder first, then each installed
        /// package, in a stable order so a name collision resolves the same way on every start.
        /// </summary>
        public static IReadOnlyList<string> Directories(string pluginsPath, string dependenciesPath) {
            ArgumentException.ThrowIfNullOrEmpty(pluginsPath);
            var directories = new List<string> { pluginsPath };
            if (!string.IsNullOrEmpty(dependenciesPath) && Directory.Exists(dependenciesPath)) {
                // One package per folder. Sorted, because the file system order is not.
                directories.AddRange(Directory
                    .EnumerateDirectories(dependenciesPath, "*", SearchOption.TopDirectoryOnly)
                    .OrderBy(directory => Path.GetFileName(directory), StringComparer.OrdinalIgnoreCase));
            }
            return directories;
        }

        /// <summary>
        /// The assemblies under one root, depth first, skipping any directory that declares itself a
        /// plugin root with <see cref="StopFileName"/>.
        /// </summary>
        public static IEnumerable<string> Assemblies(string root) {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) {
                yield break;
            }
            if (File.Exists(Path.Combine(root, StopFileName))) {
                yield break;
            }
            foreach (var file in Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly)) {
                yield return file;
            }
            foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly)) {
                foreach (var file in Assemblies(directory)) {
                    yield return file;
                }
            }
        }

        /// <summary>The assemblies of every installed source, in the order of <see cref="Directories"/>.</summary>
        public static IEnumerable<string> Assemblies(IEnumerable<string> directories) =>
            directories.SelectMany(Assemblies);
    }
}

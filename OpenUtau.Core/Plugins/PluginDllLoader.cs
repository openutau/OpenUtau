using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using OpenUtau.Api;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Plugins {
    /// <summary>
    /// Loads plugin assemblies, the same way whether one sits in the plugin folder or arrives
    /// through a package entry point:
    /// <code>
    /// entrypoints:
    ///   - loader: PluginDll
    ///     path: lib/MyPlugin.dll
    /// </code>
    /// One class owns the whole path — the folder scan, the entry point path guard, and the
    /// registration of what an assembly exports — so a packaged assembly and a dropped-in one end
    /// up in the menu and the singer dialog the same way, with no second scan and no second menu.
    /// </summary>
    public class PluginDllLoader {
        /// <summary>
        /// The loader name a package manifest uses to declare one. Kept as it was published, so
        /// packages already in the wild keep loading.
        /// </summary>
        public const string EntrypointLoaderName = "PluginDll";

        /// <summary>
        /// The in-tree plugin assembly, loaded from next to the executable. Its batch edits are
        /// already in the menu with localized names, so they are not added again as external ones.
        /// </summary>
        public const string BuiltinAssemblyName = "OpenUtau.Plugin.Builtin.dll";

        /// <summary>What one assembly exports, before anything has been registered.</summary>
        public class Contents {
            /// <summary>The loaded assembly, or null when the file is not a managed assembly.</summary>
            public Assembly? Assembly { get; init; }
            public IReadOnlyList<Type> PhonemizerTypes { get; init; } = Array.Empty<Type>();
            public IReadOnlyList<Type> BatchEditTypes { get; init; } = Array.Empty<Type>();
        }

        readonly List<Type> folderBatchEdits = new List<Type>();

        /// <summary>
        /// Batch edits per installed package, so <see cref="ClearPackages"/> can take one away
        /// without reloading the rest.
        /// </summary>
        readonly Dictionary<string, List<Type>> packageBatchEdits =
            new Dictionary<string, List<Type>>(StringComparer.Ordinal);

        /// <summary>
        /// The batch edits the note menu offers on top of the in-tree ones: those from the plugin
        /// folder first, then those the installed packages declared.
        /// </summary>
        public IReadOnlyList<Type> BatchEditTypes { get; private set; } = Array.Empty<Type>();

        /// <summary>
        /// Loads the in-tree assembly and everything under the plugin folder. Called once at
        /// startup, before the packages are loaded.
        /// </summary>
        public void LoadStartup() {
            var files = new List<string>();
            files.Add(Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory), BuiltinAssemblyName));
            Directory.CreateDirectory(PathManager.Inst.PluginsPath);
            // An older build may have left a copy of the in-tree assembly in the plugin folder.
            string oldBuiltin = Path.Combine(PathManager.Inst.PluginsPath, BuiltinAssemblyName);
            if (File.Exists(oldBuiltin)) {
                File.Delete(oldBuiltin);
            }
            files.AddRange(Files(PathManager.Inst.PluginsPath));
            foreach (var file in files) {
                Load(file);
            }
        }

        /// <summary>
        /// Registers what one assembly exports.
        /// </summary>
        /// <param name="file">The assembly to load.</param>
        /// <param name="packageId">
        /// The package that ships the assembly, when it comes from an entry point instead of the
        /// plugin folder. Package batch edits are remembered per package.
        /// </param>
        public void Load(string file, string? packageId = null) {
            try {
                var contents = Inspect(file);
                // Registering the ONNX workloads the assembly declares belongs with loading it, so a
                // plugin gets the same treatment from either place.
                if (contents.Assembly != null) {
                    OnnxWorkloadRegistry.RegisterAssembly(contents.Assembly);
                }
                // The in-tree assembly is already in the menu; only its phonemizers are wanted here.
                var batchEditTypes = IsBuiltin(file) ? Array.Empty<Type>() : contents.BatchEditTypes;
                if (contents.PhonemizerTypes.Count == 0 && batchEditTypes.Count == 0) {
                    Log.Information($"Skipping {file}");
                    return;
                }
                foreach (var type in contents.PhonemizerTypes) {
                    PhonemizerFactory.Get(type);
                }
                if (batchEditTypes.Count > 0) {
                    if (packageId == null) {
                        folderBatchEdits.AddRange(batchEditTypes);
                    } else {
                        if (!packageBatchEdits.TryGetValue(packageId, out var types)) {
                            types = new List<Type>();
                            packageBatchEdits[packageId] = types;
                        }
                        types.AddRange(batchEditTypes);
                    }
                    RebuildBatchEditTypes();
                }
            } catch (Exception e) {
                Log.Warning(e, $"Failed to load {file}.");
            }
        }

        /// <summary>
        /// Forgets the batch edits of installed packages, before their entry points are loaded again.
        /// Called at the same point as <see cref="CustomTheme.ClearPackageThemes"/>, so uninstalling
        /// a package also takes its menu items away. Phonemizers of a package are not forgotten,
        /// because a loaded assembly cannot be unloaded anyway.
        /// </summary>
        public void ClearPackages() {
            if (packageBatchEdits.Count == 0) {
                return;
            }
            packageBatchEdits.Clear();
            RebuildBatchEditTypes();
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

        /// <summary>True for the in-tree assembly, which keeps its batch edits out of the menu.</summary>
        public static bool IsBuiltin(string file) {
            return Path.GetFileName(file) == BuiltinAssemblyName;
        }

        /// <summary>
        /// Reads what an assembly exports, without registering anything, so the filters can be
        /// exercised without a running application.
        /// </summary>
        public static Contents Inspect(string file) {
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
                if (typeof(BatchEdit).IsAssignableFrom(type)
                    && !type.IsInterface
                    && !type.IsAbstract
                    && type.GetConstructor(Type.EmptyTypes) != null) {
                    batchEdits.Add(type);
                }
            }
            return new Contents { Assembly = assembly, PhonemizerTypes = phonemizers, BatchEditTypes = batchEdits };
        }

        void RebuildBatchEditTypes() {
            var types = new List<Type>(folderBatchEdits);
            foreach (var typesOfPackage in packageBatchEdits.Values) {
                types.AddRange(typesOfPackage);
            }
            BatchEditTypes = types;
        }

        /// <summary>
        /// The assemblies under a plugin folder, depth first, skipping any folder that declares itself
        /// a plugin root with a plugin.txt.
        /// </summary>
        static IEnumerable<string> Files(string root) {
            if (File.Exists(Path.Combine(root, "plugin.txt"))) {
                yield break;
            }
            foreach (var file in Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly)) {
                yield return file;
            }
            foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly)) {
                foreach (var file in Files(directory)) {
                    yield return file;
                }
            }
        }
    }
}

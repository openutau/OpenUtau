using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using SharpCompress.Archives;
using SharpCompress.Readers;
using OpenUtau.Core.Util;

namespace OpenUtau.Core {
    public class RegistryMirror {
        public string url = string.Empty;
        public string hash = string.Empty;
    }
    public class RegistryVersion {
        public string version = string.Empty;
        public RegistryMirror[] mirrors = [];
        /// <summary>
        /// Optional single download URL, for hand written indexes that do not list mirrors.
        /// The parser folds it into <see cref="mirrors"/>.
        /// </summary>
        public string url = string.Empty;
        /// <summary>Optional hash of <see cref="url"/>, same "sha256:..." format as a mirror.</summary>
        public string hash = string.Empty;
    }
    public class RegistrySoftware {
        public string id = string.Empty;
        public Dictionary<string, string> names = new Dictionary<string, string>();
        public string category = string.Empty;
        public string[] developers = [];
        public string homepage_url = string.Empty;
        public string download_page_url = string.Empty;
        public string[] tags = [];
        public RegistryVersion[] versions = [];

        public string LocalizedName() {
            if (names.TryGetValue("en", out var n)) return n;
            if (names.Values.FirstOrDefault() is string v) return v;
            return id;
        }
    }

    public class OudepEntrypoint {
        /// <summary>
        /// Loader type that determines how this entry point is processed.
        /// E.g. "ThemeLoader", "DllLoader".
        /// </summary>
        public string loader = string.Empty;

        /// <summary>
        /// Path local to the package root pointing to the entry point file.
        /// </summary>
        public string path = string.Empty;
    }

    public class OudepMetadata {
        public string id = string.Empty;
        [Obsolete] public string? name = null;
        public string version = string.Empty;
        public string description = string.Empty;
        [Obsolete] public string @class = string.Empty;
        public OudepEntrypoint[] entrypoints = [];
    }

    public class PackageManager : SingletonBase<PackageManager> {
        public const string OudepExt = ".oudep";
        /// <summary>The index shipped by the OpenUtau project; always the first source.</summary>
        public const string OfficialSourceUrl = PluginSourceUrls.Official;

        /// <summary>
        /// All configured sources, official first. The official entry is materialized on
        /// first use so its enabled flag can be persisted like any other source.
        /// </summary>
        public IReadOnlyList<PluginSourceConfig> GetSources() {
            var sources = Preferences.Default.PluginSources;
            var official = sources.FirstOrDefault(s => PluginSourceUrls.IsOfficial(s.url));
            if (official == null) {
                official = new PluginSourceConfig {
                    url = OfficialSourceUrl,
                    name = "OpenUtau",
                };
                sources.Insert(0, official);
            }
            return sources;
        }

        /// <summary>
        /// Adds an external source. Returns the existing entry when the URL is already
        /// configured, so adding twice is harmless.
        /// </summary>
        public PluginSourceConfig AddSource(string url, string name = "") {
            var sources = Preferences.Default.PluginSources;
            var existing = sources.FirstOrDefault(s => string.Equals(
                PluginSourceUrls.Normalize(s.url), PluginSourceUrls.Normalize(url), StringComparison.OrdinalIgnoreCase));
            if (existing != null) {
                existing.enabled = true;
                if (!string.IsNullOrWhiteSpace(name)) existing.name = name.Trim();
                Preferences.Save();
                return existing;
            }
            var source = new PluginSourceConfig {
                url = url.Trim(),
                name = (name ?? string.Empty).Trim(),
            };
            var officialIndex = sources.FindIndex(s => PluginSourceUrls.IsOfficial(s.url));
            if (officialIndex >= 0) {
                sources.Insert(officialIndex + 1, source);
            } else {
                sources.Add(source);
            }
            Preferences.Save();
            return source;
        }

        /// <summary>Whether a source can be removed. The official source cannot.</summary>
        public bool CanRemoveSource(PluginSourceConfig source) =>
            source != null && !PluginSourceUrls.IsOfficial(source.url);

        public void RemoveSource(string url) {
            var sources = Preferences.Default.PluginSources;
            var removed = sources.RemoveAll(s => string.Equals(
                PluginSourceUrls.Normalize(s.url), PluginSourceUrls.Normalize(url), StringComparison.OrdinalIgnoreCase));
            if (removed > 0) {
                Preferences.Save();
            }
        }

        public void SetSourceEnabled(string url, bool enabled) {
            var source = Preferences.Default.PluginSources.FirstOrDefault(s => string.Equals(
                PluginSourceUrls.Normalize(s.url), PluginSourceUrls.Normalize(url), StringComparison.OrdinalIgnoreCase));
            if (source == null) return;
            // Saved even when the value looks unchanged: the caller holds the same instance
            // and has usually flipped the flag already, so this call only persists it.
            source.enabled = enabled;
            Preferences.Save();
        }

        /// <summary>
        /// Fetches every enabled source and merges them. A source that fails is reported
        /// in <see cref="PluginCatalog.Failures"/> and does not affect the others.
        /// </summary>
        public async Task<PluginCatalog> FetchCatalogAsync(CancellationToken cancellationToken = default) {
            var configured = GetSources().Where(s => s.enabled).ToList();
            var results = new List<PluginSourceIndex>();
            var failures = new List<PluginSourceFailure>();

            var tasks = configured.Select(async source => {
                try {
                    var index = await PluginSourceClient.FetchAsync(source, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(source.name)) {
                        index.Name = source.name.Trim();
                    }
                    return (index, failure: (PluginSourceFailure?)null);
                } catch (Exception e) {
                    Log.Warning(e, "Failed to fetch plugin source {url}", source.url);
                    return (index: (PluginSourceIndex?)null, failure: new PluginSourceFailure {
                        Url = source.url,
                        Name = string.IsNullOrWhiteSpace(source.name)
                            ? PluginSourceUrls.HostOf(source.url)
                            : source.name,
                        Error = e.Message,
                    });
                }
            }).ToList();
            var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var (index, failure) in completed) {
                if (index != null) results.Add(index);
                if (failure != null) failures.Add(failure);
            }

            var catalog = PluginCatalog.Merge(results);
            catalog.Failures.AddRange(failures);
            return catalog;
        }

        /// <summary>
        /// The packages of all enabled sources, without the per-source bookkeeping.
        /// </summary>
        public async Task<List<RegistrySoftware>> FetchRegistryAsync() {
            var catalog = await FetchCatalogAsync().ConfigureAwait(false);
            return catalog.Entries.Select(e => e.Software).ToList();
        }

        public class InstalledEntrypoint {
            public OudepMetadata Package { get; set; } = null!;
            public OudepEntrypoint Entrypoint { get; set; } = null!;
            public string PackagePath { get; set; } = string.Empty;
            public string EntrypointPath => Path.Combine(PackagePath, Entrypoint.path);
        }

        public Task<List<InstalledEntrypoint>> GetInstalledEntrypointsAsync() => Task.Run(GetInstalledEntrypoints);

        public List<InstalledEntrypoint> GetInstalledEntrypoints() {
            var list = new List<InstalledEntrypoint>();
            var depPath = PathManager.Inst.DependencyPath;
            if (!Directory.Exists(depPath)) {
                return list;
            }
            foreach (var dir in Directory.GetDirectories(depPath)) {
                list.AddRange(GetEntrypoints(dir));
            }
            return list;
        }

        /// <summary>
        /// Reads the entry points of the package extracted in <paramref name="dir"/>.
        /// </summary>
        public static List<InstalledEntrypoint> GetEntrypoints(string dir) {
            var list = new List<InstalledEntrypoint>();
            OudepMetadata? metadata = null;
            try {
                var yamlPath = Path.Combine(dir, "oudep.yaml");
                using var reader = new StreamReader(yamlPath, Encoding.UTF8);
                metadata = Core.Yaml.DefaultDeserializer.Deserialize<OudepMetadata>(reader) ?? new OudepMetadata();
                if (string.IsNullOrEmpty(metadata.id)) {
                    metadata.id = Path.GetFileName(dir);
                }
                if (string.IsNullOrEmpty(metadata.version)) {
                    metadata.version = string.Empty;
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to read oudep.yaml in {dir}", dir);
                return list;
            }

            // Collect entry points from the entrypoints array
            if (metadata.entrypoints != null) {
                foreach (var ep in metadata.entrypoints) {
                    try {
                        if (string.IsNullOrEmpty(ep.loader) || string.IsNullOrEmpty(ep.path)) {
                            Log.Warning("Skipping entrypoint in package {id} with empty loader or path", metadata.id);
                            continue;
                        }
                        list.Add(new InstalledEntrypoint {
                            Package = metadata,
                            Entrypoint = ep,
                            PackagePath = dir,
                        });
                    } catch (Exception e) {
                        Log.Error(e, "Failed to load entrypoint '{path}' in package {id}", ep.path, metadata.id);
                    }
                }
            }

            // Fallback: if no entrypoints defined but @class is set, treat the package root as a single entry point
            if ((metadata.entrypoints == null || metadata.entrypoints.Length == 0) && !string.IsNullOrEmpty(metadata.@class)) {
                try {
                    list.Add(new InstalledEntrypoint {
                        Package = metadata,
                        Entrypoint = new OudepEntrypoint { loader = metadata.@class, path = string.Empty },
                        PackagePath = dir,
                    });
                } catch (Exception e) {
                    Log.Error(e, "Failed to load fallback @class entrypoint in package {id}", metadata.id);
                }
            }
            return list;
        }

        public async Task<List<OudepMetadata>> GetInstalledAsync() {
            var list = new List<OudepMetadata>();
            var depPath = PathManager.Inst.DependencyPath;
            if (!Directory.Exists(depPath)) {
                return list;
            }
            return await Task.Run(() => {
                var dirs = Directory.GetDirectories(depPath);
                var results = dirs.Select(dir => {
                    try {
                        var yamlPath = Path.Combine(dir, "oudep.yaml");
                        using var reader = new StreamReader(yamlPath, Encoding.UTF8);
                        var metadata = Core.Yaml.DefaultDeserializer.Deserialize<OudepMetadata>(reader) ?? new OudepMetadata();
                        if (string.IsNullOrEmpty(metadata.id)) {
                            metadata.id = Path.GetFileName(dir);
                        }
                        if (string.IsNullOrEmpty(metadata.version)) {
                            metadata.version = string.Empty;
                        }
                        return metadata;
                    } catch (Exception e) {
                        Log.Error($"Failed to read oudep.yaml in {dir} {e}");
                        return null;
                    }
                }).Where(r => r != null).Select(r => r!).ToList();
                return results;
            });
        }

        static string GetSha256Hex(byte[] data) {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(data);
            var sb = new StringBuilder();
            foreach (var b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private class VersionStringComparer : IComparer<string> {
            public int Compare(string? x, string? y) {
                var a = x ?? string.Empty;
                var b = y ?? string.Empty;
                if (Version.TryParse(a, out var va) && Version.TryParse(b, out var vb)) {
                    return va.CompareTo(vb);
                }
                if (Version.TryParse(a, out _)) return 1;
                if (Version.TryParse(b, out _)) return -1;
                return string.Compare(a, b, StringComparison.Ordinal);
            }
        }

        private static readonly IComparer<string> VersionComparer = new VersionStringComparer();

        /// <summary>Version order used everywhere a "latest" version is picked.</summary>
        public static int CompareVersions(string? x, string? y) => VersionComparer.Compare(x, y);

        /// <summary>
        /// A package id is also its folder name under Dependencies, so it must not escape
        /// that folder or contain characters a file name cannot hold.
        /// </summary>
        public static bool IsValidPackageName(string id) {
            if (id.Contains("..") || Path.IsPathRooted(id)) return false;
            return !Path.GetInvalidFileNameChars().Any(c => id.Contains(c));
        }

        private static bool IsValidRelativePath(string path) {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.Contains("..") || Path.IsPathRooted(path)) return false;
            return !Path.GetInvalidPathChars().Any(c => path.Contains(c));
        }

        public static string GetLatestVersionString(RegistryVersion[] versions) {
            if (versions == null || versions.Length == 0) return string.Empty;
            return versions.OrderByDescending(v => v.version, VersionComparer).First().version;
        }

        public async Task InstallAsync(RegistrySoftware software, IProgress<int>? progress = null) {
            ArgumentNullException.ThrowIfNull(software);
            if (software.versions == null || software.versions.Length == 0) throw new ArgumentException("No versions available");
            var version = software.versions.OrderByDescending(v => v.version, VersionComparer).First();
            if (version.mirrors == null || version.mirrors.Length == 0) throw new ArgumentException("No mirrors available");
            string cacheDir = PathManager.Inst.CachePath;
            Directory.CreateDirectory(cacheDir);

            // Mirrors of one version are interchangeable: the first one that answers wins.
            Exception? lastError = null;
            byte[]? data = null;
            RegistryMirror? used = null;
            foreach (var mirror in version.mirrors) {
                try {
                    data = await DownloadAsync(mirror.url, progress);
                    used = mirror;
                    break;
                } catch (Exception e) {
                    Log.Warning(e, "Failed to download {url}", mirror.url);
                    lastError = e;
                }
            }
            if (data == null || used == null) {
                throw new InvalidOperationException($"Failed to download any mirror of {software.id}", lastError);
            }

            var hash = used.hash; // "sha256:..."
            if (!string.IsNullOrEmpty(hash) && hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) {
                var expected = hash.Substring("sha256:".Length).ToLowerInvariant();
                var actual = GetSha256Hex(data);
                if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)) {
                    throw new InvalidOperationException("Downloaded file hash does not match expected value");
                }
            } else {
                Log.Warning("Package {id} {version} has no sha256 hash, installing unverified download",
                    software.id, version.version);
            }
            using (var ms = new MemoryStream(data)) {
                await InstallFromStreamAsync(ms, software.id, version.version);
            }
        }

        static async Task<byte[]> DownloadAsync(string url, IProgress<int>? progress) {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) {
                throw new ArgumentException($"Not an absolute URL: {url}");
            }
            byte[] data;
            if (uri.IsFile) {
                var path = uri.LocalPath;
                if (!File.Exists(path)) throw new FileNotFoundException("Package not found", path);
                data = await File.ReadAllBytesAsync(path);
                progress?.Report(100);
            } else {
                using var client = new HttpClient();
                client.Timeout = TimeSpan.FromMinutes(5);
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var contentLength = response.Content.Headers.ContentLength;
                using var responseStream = await response.Content.ReadAsStreamAsync();
                using var ms = new MemoryStream();
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                if (contentLength.HasValue && progress != null) progress.Report(0);
                while ((read = await responseStream.ReadAsync(buffer, 0, buffer.Length)) > 0) {
                    ms.Write(buffer, 0, read);
                    totalRead += read;
                    if (contentLength.HasValue && progress != null) {
                        var percent = (int)(totalRead * 100 / contentLength.Value);
                        progress.Report(Math.Min(100, percent));
                    }
                }
                if (progress != null) progress.Report(100);
                data = ms.ToArray();
            }
            return data;
        }

        public async Task UninstallAsync(string id) {
            if (string.IsNullOrEmpty(id)) throw new ArgumentNullException(nameof(id));
            var basePath = Path.Combine(PathManager.Inst.DependencyPath, id);
            if (!Directory.Exists(basePath)) return;
            try {
                await Task.Run(() => Directory.Delete(basePath, true));
            } catch (Exception e) {
                Log.Warning(e, "Failed to uninstall dependency {id}", id);
                throw;
            } finally {
                DocManager.Inst.ExecuteCmd(new PackagesChangedNotification());
            }
        }

        public async Task InstallFromFileAsync(string archivePath) {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read);
            await InstallFromStreamAsync(stream, string.Empty, string.Empty);
        }

        public async Task InstallFromStreamAsync(Stream stream, string expectedId, string expectedVersion) {
            using var archive = ArchiveFactory.OpenArchive(stream, new ReaderOptions());
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, "Installing dependency"));
            var metadataEntry = archive.Entries.FirstOrDefault(e => e.Key == "oudep.yaml");
            if (metadataEntry == null) {
                throw new ArgumentException("Missing oudep.yaml");
            }
            OudepMetadata metadata;
            using (var entryStream = metadataEntry.OpenEntryStream()) {
                using var reader = new StreamReader(entryStream, Encoding.UTF8);
                metadata = Core.Yaml.DefaultDeserializer.Deserialize<OudepMetadata>(reader);
            }
            if (!string.IsNullOrEmpty(expectedId) && metadata.id != expectedId ||
                !string.IsNullOrEmpty(expectedVersion) && metadata.version != expectedVersion) {
                throw new ArgumentException("Archive metadata does not match expected id/version");
            }
            var id = metadata.id;
            if (string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(metadata.name)) {
                id = metadata.name;
            }
            if (string.IsNullOrEmpty(id) || !IsValidPackageName(id)) {
                throw new ArgumentException("Invalid package id");
            }

            // Validate entrypoints if present
            if (metadata.entrypoints != null && metadata.entrypoints.Length > 0) {
                foreach (var ep in metadata.entrypoints) {
                    if (string.IsNullOrEmpty(ep.loader)) {
                        throw new ArgumentException($"Entrypoint is missing 'loader' field: {ep.path}");
                    }
                    if (string.IsNullOrEmpty(ep.path) || !IsValidRelativePath(ep.path)) {
                        throw new ArgumentException($"Invalid entrypoint path: {ep.path}");
                    }
                }
            } else if (string.IsNullOrEmpty(metadata.@class)) {
                throw new ArgumentException("Missing entrypoints and @class in oudep.yaml");
            }

            await Task.Run(() => {
                var basePath = Path.Combine(PathManager.Inst.DependencyPath, id);
                try {
                    if (Directory.Exists(basePath)) {
                        Directory.Delete(basePath, true);
                    }
                } catch (Exception e) {
                    Log.Error(e, $"Failed to remove old dependency folder {basePath}");
                }
                foreach (var entry in archive.Entries) {
                    if (string.IsNullOrEmpty(entry.Key) || !IsValidRelativePath(entry.Key)) {
                        continue;
                    }
                    var filePath = Path.GetFullPath(Path.Combine(basePath, entry.Key));
                    if (!filePath.StartsWith(Path.GetFullPath(basePath), StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }
                    var dir = Path.GetDirectoryName(filePath);
                    if (!entry.IsDirectory && !string.IsNullOrEmpty(dir)) {
                        Directory.CreateDirectory(dir);
                        entry.WriteToFile(filePath);
                    }
                }
            });
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Installed dependency \"{id}\""));
            DocManager.Inst.ExecuteCmd(new PackagesChangedNotification());
        }

        public string? GetInstalledPath(string id) {
            var path = Path.Combine(PathManager.Inst.DependencyPath, id);
            if (Directory.Exists(path)) {
                return path;
            }
            return null;
        }
    }
}

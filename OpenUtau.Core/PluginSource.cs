using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.Core {
    /// <summary>
    /// One package index (a "plugin source") the package manager reads. The official
    /// index is always present; any number of external sources can be added by URL.
    /// </summary>
    public class PluginSourceConfig {
        /// <summary>
        /// Absolute http(s) or file:// URL of the index document. Doubles as the identity
        /// of the source, so the same index cannot be added twice.
        /// </summary>
        public string url = string.Empty;
        /// <summary>
        /// Display name. Empty means "use the name declared by the index, else the host".
        /// </summary>
        public string name = string.Empty;
        public bool enabled = true;

        public PluginSourceConfig Clone() => new PluginSourceConfig {
            url = url,
            name = name,
            enabled = enabled,
        };
    }

    /// <summary>
    /// Parsed contents of one source: the packages it lists plus the metadata the index
    /// declares about itself.
    /// </summary>
    public class PluginSourceIndex {
        public string Url { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Schema { get; set; } = string.Empty;
        public List<RegistrySoftware> Packages { get; set; } = new List<RegistrySoftware>();

        public string DisplayName => !string.IsNullOrEmpty(Name) ? Name : PluginSourceUrls.HostOf(Url);
    }

    /// <summary>
    /// URL handling and validation for plugin sources. Kept separate from the parser so
    /// the dialogs and the tests can validate input without touching the network.
    /// </summary>
    public static class PluginSourceUrls {
        /// <summary>
        /// The index shipped by the OpenUtau project. It is always listed first and is the
        /// only source that is not user removable.
        /// </summary>
        public const string Official = "https://openutau.github.io/svs-index/registry/v1/softwares/all.json";

        public static bool IsOfficial(string url) =>
            string.Equals(Normalize(url), Normalize(Official), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Trimmed, without a trailing slash, so the same index compares equal regardless
        /// of how it was typed.
        /// </summary>
        public static string Normalize(string url) {
            var trimmed = (url ?? string.Empty).Trim();
            return trimmed.Length == 0 ? string.Empty : trimmed.TrimEnd('/');
        }

        /// <summary>
        /// Turns what a user pastes into an absolute URL: a full http(s) or file:// URL, a
        /// local path, or a bare host/path that is assumed to be https.
        /// </summary>
        public static bool TryNormalizeUserInput(string input, out string url, out string error) {
            url = string.Empty;
            error = string.Empty;
            var text = (input ?? string.Empty).Trim();
            if (text.Length == 0) {
                error = "empty";
                return false;
            }

            if (Uri.TryCreate(text, UriKind.Absolute, out var absolute) && !string.IsNullOrEmpty(absolute.Scheme)) {
                // A Windows drive letter also parses as a one letter scheme, so only treat
                // the known schemes as URLs and let the path branch below take the rest.
                if (absolute.Scheme is "http" or "https" or "file") {
                    // Normalized so that ".../index.json" and ".../index.json/" are the same
                    // source and cannot be added twice.
                    url = Normalize(absolute.ToString());
                    return true;
                }
                if (absolute.Scheme.Length > 1) {
                    error = "unsupported scheme";
                    return false;
                }
            }

            if (Path.IsPathRooted(text) || File.Exists(text) || Directory.Exists(text)) {
                url = new Uri(Path.GetFullPath(text)).AbsoluteUri;
                return true;
            }

            if (Uri.TryCreate("https://" + text, UriKind.Absolute, out var guessed) &&
                guessed.Host.Contains('.')) {
                url = guessed.ToString();
                return true;
            }

            error = "invalid url";
            return false;
        }

        public static string HostOf(string url) {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) {
                return uri.IsFile ? uri.LocalPath : uri.Host;
            }
            return url;
        }

        /// <summary>
        /// Resolves a reference found inside an index (a mirror or download URL) against
        /// the index URL, so a source can be a plain static folder.
        /// </summary>
        public static bool TryResolve(string sourceUrl, string reference, out string absolute) {
            absolute = string.Empty;
            var text = (reference ?? string.Empty).Trim();
            if (text.Length == 0) return false;

            if (Uri.TryCreate(text, UriKind.Absolute, out var asIs) && asIs.Scheme.Length > 1) {
                if (asIs.Scheme is "http" or "https" or "file") {
                    absolute = asIs.ToString();
                    return true;
                }
                return false;
            }

            if (Path.IsPathRooted(text)) {
                absolute = new Uri(Path.GetFullPath(text)).AbsoluteUri;
                return true;
            }

            if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var baseUri)) return false;
            if (baseUri.IsFile) {
                var dir = Path.GetDirectoryName(baseUri.LocalPath);
                if (string.IsNullOrEmpty(dir)) return false;
                absolute = new Uri(Path.GetFullPath(Path.Combine(dir, text))).AbsoluteUri;
                return true;
            }
            if (Uri.TryCreate(baseUri, text, out var resolved)) {
                absolute = resolved.ToString();
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Reads an index document. Three shapes are accepted, so an existing official-style
    /// registry can be published as an external source without changes:
    ///
    /// <code>
    /// { "schema": "openutau-source/v1", "name": "My plugins", "items": [ ... ] }
    /// { "items": [ ... ] }            // official svs-index layout
    /// [ ... ]                         // bare array
    /// </code>
    ///
    /// Each item is a <see cref="RegistrySoftware"/>. Relative mirror URLs are resolved
    /// against the index URL, and a version may carry a single "url" instead of mirrors.
    /// </summary>
    public static class PluginSourceParser {
        public const string SchemaV1 = "openutau-source/v1";

        static readonly string[] PackageArrayKeys = { "items", "softwares", "packages" };

        public static PluginSourceIndex Parse(string json, string sourceUrl) {
            var index = new PluginSourceIndex { Url = sourceUrl };
            JsonNode? root;
            try {
                root = JsonNode.Parse(json);
            } catch (JsonException e) {
                throw new InvalidDataException($"Plugin source is not valid JSON: {sourceUrl}", e);
            }

            JsonArray? array = null;
            if (root is JsonArray bare) {
                array = bare;
            } else if (root is JsonObject obj) {
                index.Schema = ReadString(obj, "schema") ?? string.Empty;
                index.Name = ReadString(obj, "name") ?? ReadString(obj, "title") ?? string.Empty;
                foreach (var key in PackageArrayKeys) {
                    if (obj[key] is JsonArray found) {
                        array = found;
                        break;
                    }
                }
                if (array == null && obj["id"] != null) {
                    // A single package document, so one file can serve one plugin.
                    array = new JsonArray(obj.DeepClone());
                }
            }
            if (array == null) {
                throw new InvalidDataException($"Plugin source has no package list: {sourceUrl}");
            }

            foreach (var item in array) {
                if (item == null) continue;
                RegistrySoftware? software;
                try {
                    software = Json.Deserialize<RegistrySoftware>(item);
                } catch (Exception e) {
                    Log.Warning(e, "Skipping unreadable package in {url}", sourceUrl);
                    continue;
                }
                if (software == null || string.IsNullOrWhiteSpace(software.id)) continue;
                if (!PackageManager.IsValidPackageName(software.id)) {
                    Log.Warning("Skipping package with invalid id {id} in {url}", software.id, sourceUrl);
                    continue;
                }
                if (!IsPlugin(software)) continue;
                NormalizeSoftware(software, sourceUrl);
                if (software.versions.Length == 0) continue;
                index.Packages.Add(software);
            }
            return index;
        }

        /// <summary>
        /// The official index also lists engines and models, so it is filtered by tag.
        /// An external source that does not use tags is taken at face value.
        /// </summary>
        static bool IsPlugin(RegistrySoftware software) {
            if (software.tags == null || software.tags.Length == 0) return true;
            return software.tags.Contains("oudep");
        }

        static void NormalizeSoftware(RegistrySoftware software, string sourceUrl) {
            software.names ??= new Dictionary<string, string>();
            software.developers ??= Array.Empty<string>();
            software.tags ??= Array.Empty<string>();
            software.versions ??= Array.Empty<RegistryVersion>();
            foreach (var version in software.versions) {
                if (version == null) continue;
                version.version ??= string.Empty;
                var mirrors = new List<RegistryMirror>();
                foreach (var mirror in version.mirrors ?? Array.Empty<RegistryMirror>()) {
                    if (mirror == null || string.IsNullOrWhiteSpace(mirror.url)) continue;
                    if (!PluginSourceUrls.TryResolve(sourceUrl, mirror.url, out var resolved)) {
                        Log.Warning("Skipping mirror with unsupported URL {url} in {source}",
                            mirror.url, sourceUrl);
                        continue;
                    }
                    mirrors.Add(new RegistryMirror { url = resolved, hash = mirror.hash ?? string.Empty });
                }
                // Convenience for hand written indexes: one download URL instead of mirrors.
                if (mirrors.Count == 0 && !string.IsNullOrWhiteSpace(version.url) &&
                    PluginSourceUrls.TryResolve(sourceUrl, version.url, out var single)) {
                    mirrors.Add(new RegistryMirror { url = single, hash = version.hash ?? string.Empty });
                }
                version.mirrors = mirrors.ToArray();
            }
            // A version nothing can be downloaded from would only offer a broken install.
            software.versions = software.versions
                .Where(v => v != null && v.mirrors != null && v.mirrors.Length > 0)
                .ToArray();
        }

        static string? ReadString(JsonObject obj, string key) {
            var node = obj[key];
            if (node == null) return null;
            try {
                return node.GetValue<string>();
            } catch {
                return null;
            }
        }
    }

    /// <summary>Why one source could not be read.</summary>
    public class PluginSourceFailure {
        public string Url { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public override string ToString() => $"{Name} ({Url}): {Error}";
    }

    /// <summary>One installable package, together with the source it came from.</summary>
    public class PluginCatalogEntry {
        public RegistrySoftware Software { get; set; } = new RegistrySoftware();
        public string SourceUrl { get; set; } = string.Empty;
        public string SourceName { get; set; } = string.Empty;
        public bool FromOfficialSource { get; set; }
        public string LatestVersion => PackageManager.GetLatestVersionString(Software.versions);
    }

    /// <summary>
    /// The packages of every enabled source, after duplicates are resolved: a package id
    /// listed by several sources is offered once, at its highest version.
    /// </summary>
    public class PluginCatalog {
        public List<PluginCatalogEntry> Entries { get; } = new List<PluginCatalogEntry>();
        public List<PluginSourceFailure> Failures { get; } = new List<PluginSourceFailure>();

        /// <summary>
        /// Merges fetched indexes. Sources must be passed in priority order (official
        /// first): on a version tie the earlier source wins.
        /// </summary>
        public static PluginCatalog Merge(IEnumerable<PluginSourceIndex> indexes, bool officialFirst = true) {
            var catalog = new PluginCatalog();
            var byId = new Dictionary<string, PluginCatalogEntry>(StringComparer.Ordinal);
            int position = 0;
            foreach (var index in indexes) {
                bool official = officialFirst && position == 0 && PluginSourceUrls.IsOfficial(index.Url);
                foreach (var software in index.Packages) {
                    var entry = new PluginCatalogEntry {
                        Software = software,
                        SourceUrl = index.Url,
                        SourceName = index.DisplayName,
                        FromOfficialSource = official,
                    };
                    if (byId.TryGetValue(software.id, out var existing)) {
                        if (PackageManager.CompareVersions(entry.LatestVersion, existing.LatestVersion) <= 0) {
                            continue;
                        }
                    }
                    byId[software.id] = entry;
                }
                position++;
            }
            catalog.Entries.AddRange(byId.Values);
            return catalog;
        }
    }

    /// <summary>
    /// Downloads and parses plugin sources. http(s) and file:// are supported, the body
    /// size is bounded, and every failure is reported per source instead of aborting the
    /// whole refresh.
    /// </summary>
    public static class PluginSourceClient {
        /// <summary>An index is a small JSON document; anything bigger is a mistake.</summary>
        public const int MaxIndexBytes = 8 * 1024 * 1024;

        static readonly HttpClient client = CreateClient();

        static HttpClient CreateClient() {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("Accept", "application/json");
            http.DefaultRequestHeaders.Add("User-Agent", "OpenUtau");
            return http;
        }

        public static async Task<PluginSourceIndex> FetchAsync(
            PluginSourceConfig source, CancellationToken cancellationToken = default) {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var json = await ReadIndexAsync(source.url, cancellationToken).ConfigureAwait(false);
            return PluginSourceParser.Parse(json, source.url);
        }

        public static async Task<string> ReadIndexAsync(string url, CancellationToken cancellationToken = default) {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) {
                throw new ArgumentException($"Not an absolute URL: {url}");
            }
            if (uri.IsFile) {
                var path = uri.LocalPath;
                var info = new FileInfo(path);
                if (!info.Exists) throw new FileNotFoundException("Plugin source not found", path);
                if (info.Length > MaxIndexBytes) throw new InvalidDataException($"Plugin source is too large: {url}");
                return await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            }
            if (uri.Scheme is not ("http" or "https")) {
                throw new ArgumentException($"Unsupported scheme: {uri.Scheme}");
            }

            using var response = await client
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length > MaxIndexBytes) throw new InvalidDataException($"Plugin source is too large: {url}");
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0) {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxIndexBytes) {
                    throw new InvalidDataException($"Plugin source is too large: {url}");
                }
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }
}

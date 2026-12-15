using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace OpenUtau.Core {
    /// <summary>
    /// External plugin sources are third party JSON documents, so the parser has to be
    /// forgiving about the shapes people publish (official registry layout, bare array,
    /// hand written single package) while still refusing anything that could install
    /// outside the dependency folder. These tests pin that contract down.
    /// </summary>
    public class PluginSourceTest {
        const string SourceUrl = "https://example.com/plugins/index.json";

        static string Package(string id, string version, string mirror = "files/p.oudep") =>
            $$"""
            {
              "id": "{{id}}",
              "names": { "en": "{{id}}" },
              "developers": ["tester"],
              "versions": [
                { "version": "{{version}}", "mirrors": [ { "url": "{{mirror}}", "hash": "sha256:00" } ] }
              ]
            }
            """;

        [Fact]
        public void OfficialLayoutIsAcceptedAsAnExternalSource() {
            var index = PluginSourceParser.Parse($$"""{ "items": [ {{Package("a", "1.0")}} ] }""", SourceUrl);

            Assert.Single(index.Packages);
            Assert.Equal("a", index.Packages[0].id);
            Assert.Equal("https://example.com/plugins/files/p.oudep",
                index.Packages[0].versions[0].mirrors[0].url);
        }

        [Fact]
        public void BareArrayAndSoftwaresKeyAreAccepted() {
            var bare = PluginSourceParser.Parse($$"""[ {{Package("a", "1.0")}} ]""", SourceUrl);
            var softwares = PluginSourceParser.Parse($$"""{ "softwares": [ {{Package("a", "1.0")}} ] }""", SourceUrl);
            var packages = PluginSourceParser.Parse($$"""{ "packages": [ {{Package("a", "1.0")}} ] }""", SourceUrl);

            Assert.Single(bare.Packages);
            Assert.Single(softwares.Packages);
            Assert.Single(packages.Packages);
        }

        [Fact]
        public void SchemaAndNameAreRead() {
            var index = PluginSourceParser.Parse(
                $$"""{ "schema": "openutau-source/v1", "name": "My plugins", "items": [ {{Package("a", "1.0")}} ] }""",
                SourceUrl);

            Assert.Equal(PluginSourceParser.SchemaV1, index.Schema);
            Assert.Equal("My plugins", index.DisplayName);
            Assert.Equal("My plugins", index.Name);
        }

        [Fact]
        public void SourceWithoutNameFallsBackToHost() {
            var index = PluginSourceParser.Parse($$"""{ "items": [ {{Package("a", "1.0")}} ] }""", SourceUrl);

            Assert.Equal("example.com", index.DisplayName);
        }

        [Fact]
        public void SinglePackageDocumentIsAccepted() {
            // One file per plugin is the easiest thing to publish on a static host.
            var index = PluginSourceParser.Parse($$"""{{Package("a", "1.0")}}""", SourceUrl);

            Assert.Single(index.Packages);
            Assert.Equal("a", index.Packages[0].id);
        }

        [Fact]
        public void SingleUrlVersionBecomesOneMirror() {
            // Hand written indexes should not have to know about the mirrors array.
            var index = PluginSourceParser.Parse("""
                { "id": "a", "versions": [ { "version": "1.0", "url": "a-1.0.oudep", "hash": "sha256:ab" } ] }
                """, SourceUrl);

            var mirrors = index.Packages[0].versions[0].mirrors;
            Assert.Single(mirrors);
            Assert.Equal("https://example.com/plugins/a-1.0.oudep", mirrors[0].url);
            Assert.Equal("sha256:ab", mirrors[0].hash);
        }

        [Fact]
        public void UntaggedPackagesAreTakenAsPlugins() {
            // An external source that never heard of tags is taken at face value.
            var index = PluginSourceParser.Parse("""
                { "items": [ { "id": "a", "versions": [ { "version": "1.0", "url": "a.oudep" } ] } ] }
                """, SourceUrl);

            Assert.Single(index.Packages);
            Assert.Empty(index.Packages[0].tags);
        }

        [Fact]
        public void TaggedPackagesMustLookLikePlugins() {
            var index = PluginSourceParser.Parse("""
                {
                  "items": [
                    { "id": "plugin", "tags": ["oudep"], "versions": [ { "version": "1.0", "url": "a.oudep" } ] },
                    { "id": "voicebank", "tags": ["voicebank"], "versions": [ { "version": "1.0", "url": "b.zip" } ] }
                  ]
                }
                """, SourceUrl);

            Assert.Single(index.Packages);
            Assert.Equal("plugin", index.Packages[0].id);
        }

        [Fact]
        public void PackagesThatWouldEscapeTheDependencyFolderAreDropped() {
            var index = PluginSourceParser.Parse("""
                {
                  "items": [
                    { "id": "../evil", "versions": [ { "version": "1.0", "url": "a.oudep" } ] },
                    { "id": "ok", "versions": [ { "version": "1.0", "url": "b.oudep" } ] }
                  ]
                }
                """, SourceUrl);

            Assert.Single(index.Packages);
            Assert.Equal("ok", index.Packages[0].id);
        }

        [Fact]
        public void PackagesWithoutAnyDownloadableVersionAreDropped() {
            var index = PluginSourceParser.Parse("""
                { "items": [ { "id": "a", "versions": [ { "version": "1.0", "mirrors": [ { "url": "ftp://x/a.oudep" } ] } ] } ] }
                """, SourceUrl);

            // Nothing could ever be downloaded, so the package must not be offered at all.
            Assert.Empty(index.Packages);
        }

        [Fact]
        public void RelativeMirrorsResolveAgainstAFileIndex() {
            // A source can just be a folder on disk, which is what a developer testing
            // their index will use.
            var dir = Path.Combine(Path.GetTempPath(), "ou-source-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                var url = new Uri(Path.Combine(dir, "index.json")).AbsoluteUri;
                var index = PluginSourceParser.Parse($$"""{ "items": [ {{Package("a", "1.0", "a.oudep")}} ] }""", url);

                Assert.Equal(new Uri(Path.Combine(dir, "a.oudep")).AbsoluteUri,
                    index.Packages[0].versions[0].mirrors[0].url);
            } finally {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void InvalidJsonIsRejected() {
            Assert.Throws<InvalidDataException>(() => PluginSourceParser.Parse("{ not json", SourceUrl));
        }

        [Fact]
        public void DocumentWithoutAnyPackageListIsRejected() {
            Assert.Throws<InvalidDataException>(() => PluginSourceParser.Parse("""{ "name": "empty" }""", SourceUrl));
        }

        [Fact]
        public void SamePackageFromTwoSourcesKeepsTheHighestVersion() {
            var official = PluginSourceParser.Parse("""
                { "items": [
                    { "id": "a", "versions": [ { "version": "1.0", "url": "a-1.0.oudep" } ] },
                    { "id": "b", "versions": [ { "version": "2.0", "url": "b-2.0.oudep" } ] }
                ] }
                """, PluginSourceUrls.Official);
            var external = PluginSourceParser.Parse("""
                { "items": [
                    { "id": "a", "versions": [ { "version": "1.2", "url": "a-1.2.oudep" } ] },
                    { "id": "c", "versions": [ { "version": "0.1", "url": "c-0.1.oudep" } ] }
                ] }
                """, SourceUrl);

            var catalog = PluginCatalog.Merge(new[] { official, external });

            Assert.Equal(3, catalog.Entries.Count);
            var a = catalog.Entries.Single(e => e.Software.id == "a");
            Assert.Equal("1.2", a.LatestVersion);
            Assert.Equal(SourceUrl, a.SourceUrl);
            Assert.False(a.FromOfficialSource);
            // Untouched official packages keep their own source, not the winner's.
            Assert.Equal(PluginSourceUrls.Official, catalog.Entries.Single(e => e.Software.id == "b").SourceUrl);
        }

        [Fact]
        public void VersionTieKeepsTheEarlierSource() {
            var official = PluginSourceParser.Parse("""
                { "items": [ { "id": "a", "versions": [ { "version": "1.0", "url": "a.oudep" } ] } ] }
                """, PluginSourceUrls.Official);
            var external = PluginSourceParser.Parse("""
                { "items": [ { "id": "a", "versions": [ { "version": "1.0", "url": "a.oudep" } ] } ] }
                """, SourceUrl);

            var catalog = PluginCatalog.Merge(new[] { official, external });

            var a = Assert.Single(catalog.Entries);
            Assert.True(a.FromOfficialSource);
            Assert.Equal(PluginSourceUrls.Official, a.SourceUrl);
        }

        [Theory]
        [InlineData("https://example.com/plugins/index.json", "https://example.com/plugins/index.json")]
        [InlineData("http://example.com/plugins/index.json/", "http://example.com/plugins/index.json")]
        [InlineData("  example.com/plugins/index.json  ", "https://example.com/plugins/index.json")]
        [InlineData("example.com", "https://example.com/")]
        public void UserInputIsNormalizedToAnAbsoluteUrl(string input, string expected) {
            Assert.True(PluginSourceUrls.TryNormalizeUserInput(input, out var url, out _));
            Assert.Equal(expected, url);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("ftp://example.com/index.json")]
        [InlineData("javascript:alert(1)")]
        [InlineData("not a url")]
        public void UnsupportedInputIsRejected(string input) {
            Assert.False(PluginSourceUrls.TryNormalizeUserInput(input, out var url, out var error));
            Assert.Empty(url);
            Assert.NotEmpty(error);
        }

        [Fact]
        public void LocalPathsAreAcceptedAsSources() {
            var path = Path.Combine(Path.GetTempPath(), "ou-index.json");
            Assert.True(PluginSourceUrls.TryNormalizeUserInput(path, out var url, out _));
            Assert.StartsWith("file://", url);
        }

        [Fact]
        public void OfficialSourceIsRecognizedHoweverItIsTyped() {
            Assert.True(PluginSourceUrls.IsOfficial(PluginSourceUrls.Official));
            Assert.True(PluginSourceUrls.IsOfficial("  " + PluginSourceUrls.Official + "/ "));
            Assert.False(PluginSourceUrls.IsOfficial(SourceUrl));
        }

        [Fact]
        public async Task FileSourceIsReadThroughTheClient() {
            var dir = Path.Combine(Path.GetTempPath(), "ou-source-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                var file = Path.Combine(dir, "index.json");
                await File.WriteAllTextAsync(file, $$"""{ "name": "Local", "items": [ {{Package("a", "1.0")}} ] }""");
                var source = new PluginSourceConfig { url = new Uri(file).AbsoluteUri };

                var index = await PluginSourceClient.FetchAsync(source);

                Assert.Equal("Local", index.DisplayName);
                Assert.Single(index.Packages);
            } finally {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public async Task MissingFileSourceFailsWithoutThrowingOutsideTheTask() {
            var source = new PluginSourceConfig {
                url = new Uri(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")).AbsoluteUri,
            };

            await Assert.ThrowsAsync<FileNotFoundException>(() => PluginSourceClient.FetchAsync(source));
        }
    }
}

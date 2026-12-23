using System;
using System.Collections.Immutable;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using Xunit;

namespace OpenUtau.Test.Core.USTx {
    public class UstxVersionTest {
        static ProjectDoc ProjectWithRenderer(string? renderer) {
            var track = new TrackDoc(
                Id: Guid.NewGuid(),
                TrackNo: 0,
                TrackName: "Track 1",
                TrackColor: "Blue",
                SingerId: null,
                PhonemizerName: null,
                RendererSettings: new RenderSettingsDoc(renderer, null, null),
                Mute: false,
                Solo: false,
                Muted: false,
                Volume: 0,
                Pan: 0,
                MixFx: null,
                TrackExpressions: ImmutableArray<ExpressionDescriptorDoc>.Empty,
                ExpressionGraph: null,
                VoiceColorNames: ImmutableArray<string>.Empty);
            return ProjectDoc.Empty with { Tracks = ImmutableArray.Create(track) };
        }

        [Fact]
        public void BuiltInRendererKeepsCurrentVersion() {
            var yaml = Ustx.Serialize(ProjectWithRenderer(Renderers.WORLDLINE_R), "test.ustx");
            Assert.Contains($"ustx_version: \"{Ustx.kUstxVersion}\"", yaml);
            // No new keys: the file looks exactly like it did before the renderer API.
            Assert.DoesNotContain("renderer_settings: {}", yaml);
        }

        [Fact]
        public void NoRendererKeepsCurrentVersion() {
            var yaml = Ustx.Serialize(ProjectWithRenderer(null), "test.ustx");
            Assert.Contains($"ustx_version: \"{Ustx.kUstxVersion}\"", yaml);
        }

        [Fact]
        public void ExternalRendererBumpsVersion() {
            var yaml = Ustx.Serialize(ProjectWithRenderer("org.example.external"), "test.ustx");
            Assert.Contains($"ustx_version: \"{Ustx.kUstxVersionExternalRenderer}\"", yaml);
        }

        [Fact]
        public void UninstalledExternalRendererAlsoBumpsVersion() {
            // Detection is by renderer id, not by what is installed locally, so a
            // distributed project referencing a renderer the opener lacks is still
            // marked with the newer version.
            var yaml = Ustx.Serialize(ProjectWithRenderer("org.example.not-installed"), "test.ustx");
            Assert.Contains($"ustx_version: \"{Ustx.kUstxVersionExternalRenderer}\"", yaml);
        }

        [Fact]
        public void ExternalVersionFileLoadsButNewerRefuses() {
            var yaml = Ustx.Serialize(ProjectWithRenderer("org.example.external"), "test.ustx");
            // Our version understands the external renderer version.
            var project = Ustx.Deserialize(yaml, "test.ustx");
            Assert.NotNull(project);

            var tooNew = yaml.Replace(
                $"ustx_version: \"{Ustx.kUstxVersionExternalRenderer}\"",
                "ustx_version: \"99.0\"");
            Assert.Throws<OpenUtau.Core.MessageCustomizableException>(() => Ustx.Deserialize(tooNew, "test.ustx"));
        }
    }
}

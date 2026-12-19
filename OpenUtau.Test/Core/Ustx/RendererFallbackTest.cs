using System;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    [Collection(RenderSingletonCollection.Name)]
    public class RendererFallbackTest {
        class MockLoadedSinger : USinger {
            public MockLoadedSinger() {
                found = true;
                loaded = true;
            }
            public override string Id => "mock";
            public override string Name => "mock";
            public override USingerType SingerType => USingerType.Classic;
            public override System.Collections.Generic.IList<USubbank> Subbanks => new USubbank[0];
        }

        static UTrack CreateTrack(UProject project) {
            var track = new UTrack(project);
            project.tracks.Add(track);
            track.Singer = new MockLoadedSinger();
            return track;
        }

        [Fact]
        public void FallsBackAndReportsWhenRendererIsMissing() {
            var project = new UProject();
            var track = CreateTrack(project);
            track.RendererSettings.renderer = "org.example.missing-renderer";

            track.RendererSettings.Validate(track);

            // The track renders with a fallback renderer and reports why.
            Assert.NotEqual("org.example.missing-renderer", Renderers.GetRendererId(track.RendererSettings.Renderer));
            Assert.False(string.IsNullOrEmpty(track.RendererSettings.RendererLoadError));
            // The saved id is kept so the project self-heals once the renderer is installed.
            Assert.Equal("org.example.missing-renderer", track.RendererSettings.renderer);
        }

        [Fact]
        public void RecoversWhenRendererIsAvailable() {
            var project = new UProject();
            var track = CreateTrack(project);
            track.RendererSettings.renderer = Renderers.WORLDLINE_R;

            track.RendererSettings.Validate(track);

            Assert.True(string.IsNullOrEmpty(track.RendererSettings.RendererLoadError));
            Assert.Equal(Renderers.WORLDLINE_R, Renderers.GetRendererId(track.RendererSettings.Renderer));
        }

        [Fact]
        public void MissingDefaultRendererPreferenceFallsBackToFirstBuiltIn() {
            var previous = Preferences.Default.DefaultRenderer;
            try {
                Preferences.Default.DefaultRenderer = "org.example.missing-renderer";
                Assert.Equal(Renderers.WORLDLINE_R, Renderers.GetDefaultRenderer(USingerType.Classic));
            } finally {
                Preferences.Default.DefaultRenderer = previous;
            }
        }
    }
}

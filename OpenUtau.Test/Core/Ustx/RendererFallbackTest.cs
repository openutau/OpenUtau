using System;
using System.Collections.Immutable;
using OpenUtau.Core.Doc;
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

        static TrackDoc CreateTrackDoc(string renderer) {
            SingerManager.Inst.Singers["mock"] = new MockLoadedSinger();
            return new TrackDoc(
                Id: Guid.NewGuid(),
                TrackNo: 0,
                TrackName: "Track 1",
                TrackColor: "Blue",
                SingerId: "mock",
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
        }

        [Fact]
        public void FallsBackWhenRendererIsMissing() {
            var track = CreateTrackDoc("org.example.missing-renderer");

            var renderer = Renderers.ResolveRenderer(track);

            // The track renders with a fallback renderer instead of failing.
            Assert.NotNull(renderer);
            Assert.NotEqual("org.example.missing-renderer", Renderers.GetRendererId(renderer));
            // The saved id is kept so the project self-heals once the renderer is installed.
            Assert.Equal("org.example.missing-renderer", track.RendererSettings.Renderer);
        }

        [Fact]
        public void RecoversWhenRendererIsAvailable() {
            var track = CreateTrackDoc(Renderers.WORLDLINE_R);

            var renderer = Renderers.ResolveRenderer(track);

            Assert.Equal(Renderers.WORLDLINE_R, Renderers.GetRendererId(renderer));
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

using System;
using System.Linq;


using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    [Collection(RenderSingletonCollection.Name)]
    public class SineFallbackTest {
        static UProject CreateProject(out UTrack track, out UVoicePart part) {
            var project = new UProject();
            project.RegisterExpression(new UExpressionDescriptor("pitch deviation", Format.Ustx.PITD, -1200, 1200, 0) {
                type = UExpressionType.Curve,
            });
            foreach (var abbr in new[] { Format.Ustx.VEL, Format.Ustx.VOL, Format.Ustx.MOD, Format.Ustx.DIR, Format.Ustx.SHFT, Format.Ustx.CLR, Format.Ustx.CLRY }) {
                project.RegisterExpression(new UExpressionDescriptor(abbr, abbr, 0, 100, 0));
            }
            project.RegisterExpression(new UExpressionDescriptor("resampler", Format.Ustx.ENG, 0, 0, 0) {
                type = UExpressionType.Options,
                options = new string[] { "default" },
            });
            track = new UTrack(project);
            project.tracks.Add(track);
            part = new UVoicePart { trackNo = 0 };
            project.parts.Add(part);
            return project;
        }

        static UNote MakeNote(int position, int duration, int tone) {
            var note = UNote.Create();
            note.position = position;
            note.duration = duration;
            note.tone = tone;
            return note;
        }

        [Fact]
        public void BuildsOnePhrasePerNote() {
            var project = CreateProject(out var track, out var part);
            var first = MakeNote(0, 480, 60);
            var second = MakeNote(480, 240, 64);
            part.notes.Add(first);
            part.notes.Add(second);

            var phrases = TestPhrases.Build(project, track, part);

            Assert.Equal(2, phrases.Count);
            Assert.All(phrases, phrase => Assert.Same(SineRenderer.Instance, phrase.renderer));
            Assert.Equal(480, phrases[0].duration);
            Assert.Equal(240, phrases[1].duration);
            Assert.Equal(60 * 100, phrases[0].pitches[0], 0);
            Assert.Equal(64 * 100, phrases[1].pitches[0], 0);
        }

        [Fact]
        public void SplitsPhrasesAtGaps() {
            var project = CreateProject(out var track, out var part);
            var first = MakeNote(0, 480, 60);
            var second = MakeNote(960, 240, 64);
            part.notes.Add(first);
            part.notes.Add(second);

            var phrases = TestPhrases.Build(project, track, part);

            Assert.Equal(2, phrases.Count);
            Assert.Equal(60 * 100, phrases[0].pitches[0], 0);
            Assert.Equal(64 * 100, phrases[1].pitches[0], 0);
        }

        [Fact]
        public void SinePhraseCoversExtendedNoteChain() {
            var project = CreateProject(out var track, out var part);
            var note1 = MakeNote(0, 480, 60);
            var note2 = MakeNote(480, 240, 60);
            note2.lyric = "+~";
            part.notes.Add(note1);
            part.notes.Add(note2);

            var phrases = TestPhrases.Build(project, track, part);

            var phrase = Assert.Single(phrases);
            Assert.Equal(720, phrase.duration);
        }

        [Fact]
        public void PlusStartsNewPhraseAndSlurStaysInIt() {
            var project = CreateProject(out var track, out var part);
            var head = MakeNote(0, 480, 60);
            var plus = MakeNote(480, 480, 64);
            plus.lyric = "+";
            var slur = MakeNote(960, 480, 67);
            slur.lyric = "+*";
            part.notes.Add(head);
            part.notes.Add(plus);
            part.notes.Add(slur);

            var phrases = TestPhrases.Build(project, track, part);

            Assert.Equal(2, phrases.Count);
            Assert.Equal(480, phrases[0].duration);
            Assert.Equal(960, phrases[1].duration);
            Assert.Equal(60 * 100, phrases[0].pitches[0], 0);
            Assert.Equal(60 * 100, phrases[0].pitches[phrases[0].pitches.Length - 2], 0);
            Assert.Equal(64 * 100, phrases[1].pitches[0], 0);
            Assert.Equal(67 * 100, phrases[1].pitches.Last(), 0);
        }

        [Fact]
        public void SlurWithoutTouchingNoteGetsItsOwnPhrase() {
            var project = CreateProject(out var track, out var part);
            var first = MakeNote(0, 480, 60);
            var slur = MakeNote(960, 480, 64);
            slur.lyric = "+~";
            part.notes.Add(first);
            part.notes.Add(slur);

            var phrases = TestPhrases.Build(project, track, part);

            Assert.Equal(2, phrases.Count);
        }

        [Fact]
        public void SinePhrasePitchesApplyPitdCurve() {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 240, 60));
            var pitd = new UCurve(project.expressions[Format.Ustx.PITD]);
            pitd.xs.AddRange(new[] { 0, 240 });
            pitd.ys.AddRange(new[] { 100, 200 });
            part.curves.Add(pitd);

            var phrases = TestPhrases.Build(project, track, part);

            var phrase = Assert.Single(phrases);
            Assert.Equal(60 * 100 + 100, phrase.pitches[0], 0);
            Assert.True(Math.Abs(phrase.pitches.Last() - (60 * 100 + 200)) < 1);
        }

        static float Peak(float[] samples, int from, int to) {
            float peak = 0;
            for (int i = from; i < to; i++) {
                peak = Math.Max(peak, Math.Abs(samples[i]));
            }
            return peak;
        }

        [Fact]
        public void ToneFadesOutGraduallyAtTheTail() {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 960, 60));
            var phrase = TestPhrases.Build(project, track, part).Single();
            var layout = SineRenderer.Instance.Layout(phrase);
            int total = (int)Math.Ceiling(layout.estimatedLengthMs / 1000.0 * 44100);

            var samples = SineRenderer.Instance.Synthesize(phrase, layout, total);

            int ms = 44100 / 1000;
            float middle = Peak(samples, total / 2, total / 2 + 20 * ms);
            float early = Peak(samples, total - 80 * ms, total - 60 * ms);
            float late = Peak(samples, total - 20 * ms, total);
            Assert.True(middle > 0.2f);
            Assert.True(early < middle);
            Assert.True(late < early);
            Assert.True(late < 0.1f);
        }

        [Fact]
        public void ShortToneStillReachesFullAmplitudeBeforeReleasing() {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 60, 60));
            var phrase = TestPhrases.Build(project, track, part).Single();
            var layout = SineRenderer.Instance.Layout(phrase);
            int total = (int)Math.Ceiling(layout.estimatedLengthMs / 1000.0 * 44100);

            var samples = SineRenderer.Instance.Synthesize(phrase, layout, total);

            Assert.True(Peak(samples, 0, total) > 0.1f);
        }

        [Fact]
        public void UsesPhonemesWhenSingerLoaded() {
            var project = CreateProject(out var track, out var part);
            track.Singer = new MockLoadedSinger();
            track.RendererSettings.Renderer = Renderers.GetOrCreate(Renderers.WORLDLINE_R);
            part.notes.Add(MakeNote(0, 480, 60));

            var phrases = TestPhrases.Build(project, track, part);
            Assert.NotEmpty(phrases);
            Assert.All(phrases, phrase => Assert.NotSame(SineRenderer.Instance, phrase.renderer));
        }

        [Fact]
        public void PreferenceOffRemovesSineRenderer() {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 480, 60));

            var original = Preferences.Default.PlaySineWhenNoSinger;
            try {
                Preferences.Default.PlaySineWhenNoSinger = false;
                Assert.Null(TestPhrases.Source(project, track, part));

                Preferences.Default.PlaySineWhenNoSinger = true;
                Assert.Same(SineRenderer.Instance, TestPhrases.Source(project, track, part)!.Renderer);
            } finally {
                Preferences.Default.PlaySineWhenNoSinger = original;
            }
        }

        [Fact]
        public void AssigningSingerReplacesSineRenderer() {
            var singer = new MockLoadedSinger();
            SingerManager.Inst.Singers[singer.Id] = singer;
            try {
                var project = CreateProject(out var track, out _);
                Assert.Same(SineRenderer.Instance, Renderers.ResolveRenderer(Doc.MutableProjectBridge.FromMutable(track, 0)));

                track.Singer = singer;
                var renderer = Renderers.ResolveRenderer(Doc.MutableProjectBridge.FromMutable(track, 0));
                Assert.NotNull(renderer);
                Assert.NotSame(SineRenderer.Instance, renderer);
            } finally {
                SingerManager.Inst.Singers.Remove(singer.Id);
            }
        }

        class MockLoadedSinger : USinger {
            public MockLoadedSinger() {
                found = true;
                loaded = true;
            }
            public override string Id => "mock";
            public override string Name => "mock";
            public override USingerType SingerType => USingerType.Classic;
            public override System.Collections.Generic.IList<USubbank> Subbanks => new USubbank[0];
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = UOto.OfDummy(phoneme);
                return true;
            }
        }
    }
}

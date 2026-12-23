using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.Api {
    public class PrePhonemizerChainTest {
        /// <summary>
        /// First stage: ignores the notes and reports the syllables of a word at fixed offsets, the
        /// way a dictionary lookup behaves. Records the notes it was given.
        /// </summary>
        class SplitPhonemizer : Phonemizer {
            public Phonemizer.Note[]? Seen = null;
            public int Calls = 0;
            public Exception? ForcedError = null;
            readonly (string phoneme, int position)[] syllables;

            public SplitPhonemizer(params (string, int)[] syllables) {
                this.syllables = syllables;
            }

            public override void SetSinger(USinger singer) { }

            public override Result Process(Note[] notes, Note? prev, Note? next, Note? prevNeighbour, Note? nextNeighbour, Note[] prevs) {
                Calls++;
                Seen = notes;
                var phonemes = syllables
                    .Select(s => new Phoneme { phoneme = s.phoneme, position = s.position })
                    .ToArray();
                if (ForcedError != null) {
                    phonemes[0].error = ForcedError;
                }
                return new Result { phonemes = phonemes };
            }
        }

        /// <summary>
        /// Second stage: one phoneme per note, named after the lyric it was handed, at the note start.
        /// Keeps the notes so the lyrics the chain composed can be checked.
        /// </summary>
        class EchoPhonemizer : Phonemizer {
            public readonly List<Phonemizer.Note> Lyrics = new List<Phonemizer.Note>();

            public override void SetSinger(USinger singer) { }

            public override Result Process(Note[] notes, Note? prev, Note? next, Note? prevNeighbour, Note? nextNeighbour, Note[] prevs) {
                Lyrics.AddRange(notes);
                return new Result {
                    phonemes = notes
                        .Select(note => new Phoneme { phoneme = $"m({note.lyric})", position = 0 })
                        .ToArray(),
                };
            }
        }

        static Phonemizer.Note[] Group() => new[] {
            new Phonemizer.Note { lyric = "read", tone = 60, position = 480, duration = 480 },
        };

        [Fact]
        public void SecondStageReadsTheSyllablesOfTheFirst() {
            var pre = new SplitPhonemizer(("r", 0), ("iy", 120), ("d", 300));
            var main = new EchoPhonemizer();

            var result = PrePhonemizerChain.Process(pre, main, Group(), null, null, null, null, Array.Empty<Phonemizer.Note>());

            Assert.Equal(new[] { "m(r)", "m(iy)", "m(d)" }, result.phonemes.Select(p => p.phoneme).ToArray());
            // Positions come back relative to the first note, the caller adds the note position.
            Assert.Equal(new[] { 0, 120, 300 }, result.phonemes.Select(p => p.position).ToArray());
            Assert.Equal(new[] { "r", "iy", "d" }, main.Lyrics.Select(n => n.lyric).ToArray());
        }

        [Fact]
        public void EachSyllableGetsTheRoomUntilTheNextOne() {
            var pre = new SplitPhonemizer(("a", 0), ("b", 200));
            var main = new EchoPhonemizer();

            PrePhonemizerChain.Process(pre, main, Group(), null, null, null, null, Array.Empty<Phonemizer.Note>());

            // The group starts at 480, so "a" runs to 680 and "b" to the end of the note at 960.
            Assert.Equal(new[] { 480, 680 }, main.Lyrics.Select(n => n.position).ToArray());
            Assert.Equal(new[] { 200, 280 }, main.Lyrics.Select(n => n.duration).ToArray());
            // The pitch is the note's, unchanged: a chain does not split a note into pitches.
            Assert.All(main.Lyrics, note => Assert.Equal(60, note.tone));
        }

        [Fact]
        public void ErrorOfTheFirstStageIsReportedAsItIs() {
            var pre = new SplitPhonemizer(("a", 0));
            pre.ForcedError = new InvalidOperationException("bad dictionary");
            var main = new EchoPhonemizer();

            var result = PrePhonemizerChain.Process(pre, main, Group(), null, null, null, null, Array.Empty<Phonemizer.Note>());

            // The second stage would only overwrite the message with a lookup failure of its own.
            Assert.Single(result.phonemes);
            Assert.Same(pre.ForcedError, result.phonemes[0].error);
            Assert.Empty(main.Lyrics);
        }

        [Fact]
        public void EmptyFirstStageFallsBackToTheTrackPhonemizer() {
            var pre = new SplitPhonemizer();
            var main = new EchoPhonemizer();

            var result = PrePhonemizerChain.Process(pre, main, Group(), null, null, null, null, Array.Empty<Phonemizer.Note>());

            Assert.Single(result.phonemes);
            Assert.Equal("m(read)", result.phonemes[0].phoneme);
            // The original lyric, not a syllable of the empty first stage.
            Assert.Equal("read", main.Lyrics[0].lyric);
        }

        [Fact]
        public void FirstStageSeesTheWholeGroup() {
            var pre = new SplitPhonemizer(("a", 0));
            var main = new EchoPhonemizer();
            var group = new[] {
                new Phonemizer.Note { lyric = "ka", tone = 60, position = 480, duration = 240 },
                new Phonemizer.Note { lyric = "ra", tone = 62, position = 720, duration = 240 },
            };

            PrePhonemizerChain.Process(pre, main, group, null, null, null, null, Array.Empty<Phonemizer.Note>());

            // One call, both notes: the first stage decides the syllables of the phrase, not one note.
            Assert.Equal(1, pre.Calls);
            Assert.Equal(2, pre.Seen!.Length);
        }

        [Fact]
        public void APrePhonemizerIsSavedAndNormalizedOnLoad() {
            // ustx keeps the id on the track, and reads it back as it was written.
            var track = new UTrack { TrackName = "Track1", prePhonemizer = typeof(SplitPhonemizer).FullName };
            var yaml = Yaml.DefaultSerializer.Serialize(track);
            // Fields are written with the underscored naming convention of ustx.
            Assert.Contains("pre_phonemizer:", yaml);
            var loaded = Yaml.DefaultSerializer.Deserialize<UTrack>(yaml);
            Assert.Equal(track.prePhonemizer, loaded.prePhonemizer);

            // The bridge carries it into the document, which is what the work graph reads.
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tracks[0] = loaded;
            var doc = MutableProjectBridge.FromMutable(project);
            Assert.Equal(loaded.prePhonemizer, doc.Tracks[0].PrePhonemizerName);

            // An id that is no longer installed drops the stage instead of failing the load.
            var normalized = ProjectDocReducers.NormalizeLoaded(doc with {
                Tracks = doc.Tracks.SetItem(0, doc.Tracks[0] with { PrePhonemizerName = "Some.Unknown.Phonemizer" }),
            });
            Assert.Null(normalized.Tracks[0].PrePhonemizerName);

            // An installed one is kept as it is.
            var kept = ProjectDocReducers.NormalizeLoaded(doc with {
                Tracks = doc.Tracks.SetItem(0, doc.Tracks[0] with { PrePhonemizerName = typeof(DefaultPhonemizer).FullName }),
            });
            Assert.Equal(typeof(DefaultPhonemizer).FullName, kept.Tracks[0].PrePhonemizerName);
        }
    }
}

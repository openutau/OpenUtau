using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace OpenUtau.Core.Voicevox {
    public class VoicevoxSeedTest {
        static List<Phonemes> Phones(params string[] names) =>
            names.Select(n => new Phonemes { phoneme = n, frame_length = 2 }).ToList();

        static int[] Seeds(params (int, int)?[] keys) {
            var phonemes = Phones(keys.Select(_ => "a").ToArray());
            VoicevoxUtils.AssignSeeds(phonemes, keys);
            return phonemes.Select(p => p.seeding!.seed).ToArray();
        }

        [Fact]
        public void MapPhonemesToNotes_GroupsConsonantWithItsVowel() {
            var query = new VoicevoxQueryMain();
            foreach (int index in new[] { -1, 0, 2, 3, -1 }) {
                query.notes.Add(new VoicevoxQueryNotes { vqnindex = index });
            }

            var map = VoicevoxUtils.MapPhonemesToNotes(query, Phones("pau", "k", "a", "a", "cl", "pau"));

            Assert.Equal(new[] { -1, 0, 0, 2, 3, -1 }, map);
        }

        [Fact]
        public void AssignSeeds_IsRepeatableAndDistinctPerPhoneme() {
            var seeds = Seeds(null, (0, 0), (0, 0), (0, 480), null);

            Assert.Equal(seeds, Seeds(null, (0, 0), (0, 0), (0, 480), null));
            Assert.Equal(seeds.Length, seeds.Distinct().Count());
        }

        [Fact]
        public void AssignSeeds_ChangingOneNoteKeepsTheOthers() {
            var before = Seeds(null, (0, 0), (0, 0), (0, 480), null);
            var after = Seeds(null, (1, 0), (1, 0), (0, 480), null);
            // A note inserted between the two.
            var inserted = Seeds(null, (0, 0), (0, 0), (0, 240), (0, 480), null);

            Assert.NotEqual(before[1], after[1]);
            Assert.NotEqual(before[2], after[2]);
            Assert.Equal(before[3], after[3]);
            Assert.Equal(before[3], inserted[4]);
        }
    }
}

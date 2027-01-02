using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Api {
    /// <summary>
    /// Runs one phonemizer over the output of another, for tracks that need two stages: a first one
    /// that turns the lyric into the syllables the voicebank sings, and the track's own one that maps
    /// those syllables onto the voicebank.
    ///
    /// The intermediate step is the only thing the two can agree on: the first phonemizer's phonemes
    /// become the lyrics of a second pass, one note per syllable, spread over the duration the first
    /// pass gave them. Pitches are not split — every syllable of a note keeps that note's tone — so a
    /// chain cannot move a syllable to another pitch, it only re-reads what the first stage produced.
    /// </summary>
    public static class PrePhonemizerChain {
        /// <summary>
        /// Phonemizes one note group through <paramref name="pre"/> and then <paramref name="main"/>.
        /// Positions in the result are relative to the first note, exactly as
        /// <see cref="Phonemizer.Process"/> returns them.
        /// </summary>
        public static Phonemizer.Result Process(
            Phonemizer pre,
            Phonemizer main,
            Phonemizer.Note[] notes,
            Phonemizer.Note? prev,
            Phonemizer.Note? next,
            Phonemizer.Note? prevNeighbour,
            Phonemizer.Note? nextNeighbour,
            Phonemizer.Note[] prevs) {
            ArgumentNullException.ThrowIfNull(pre);
            ArgumentNullException.ThrowIfNull(main);
            ArgumentNullException.ThrowIfNull(notes);
            if (notes.Length == 0) {
                return new Phonemizer.Result { phonemes = Array.Empty<Phonemizer.Phoneme>() };
            }

            var first = notes[0];
            int groupStart = first.position;
            int groupEnd = notes[notes.Length - 1].position + notes[notes.Length - 1].duration;

            var preResult = pre.Process(notes, prev, next, prevNeighbour, nextNeighbour, prevs);
            // A failure of the first stage is what the user needs to see; the second stage cannot
            // repair it, and running it anyway would replace the message with a meaningless one.
            if (preResult.phonemes == null || preResult.phonemes.Any(phoneme => phoneme.error != null)) {
                return preResult;
            }
            var syllables = BuildSyllables(preResult.phonemes, groupStart, groupEnd, first.tone);
            if (syllables.Count == 0) {
                return main.Process(notes, prev, next, prevNeighbour, nextNeighbour, prevs);
            }

            var phonemes = new List<Phonemizer.Phoneme>();
            for (int i = 0; i < syllables.Count; i++) {
                var note = syllables[i];
                Phonemizer.Note? previous = i > 0 ? syllables[i - 1] : null;
                Phonemizer.Note? following = i < syllables.Count - 1 ? syllables[i + 1] : null;
                var single = new[] { note };
                var result = main.Process(
                    single,
                    previous,
                    following,
                    previous,
                    following,
                    previous.HasValue ? new[] { previous.Value } : Array.Empty<Phonemizer.Note>());
                if (result.phonemes == null) {
                    continue;
                }
                for (int j = 0; j < result.phonemes.Length; j++) {
                    // Back to the origin of the group, which is what the caller adds on top.
                    result.phonemes[j].position += note.position - groupStart;
                    phonemes.Add(result.phonemes[j]);
                }
            }
            return new Phonemizer.Result { phonemes = phonemes.ToArray() };
        }

        /// <summary>
        /// One note per phoneme of the first stage, from that phoneme's position to the next one's, the
        /// last one running to the end of the group. Returned positions are absolute.
        /// </summary>
        static List<Phonemizer.Note> BuildSyllables(Phonemizer.Phoneme[] phonemes, int groupStart, int groupEnd, int tone) {
            var ordered = phonemes
                .Where(phoneme => !string.IsNullOrEmpty(phoneme.phoneme))
                .OrderBy(phoneme => phoneme.position)
                .ToArray();
            var syllables = new List<Phonemizer.Note>(ordered.Length);
            for (int i = 0; i < ordered.Length; i++) {
                int from = groupStart + ordered[i].position;
                int to = i + 1 < ordered.Length ? groupStart + ordered[i + 1].position : groupEnd;
                int duration = Math.Max(to - from, 0);
                if (duration == 0) {
                    // A zero-length note gives the second stage nothing to place, and voices need a
                    // little room for the consonant anyway.
                    duration = 1;
                }
                syllables.Add(new Phonemizer.Note {
                    lyric = ordered[i].phoneme,
                    phoneticHint = null,
                    tone = tone,
                    position = from,
                    duration = duration,
                    phonemeAttributes = null,
                });
            }
            return syllables;
        }
    }
}

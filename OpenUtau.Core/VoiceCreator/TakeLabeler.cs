using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Core.VoiceCreator {
    /// <summary>Labels a studio recording, whose sounds are known from its reclist line.</summary>
    public static class TakeLabeler {
        /// <summary>Consonant length assumed between morae of a continuous recording.</summary>
        const double ConsonantMs = 80;

        /// <param name="name">Reclist file name, in hiragana.</param>
        /// <param name="beatMs">Time between morae of the guide BGM. Needed for more than one mora.</param>
        public static List<Phoneme> Label(WavAudio audio, string name, double beatMs = 0) {
            var syllables = Kana.ToSyllables(name)
                ?? throw new ArgumentException($"\"{name}\" is not a kana recording name.");
            var parts = Segmenter.Segment(audio);
            var voiced = parts.Where(p => p.Symbol != Segmenter.Silence).ToList();
            var firstVowel = parts.FirstOrDefault(p => p.Symbol == Segmenter.Vowel)
                ?? throw new InvalidOperationException($"No vowel found in \"{name}\". Please record it again.");
            if (syllables.Count > 1 && beatMs <= ConsonantMs) {
                throw new ArgumentException("A recording with several morae needs the tempo of the guide BGM.");
            }
            double start = voiced[0].StartMs;
            double end = voiced[^1].EndMs;
            var result = new List<Phoneme>();
            for (int i = 0; i < syllables.Count; i++) {
                string syllable = syllables[i];
                string vowel = syllable == "N" ? "N" : syllable[^1..];
                string consonant = syllable == "N" ? "" : syllable[..^1];
                double vowelStart = firstVowel.StartMs + i * beatMs;
                if (i == 0 && consonant.Length > 0 && vowelStart - start < 20) {
                    // A voiced consonant looks like part of the vowel, so assume its length.
                    vowelStart = start + ConsonantMs;
                }
                double vowelEnd = end;
                if (i + 1 < syllables.Count) {
                    bool nextHasConsonant = syllables[i + 1] != "N" && syllables[i + 1].Length > 1;
                    vowelEnd = firstVowel.StartMs + (i + 1) * beatMs - (nextHasConsonant ? ConsonantMs : 0);
                }
                if (vowelEnd > end || vowelStart >= vowelEnd) {
                    throw new InvalidOperationException($"\"{name}\" is shorter than its morae. Please record it again.");
                }
                if (consonant.Length > 0) {
                    double consonantStart = i == 0 ? start : vowelStart - ConsonantMs;
                    result.Add(new Phoneme(consonant, consonantStart, vowelStart));
                }
                result.Add(new Phoneme(vowel, vowelStart, vowelEnd));
            }
            return result;
        }
    }
}

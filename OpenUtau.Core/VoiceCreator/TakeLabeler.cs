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

        /// <summary>
        /// Labels a recording named by its ARPAbet sounds, such as "b_ax_b" or "ae_ng".
        /// <c>Estimated</c> is true if a boundary could not be heard and was guessed,
        /// which is usual for voiced consonants. Those entries are worth checking by ear.
        /// </summary>
        public static (List<Phoneme> Phonemes, bool Estimated) LabelEnglish(WavAudio audio, string name) {
            var symbols = name.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries);
            var vowelAt = Array.FindIndex(symbols, OtoGenerator.IsEnglishVowel);
            if (vowelAt < 0 || vowelAt > 1 || symbols.Length - vowelAt > 2) {
                throw new ArgumentException($"\"{name}\" is not a C_V, V_C or C_V_C recording name.");
            }
            bool hasOnset = vowelAt == 1;
            bool hasCoda = symbols.Length - vowelAt == 2;
            var parts = Segmenter.Segment(audio);
            var voiced = parts.Where(p => p.Symbol != Segmenter.Silence).ToList();
            var vowel = parts.Where(p => p.Symbol == Segmenter.Vowel).OrderByDescending(p => p.LengthMs).FirstOrDefault()
                ?? throw new InvalidOperationException($"No vowel found in \"{name}\". Please record it again.");
            double start = voiced[0].StartMs;
            double end = voiced[^1].EndMs;
            double total = end - start;
            bool estimated = false;
            double vowelStart = hasOnset ? vowel.StartMs : start;
            double vowelEnd = hasCoda ? vowel.EndMs : end;
            if (hasOnset && vowelStart - start < 30) {
                vowelStart = start + Math.Min(100, total * 0.25);
                estimated = true;
            }
            if (hasCoda && end - vowelEnd < 30) {
                vowelEnd = end - Math.Min(150, total * 0.3);
                estimated = true;
            }
            if (vowelEnd - vowelStart < 50) {
                throw new InvalidOperationException($"The vowel of \"{name}\" is too short. Please record it again.");
            }
            var result = new List<Phoneme>();
            if (hasOnset) {
                result.Add(new Phoneme(symbols[0], start, vowelStart));
            }
            result.Add(new Phoneme(symbols[vowelAt], vowelStart, vowelEnd));
            if (hasCoda) {
                result.Add(new Phoneme(symbols[^1], vowelEnd, end));
            }
            return (result, estimated);
        }
    }
}

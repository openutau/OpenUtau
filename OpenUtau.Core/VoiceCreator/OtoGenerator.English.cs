using System;
using System.Collections.Generic;

namespace OpenUtau.Core.VoiceCreator {
    public static partial class OtoGenerator {
        static readonly HashSet<string> englishVowels = new HashSet<string> {
            "aa", "ae", "ah", "ao", "aw", "ax", "axr", "ay", "eh", "er", "ey", "ih", "ix", "iy", "ow", "oy", "uh", "uw",
        };
        static readonly HashSet<string> englishRests = new HashSet<string> { "sil", "pau", "br", "sp", "ap", "r_rest" };
        static readonly HashSet<string> diphthongs = new HashSet<string> { "aw", "ay", "ey", "ow", "oy" };

        public static bool IsEnglishVowel(string symbol) => englishVowels.Contains(symbol);

        delegate void AddEntry(string alias, double offset, double consonant,
            double end, double preutter, double overlap);

        /// <summary>
        /// Aliases of the "EN C+V" phonemizer: "- b", "b", "b -", "aa", "- aa", "aa -",
        /// vowel to consonant "ae n" and diphthong tails "ay-". Symbols are ARPAbet.
        /// </summary>
        static void AddEnglish(IReadOnlyList<Phoneme> phonemes, AddEntry add) {
            bool IsRest(Phoneme p) => englishRests.Contains(p.Symbol.ToLowerInvariant());
            for (int i = 0; i < phonemes.Count; i++) {
                var p = phonemes[i];
                if (IsRest(p)) {
                    continue;
                }
                // A gap between labels is silence too.
                var previous = i > 0 && !IsRest(phonemes[i - 1]) && p.StartMs - phonemes[i - 1].EndMs < 50
                    ? phonemes[i - 1] : null;
                var next = i + 1 < phonemes.Count && !IsRest(phonemes[i + 1]) && phonemes[i + 1].StartMs - p.EndMs < 50
                    ? phonemes[i + 1] : null;
                string symbol = p.Symbol.ToLowerInvariant();
                double length = p.LengthMs;

                // The whole sound, fixed for consonants and stretchable for vowels.
                void Body(string alias) {
                    if (englishVowels.Contains(symbol)) {
                        double preutter = Math.Min(30, length * 0.1);
                        add(alias, p.StartMs, Math.Min(120, length * 0.3),
                            p.EndMs - Math.Min(20, length * 0.1), preutter, preutter);
                    } else {
                        add(alias, p.StartMs, length, p.EndMs, length, length / 3);
                    }
                }

                if (previous == null) {
                    Body($"- {symbol}");
                }
                if (englishVowels.Contains(symbol)) {
                    Body(symbol);
                    if (next == null) {
                        if (diphthongs.Contains(symbol)) {
                            double tail = p.StartMs + length * 0.7;
                            add($"{symbol}-", tail, p.EndMs - tail, p.EndMs, 30, 20);
                        }
                        double release = Math.Max(p.StartMs, p.EndMs - 150);
                        double half = (p.EndMs - release) / 2;
                        add($"{symbol} -", release, half, p.EndMs, half, half / 2);
                    } else if (!englishVowels.Contains(next.Symbol.ToLowerInvariant())) {
                        double offset = Math.Max(p.StartMs, p.EndMs - 120);
                        double preutter = next.StartMs - offset;
                        add($"{symbol} {next.Symbol.ToLowerInvariant()}", offset,
                            preutter + next.LengthMs * 0.4, next.StartMs + next.LengthMs * 0.8,
                            preutter, preutter / 3);
                    }
                } else if (next == null) {
                    Body($"{symbol} -");
                } else {
                    Body(symbol);
                }
            }
        }
    }
}

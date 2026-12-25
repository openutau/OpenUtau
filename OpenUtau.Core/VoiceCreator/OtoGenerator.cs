using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace OpenUtau.Core.VoiceCreator {
    public enum BankStyle { JapaneseCv, JapaneseVcv, JapaneseCvvc, EnglishCPlusV }

    public record OtoEntry(string Wav, string Alias, double Offset, double Consonant,
        double Cutoff, double Preutter, double Overlap) {
        public override string ToString() => string.Format(CultureInfo.InvariantCulture,
            "{0}={1},{2:0.###},{3:0.###},{4:0.###},{5:0.###},{6:0.###}",
            Wav, Alias, Offset, Consonant, Cutoff, Preutter, Overlap);
    }

    /// <summary>Builds oto.ini entries from labeled audio.</summary>
    public static partial class OtoGenerator {
        static readonly HashSet<string> vowels = new HashSet<string> { "a", "i", "u", "e", "o", "N" };
        static readonly HashSet<string> rests = new HashSet<string> { "sil", "pau", "br", "cl", "q", "R" };

        record Mora(Phoneme? Consonant, Phoneme Vowel) {
            public double StartMs => Consonant?.StartMs ?? Vowel.StartMs;
            public string Romaji => (Consonant?.Symbol ?? "") + Vowel.Symbol;
        }

        /// <summary>
        /// Entries for one wav. Aliases already in <paramref name="used"/> get a number,
        /// so no take is lost.
        /// <paramref name="suffix"/> is appended to every alias, for voice colors.
        /// </summary>
        public static List<OtoEntry> Generate(string wav, IReadOnlyList<Phoneme> phonemes,
            BankStyle style, IDictionary<string, int>? used = null, string suffix = "") {
            used ??= new Dictionary<string, int>();
            var result = new List<OtoEntry>();
            void Add(string alias, double offset, double consonant, double end, double preutter, double overlap) {
                used[alias] = used.TryGetValue(alias, out var n) ? n + 1 : 1;
                if (used[alias] > 1) {
                    alias += used[alias];
                }
                alias += suffix;
                // A negative cutoff is the length counted from the offset.
                result.Add(new OtoEntry(wav, alias, offset, consonant, -(end - offset), preutter, overlap));
            }
            if (style == BankStyle.EnglishCPlusV) {
                AddEnglish(phonemes, Add);
                return result;
            }

            Mora? previous = null;
            Phoneme? pending = null;
            foreach (var p in phonemes) {
                if (rests.Contains(p.Symbol)) {
                    previous = null;
                    pending = null;
                    continue;
                }
                // Devoiced vowels are written in capitals by some labelers.
                string symbol = p.Symbol == "N" ? "N" : p.Symbol.ToLowerInvariant();
                if (!vowels.Contains(symbol)) {
                    pending = p with { Symbol = symbol };
                    continue;
                }
                var mora = new Mora(pending, p with { Symbol = symbol });
                pending = null;
                string kana = Kana.FromRomaji(mora.Romaji);
                double vowelEnd = mora.Vowel.EndMs;

                if (style == BankStyle.JapaneseVcv) {
                    if (previous == null) {
                        AddCv($"- {kana}", mora);
                    } else {
                        double offset = Math.Max(previous.Vowel.StartMs, previous.Vowel.EndMs - 250);
                        double preutter = mora.Vowel.StartMs - offset;
                        double overlap = Math.Min(80, (previous.Vowel.EndMs - offset) / 2);
                        double consonant = preutter + Math.Min(100, mora.Vowel.LengthMs * 0.3);
                        Add($"{previous.Vowel.Symbol.ToLowerInvariant()} {kana}",
                            offset, consonant, vowelEnd, preutter, overlap);
                    }
                } else {
                    AddCv(kana, mora);
                    if (previous == null) {
                        AddCv($"- {kana}", mora);
                    } else if (style == BankStyle.JapaneseCvvc && mora.Consonant != null) {
                        var c = mora.Consonant;
                        double offset = Math.Max(previous.Vowel.StartMs, previous.Vowel.EndMs - 120);
                        double preutter = c.StartMs - offset;
                        double end = c.StartMs + c.LengthMs * 0.8;
                        Add($"{previous.Vowel.Symbol.ToLowerInvariant()} {c.Symbol}", offset,
                            preutter + c.LengthMs * 0.4, end, preutter, preutter / 3);
                    }
                }
                previous = mora;
            }
            return result;

            void AddCv(string alias, Mora mora) {
                double offset = Math.Max(0, mora.StartMs - (mora.Consonant == null ? 0 : 10));
                double preutter = mora.Vowel.StartMs - offset;
                double consonant = preutter + Math.Min(100, mora.Vowel.LengthMs * 0.3);
                double overlap = mora.Consonant == null
                    ? Math.Min(30, mora.Vowel.LengthMs * 0.1)
                    : preutter / 3;
                double end = mora.Vowel.EndMs - Math.Min(20, mora.Vowel.LengthMs * 0.1);
                Add(alias, offset, consonant, end, preutter, overlap);
            }
        }

        public static string ToIni(IEnumerable<OtoEntry> entries) {
            var builder = new StringBuilder();
            foreach (var entry in entries) {
                builder.Append(entry).Append("\r\n");
            }
            return builder.ToString();
        }
    }
}

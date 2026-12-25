using System.Collections.Generic;

namespace OpenUtau.Core.VoiceCreator {
    public static class Kana {
        static readonly Dictionary<string, string> map = Build();

        static Dictionary<string, string> Build() {
            var result = new Dictionary<string, string>();
            const string vowels = "a i u e o";
            void Row(string consonant, string kana) {
                var v = vowels.Split(' ');
                var k = kana.Split(' ');
                for (int i = 0; i < v.Length; i++) {
                    if (k[i] != "_") {
                        result[consonant + v[i]] = k[i];
                    }
                }
            }
            Row("", "あ い う え お");
            Row("k", "か き く け こ");
            Row("g", "が ぎ ぐ げ ご");
            Row("s", "さ すぃ す せ そ");
            Row("sh", "しゃ し しゅ しぇ しょ");
            Row("z", "ざ ずぃ ず ぜ ぞ");
            Row("j", "じゃ じ じゅ じぇ じょ");
            Row("t", "た てぃ とぅ て と");
            Row("ch", "ちゃ ち ちゅ ちぇ ちょ");
            Row("ts", "つぁ つぃ つ つぇ つぉ");
            Row("d", "だ でぃ どぅ で ど");
            Row("n", "な に ぬ ね の");
            Row("h", "は ひ _ へ ほ");
            Row("f", "ふぁ ふぃ ふ ふぇ ふぉ");
            Row("b", "ば び ぶ べ ぼ");
            Row("p", "ぱ ぴ ぷ ぺ ぽ");
            Row("m", "ま み む め も");
            Row("y", "や _ ゆ いぇ よ");
            Row("r", "ら り る れ ろ");
            Row("w", "わ うぃ _ うぇ を");
            Row("v", "ヴぁ ヴぃ ヴ ヴぇ ヴぉ");
            foreach (var (c, i) in new[] {
                ("ky", "き"), ("gy", "ぎ"), ("ny", "に"), ("hy", "ひ"),
                ("by", "び"), ("py", "ぴ"), ("my", "み"), ("ry", "り") }) {
                Row(c, $"{i}ゃ _ {i}ゅ {i}ぇ {i}ょ");
            }
            result["N"] = "ん";
            return result;
        }

        /// <summary>
        /// Splits a recording name such as "_かきくけこ" into romaji syllables.
        /// Returns null if any part of it is not kana.
        /// </summary>
        public static List<string>? ToSyllables(string name) {
            var result = new List<string>();
            name = name.TrimStart('_');
            // Pitch and color marks such as ↑ or ↓ at the end are not sounds.
            int length = name.Length;
            while (length > 0 && !IsKana(name[length - 1])) {
                length--;
            }
            for (int i = 0; i < length;) {
                string? best = null;
                int size = 0;
                foreach (var kv in map) {
                    if (kv.Value.Length > size && i + kv.Value.Length <= length &&
                        string.CompareOrdinal(name, i, kv.Value, 0, kv.Value.Length) == 0) {
                        best = kv.Key;
                        size = kv.Value.Length;
                    }
                }
                if (best == null) {
                    return null;
                }
                result.Add(best);
                i += size;
            }
            return result.Count > 0 ? result : null;
        }

        static bool IsKana(char c) => c >= '\u3041' && c <= '\u30FF';

        /// <summary>Hiragana for a romaji syllable, or the romaji itself if unknown.</summary>
        public static string FromRomaji(string romaji) => map.TryGetValue(romaji, out var kana) ? kana : romaji;
    }
}

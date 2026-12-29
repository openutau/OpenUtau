using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.LeapSinger {
    [Phonemizer("LeapSinger Japanese", "LEAP JA", language: "JA")]
    public class LeapSingerJapanesePhonemizer : Phonemizer {
        LeapSingerSinger singer;

        static readonly Dictionary<string, string[]> KanaAndRomaji = new Dictionary<string, string[]>(StringComparer.Ordinal) {
            // Vowels
            ["あ"] = new[] { "a" }, ["ア"] = new[] { "a" }, ["a"] = new[] { "a" },
            ["い"] = new[] { "i" }, ["イ"] = new[] { "i" }, ["i"] = new[] { "i" },
            ["う"] = new[] { "u" }, ["ウ"] = new[] { "u" }, ["u"] = new[] { "u" },
            ["え"] = new[] { "e" }, ["エ"] = new[] { "e" }, ["e"] = new[] { "e" },
            ["お"] = new[] { "o" }, ["オ"] = new[] { "o" }, ["o"] = new[] { "o" },
            ["ぁ"] = new[] { "a" }, ["ァ"] = new[] { "a" },
            ["ぃ"] = new[] { "i" }, ["ィ"] = new[] { "i" },
            ["ぅ"] = new[] { "u" }, ["ゥ"] = new[] { "u" },
            ["ぇ"] = new[] { "e" }, ["ェ"] = new[] { "e" },
            ["ぉ"] = new[] { "o" }, ["ォ"] = new[] { "o" },

            // N / cl
            ["ん"] = new[] { "N" }, ["ン"] = new[] { "N" }, ["n"] = new[] { "N" }, ["nn"] = new[] { "N" }, ["N"] = new[] { "N" },
            ["っ"] = new[] { "cl" }, ["ッ"] = new[] { "cl" }, ["cl"] = new[] { "cl" }, ["q"] = new[] { "cl" },

            // K
            ["か"] = new[] { "k", "a" }, ["カ"] = new[] { "k", "a" }, ["ka"] = new[] { "k", "a" },
            ["き"] = new[] { "k", "i" }, ["キ"] = new[] { "k", "i" }, ["ki"] = new[] { "k", "i" },
            ["く"] = new[] { "k", "u" }, ["ク"] = new[] { "k", "u" }, ["ku"] = new[] { "k", "u" },
            ["け"] = new[] { "k", "e" }, ["ケ"] = new[] { "k", "e" }, ["ke"] = new[] { "k", "e" },
            ["こ"] = new[] { "k", "o" }, ["コ"] = new[] { "k", "o" }, ["ko"] = new[] { "k", "o" },
            ["きゃ"] = new[] { "ky", "a" }, ["キャ"] = new[] { "ky", "a" }, ["kya"] = new[] { "ky", "a" },
            ["きゅ"] = new[] { "ky", "u" }, ["キュ"] = new[] { "ky", "u" }, ["kyu"] = new[] { "ky", "u" },
            ["きぇ"] = new[] { "ky", "e" }, ["キェ"] = new[] { "ky", "e" }, ["kye"] = new[] { "ky", "e" },
            ["きょ"] = new[] { "ky", "o" }, ["キョ"] = new[] { "ky", "o" }, ["kyo"] = new[] { "ky", "o" },

            // G
            ["が"] = new[] { "g", "a" }, ["ガ"] = new[] { "g", "a" }, ["ga"] = new[] { "g", "a" },
            ["ぎ"] = new[] { "g", "i" }, ["ギ"] = new[] { "g", "i" }, ["gi"] = new[] { "g", "i" },
            ["ぐ"] = new[] { "g", "u" }, ["グ"] = new[] { "g", "u" }, ["gu"] = new[] { "g", "u" },
            ["げ"] = new[] { "g", "e" }, ["ゲ"] = new[] { "g", "e" }, ["ge"] = new[] { "g", "e" },
            ["ご"] = new[] { "g", "o" }, ["ゴ"] = new[] { "g", "o" }, ["go"] = new[] { "g", "o" },
            ["ぎゃ"] = new[] { "gy", "a" }, ["ギャ"] = new[] { "gy", "a" }, ["gya"] = new[] { "gy", "a" },
            ["ぎゅ"] = new[] { "gy", "u" }, ["ギュ"] = new[] { "gy", "u" }, ["gyu"] = new[] { "gy", "u" },
            ["ぎぇ"] = new[] { "gy", "e" }, ["ギェ"] = new[] { "gy", "e" }, ["gye"] = new[] { "gy", "e" },
            ["ぎょ"] = new[] { "gy", "o" }, ["ギョ"] = new[] { "gy", "o" }, ["gyo"] = new[] { "gy", "o" },

            // S / SH
            ["さ"] = new[] { "s", "a" }, ["サ"] = new[] { "s", "a" }, ["sa"] = new[] { "s", "a" },
            ["すぃ"] = new[] { "s", "i" }, ["スィ"] = new[] { "s", "i" }, ["si"] = new[] { "s", "i" },
            ["す"] = new[] { "s", "u" }, ["ス"] = new[] { "s", "u" }, ["su"] = new[] { "s", "u" },
            ["せ"] = new[] { "s", "e" }, ["セ"] = new[] { "s", "e" }, ["se"] = new[] { "s", "e" },
            ["そ"] = new[] { "s", "o" }, ["ソ"] = new[] { "s", "o" }, ["so"] = new[] { "s", "o" },
            ["し"] = new[] { "sh", "i" }, ["シ"] = new[] { "sh", "i" }, ["shi"] = new[] { "sh", "i" },
            ["しゃ"] = new[] { "sh", "a" }, ["シャ"] = new[] { "sh", "a" }, ["sha"] = new[] { "sh", "a" }, ["sya"] = new[] { "sh", "a" },
            ["しゅ"] = new[] { "sh", "u" }, ["シュ"] = new[] { "sh", "u" }, ["shu"] = new[] { "sh", "u" }, ["syu"] = new[] { "sh", "u" },
            ["しぇ"] = new[] { "sh", "e" }, ["シェ"] = new[] { "sh", "e" }, ["she"] = new[] { "sh", "e" }, ["sye"] = new[] { "sh", "e" },
            ["しょ"] = new[] { "sh", "o" }, ["ショ"] = new[] { "sh", "o" }, ["sho"] = new[] { "sh", "o" }, ["syo"] = new[] { "sh", "o" },

            // Z / J
            ["ざ"] = new[] { "z", "a" }, ["ザ"] = new[] { "z", "a" }, ["za"] = new[] { "z", "a" },
            ["ずぃ"] = new[] { "z", "i" }, ["ズィ"] = new[] { "z", "i" }, ["zi"] = new[] { "z", "i" },
            ["ず"] = new[] { "z", "u" }, ["ズ"] = new[] { "z", "u" }, ["zu"] = new[] { "z", "u" },
            ["づ"] = new[] { "z", "u" }, ["ヅ"] = new[] { "z", "u" },
            ["ぜ"] = new[] { "z", "e" }, ["ゼ"] = new[] { "z", "e" }, ["ze"] = new[] { "z", "e" },
            ["ぞ"] = new[] { "z", "o" }, ["ゾ"] = new[] { "z", "o" }, ["zo"] = new[] { "z", "o" },
            ["じ"] = new[] { "j", "i" }, ["ジ"] = new[] { "j", "i" }, ["ji"] = new[] { "j", "i" },
            ["ぢ"] = new[] { "j", "i" }, ["ヂ"] = new[] { "j", "i" },
            ["じゃ"] = new[] { "j", "a" }, ["ジャ"] = new[] { "j", "a" }, ["ja"] = new[] { "j", "a" }, ["jya"] = new[] { "j", "a" },
            ["じゅ"] = new[] { "j", "u" }, ["ジュ"] = new[] { "j", "u" }, ["ju"] = new[] { "j", "u" }, ["jyu"] = new[] { "j", "u" },
            ["じぇ"] = new[] { "j", "e" }, ["ジェ"] = new[] { "j", "e" }, ["je"] = new[] { "j", "e" }, ["jye"] = new[] { "j", "e" },
            ["じょ"] = new[] { "j", "o" }, ["ジョ"] = new[] { "j", "o" }, ["jo"] = new[] { "j", "o" }, ["jyo"] = new[] { "j", "o" },

            // T / TS / CH / TY
            ["た"] = new[] { "t", "a" }, ["タ"] = new[] { "t", "a" }, ["ta"] = new[] { "t", "a" },
            ["てぃ"] = new[] { "ty", "i" }, ["ティ"] = new[] { "ty", "i" }, ["ti"] = new[] { "ty", "i" }, ["tyi"] = new[] { "ty", "i" },
            ["とぅ"] = new[] { "t", "u" }, ["トゥ"] = new[] { "t", "u" }, ["tu"] = new[] { "t", "u" },
            ["て"] = new[] { "t", "e" }, ["テ"] = new[] { "t", "e" }, ["te"] = new[] { "t", "e" },
            ["と"] = new[] { "t", "o" }, ["ト"] = new[] { "t", "o" }, ["to"] = new[] { "t", "o" },
            ["つ"] = new[] { "ts", "u" }, ["ツ"] = new[] { "ts", "u" }, ["tsu"] = new[] { "ts", "u" },
            ["つぁ"] = new[] { "ts", "a" }, ["ツァ"] = new[] { "ts", "a" }, ["tsa"] = new[] { "ts", "a" },
            ["つぃ"] = new[] { "ts", "i" }, ["ツィ"] = new[] { "ts", "i" }, ["tsi"] = new[] { "ts", "i" },
            ["つぇ"] = new[] { "ts", "e" }, ["ツェ"] = new[] { "ts", "e" }, ["tse"] = new[] { "ts", "e" },
            ["つぉ"] = new[] { "ts", "o" }, ["ツォ"] = new[] { "ts", "o" }, ["tso"] = new[] { "ts", "o" },
            ["ち"] = new[] { "ch", "i" }, ["チ"] = new[] { "ch", "i" }, ["chi"] = new[] { "ch", "i" },
            ["ちゃ"] = new[] { "ch", "a" }, ["チャ"] = new[] { "ch", "a" }, ["cha"] = new[] { "ch", "a" },
            ["ちゅ"] = new[] { "ch", "u" }, ["チュ"] = new[] { "ch", "u" }, ["chu"] = new[] { "ch", "u" },
            ["ちぇ"] = new[] { "ch", "e" }, ["チェ"] = new[] { "ch", "e" }, ["che"] = new[] { "ch", "e" },
            ["ちょ"] = new[] { "ch", "o" }, ["チョ"] = new[] { "ch", "o" }, ["cho"] = new[] { "ch", "o" },
            ["てゃ"] = new[] { "ty", "a" }, ["テャ"] = new[] { "ty", "a" }, ["tya"] = new[] { "ty", "a" },
            ["てゅ"] = new[] { "ty", "u" }, ["テュ"] = new[] { "ty", "u" }, ["tyu"] = new[] { "ty", "u" },
            ["てょ"] = new[] { "ty", "o" }, ["テョ"] = new[] { "ty", "o" }, ["tyo"] = new[] { "ty", "o" },

            // D / DY
            ["だ"] = new[] { "d", "a" }, ["ダ"] = new[] { "d", "a" }, ["da"] = new[] { "d", "a" },
            ["でぃ"] = new[] { "dy", "i" }, ["ディ"] = new[] { "dy", "i" }, ["di"] = new[] { "dy", "i" }, ["dyi"] = new[] { "dy", "i" },
            ["どぅ"] = new[] { "d", "u" }, ["ドゥ"] = new[] { "d", "u" }, ["du"] = new[] { "d", "u" },
            ["で"] = new[] { "d", "e" }, ["デ"] = new[] { "d", "e" }, ["de"] = new[] { "d", "e" },
            ["ど"] = new[] { "d", "o" }, ["ド"] = new[] { "d", "o" }, ["do"] = new[] { "d", "o" },
            ["でゃ"] = new[] { "dy", "a" }, ["デャ"] = new[] { "dy", "a" }, ["dya"] = new[] { "dy", "a" },
            ["でゅ"] = new[] { "dy", "u" }, ["デュ"] = new[] { "dy", "u" }, ["dyu"] = new[] { "dy", "u" },
            ["でょ"] = new[] { "dy", "o" }, ["デョ"] = new[] { "dy", "o" }, ["dyo"] = new[] { "dy", "o" },

            // N / NY
            ["な"] = new[] { "n", "a" }, ["ナ"] = new[] { "n", "a" }, ["na"] = new[] { "n", "a" },
            ["に"] = new[] { "n", "i" }, ["ニ"] = new[] { "n", "i" }, ["ni"] = new[] { "n", "i" },
            ["ぬ"] = new[] { "n", "u" }, ["ヌ"] = new[] { "n", "u" }, ["nu"] = new[] { "n", "u" },
            ["ね"] = new[] { "n", "e" }, ["ネ"] = new[] { "n", "e" }, ["ne"] = new[] { "n", "e" },
            ["の"] = new[] { "n", "o" }, ["ノ"] = new[] { "n", "o" }, ["no"] = new[] { "n", "o" },
            ["にゃ"] = new[] { "ny", "a" }, ["ニャ"] = new[] { "ny", "a" }, ["nya"] = new[] { "ny", "a" },
            ["にゅ"] = new[] { "ny", "u" }, ["ニュ"] = new[] { "ny", "u" }, ["nyu"] = new[] { "ny", "u" },
            ["にぇ"] = new[] { "ny", "e" }, ["ニェ"] = new[] { "ny", "e" }, ["nye"] = new[] { "ny", "e" },
            ["にょ"] = new[] { "ny", "o" }, ["ニョ"] = new[] { "ny", "o" }, ["nyo"] = new[] { "ny", "o" },

            // H / HY / F / FY
            ["は"] = new[] { "h", "a" }, ["ハ"] = new[] { "h", "a" }, ["ha"] = new[] { "h", "a" },
            ["ひ"] = new[] { "hy", "i" }, ["ヒ"] = new[] { "hy", "i" }, ["hi"] = new[] { "hy", "i" },
            ["ふ"] = new[] { "f", "u" }, ["フ"] = new[] { "f", "u" }, ["fu"] = new[] { "f", "u" }, ["hu"] = new[] { "f", "u" },
            ["へ"] = new[] { "h", "e" }, ["ヘ"] = new[] { "h", "e" }, ["he"] = new[] { "h", "e" },
            ["ほ"] = new[] { "h", "o" }, ["ホ"] = new[] { "h", "o" }, ["ho"] = new[] { "h", "o" },
            ["ひゃ"] = new[] { "hy", "a" }, ["ヒャ"] = new[] { "hy", "a" }, ["hya"] = new[] { "hy", "a" },
            ["ひゅ"] = new[] { "hy", "u" }, ["ヒュ"] = new[] { "hy", "u" }, ["hyu"] = new[] { "hy", "u" },
            ["ひぇ"] = new[] { "hy", "e" }, ["ヒェ"] = new[] { "hy", "e" }, ["hye"] = new[] { "hy", "e" },
            ["ひょ"] = new[] { "hy", "o" }, ["ヒョ"] = new[] { "hy", "o" }, ["hyo"] = new[] { "hy", "o" },
            ["ふぁ"] = new[] { "f", "a" }, ["ファ"] = new[] { "f", "a" }, ["fa"] = new[] { "f", "a" },
            ["ふぃ"] = new[] { "fy", "i" }, ["フィ"] = new[] { "fy", "i" }, ["fi"] = new[] { "fy", "i" },
            ["ふぇ"] = new[] { "f", "e" }, ["フェ"] = new[] { "f", "e" }, ["fe"] = new[] { "f", "e" },
            ["ふぉ"] = new[] { "f", "o" }, ["フォ"] = new[] { "f", "o" }, ["fo"] = new[] { "f", "o" },
            ["ふゃ"] = new[] { "fy", "a" }, ["フャ"] = new[] { "fy", "a" }, ["fya"] = new[] { "fy", "a" },
            ["ふゅ"] = new[] { "fy", "u" }, ["フュ"] = new[] { "fy", "u" }, ["fyu"] = new[] { "fy", "u" },
            ["ふょ"] = new[] { "fy", "o" }, ["フョ"] = new[] { "fy", "o" }, ["fyo"] = new[] { "fy", "o" },

            // B / BY
            ["ば"] = new[] { "b", "a" }, ["バ"] = new[] { "b", "a" }, ["ba"] = new[] { "b", "a" },
            ["び"] = new[] { "b", "i" }, ["ビ"] = new[] { "b", "i" }, ["bi"] = new[] { "b", "i" },
            ["ぶ"] = new[] { "b", "u" }, ["ブ"] = new[] { "b", "u" }, ["bu"] = new[] { "b", "u" },
            ["べ"] = new[] { "b", "e" }, ["ベ"] = new[] { "b", "e" }, ["be"] = new[] { "b", "e" },
            ["ぼ"] = new[] { "b", "o" }, ["ボ"] = new[] { "b", "o" }, ["bo"] = new[] { "b", "o" },
            ["びゃ"] = new[] { "by", "a" }, ["ビャ"] = new[] { "by", "a" }, ["bya"] = new[] { "by", "a" },
            ["びゅ"] = new[] { "by", "u" }, ["ビュ"] = new[] { "by", "u" }, ["byu"] = new[] { "by", "u" },
            ["びぇ"] = new[] { "by", "e" }, ["ビェ"] = new[] { "by", "e" }, ["bye"] = new[] { "by", "e" },
            ["びょ"] = new[] { "by", "o" }, ["ビョ"] = new[] { "by", "o" }, ["byo"] = new[] { "by", "o" },

            // P / PY
            ["ぱ"] = new[] { "p", "a" }, ["パ"] = new[] { "p", "a" }, ["pa"] = new[] { "p", "a" },
            ["ぴ"] = new[] { "p", "i" }, ["ピ"] = new[] { "p", "i" }, ["pi"] = new[] { "p", "i" },
            ["ぷ"] = new[] { "p", "u" }, ["プ"] = new[] { "p", "u" }, ["pu"] = new[] { "p", "u" },
            ["ぺ"] = new[] { "p", "e" }, ["ペ"] = new[] { "p", "e" }, ["pe"] = new[] { "p", "e" },
            ["ぽ"] = new[] { "p", "o" }, ["ポ"] = new[] { "p", "o" }, ["po"] = new[] { "p", "o" },
            ["ぴゃ"] = new[] { "py", "a" }, ["ピャ"] = new[] { "py", "a" }, ["pya"] = new[] { "py", "a" },
            ["ぴゅ"] = new[] { "py", "u" }, ["ピュ"] = new[] { "py", "u" }, ["pyu"] = new[] { "py", "u" },
            ["ぴぇ"] = new[] { "py", "e" }, ["ピェ"] = new[] { "py", "e" }, ["pye"] = new[] { "py", "e" },
            ["ぴょ"] = new[] { "py", "o" }, ["ピョ"] = new[] { "py", "o" }, ["pyo"] = new[] { "py", "o" },

            // M / MY
            ["ま"] = new[] { "m", "a" }, ["マ"] = new[] { "m", "a" }, ["ma"] = new[] { "m", "a" },
            ["み"] = new[] { "m", "i" }, ["ミ"] = new[] { "m", "i" }, ["mi"] = new[] { "m", "i" },
            ["む"] = new[] { "m", "u" }, ["ム"] = new[] { "m", "u" }, ["mu"] = new[] { "m", "u" },
            ["め"] = new[] { "m", "e" }, ["メ"] = new[] { "m", "e" }, ["me"] = new[] { "m", "e" },
            ["も"] = new[] { "m", "o" }, ["モ"] = new[] { "m", "o" }, ["mo"] = new[] { "m", "o" },
            ["みゃ"] = new[] { "my", "a" }, ["ミャ"] = new[] { "my", "a" }, ["mya"] = new[] { "my", "a" },
            ["みゅ"] = new[] { "my", "u" }, ["ミュ"] = new[] { "my", "u" }, ["myu"] = new[] { "my", "u" },
            ["みぇ"] = new[] { "my", "e" }, ["ミェ"] = new[] { "my", "e" }, ["mye"] = new[] { "my", "e" },
            ["みょ"] = new[] { "my", "o" }, ["ミョ"] = new[] { "my", "o" }, ["myo"] = new[] { "my", "o" },

            // Y
            ["や"] = new[] { "y", "a" }, ["ヤ"] = new[] { "y", "a" }, ["ya"] = new[] { "y", "a" },
            ["いぃ"] = new[] { "y", "i" }, ["イィ"] = new[] { "y", "i" }, ["yi"] = new[] { "y", "i" },
            ["ゆ"] = new[] { "y", "u" }, ["ユ"] = new[] { "y", "u" }, ["yu"] = new[] { "y", "u" },
            ["いぇ"] = new[] { "y", "e" }, ["イェ"] = new[] { "y", "e" }, ["ye"] = new[] { "y", "e" },
            ["よ"] = new[] { "y", "o" }, ["ヨ"] = new[] { "y", "o" }, ["yo"] = new[] { "y", "o" },

            // R / RY
            ["ら"] = new[] { "r", "a" }, ["ラ"] = new[] { "r", "a" }, ["ra"] = new[] { "r", "a" },
            ["り"] = new[] { "r", "i" }, ["リ"] = new[] { "r", "i" }, ["ri"] = new[] { "r", "i" },
            ["る"] = new[] { "r", "u" }, ["ル"] = new[] { "r", "u" }, ["ru"] = new[] { "r", "u" },
            ["れ"] = new[] { "r", "e" }, ["レ"] = new[] { "r", "e" }, ["re"] = new[] { "r", "e" },
            ["ろ"] = new[] { "r", "o" }, ["ロ"] = new[] { "r", "o" }, ["ro"] = new[] { "r", "o" },
            ["りゃ"] = new[] { "ry", "a" }, ["リャ"] = new[] { "ry", "a" }, ["rya"] = new[] { "ry", "a" },
            ["りゅ"] = new[] { "ry", "u" }, ["リュ"] = new[] { "ry", "u" }, ["ryu"] = new[] { "ry", "u" },
            ["りぇ"] = new[] { "ry", "e" }, ["リェ"] = new[] { "ry", "e" }, ["rye"] = new[] { "ry", "e" },
            ["りょ"] = new[] { "ry", "o" }, ["リョ"] = new[] { "ry", "o" }, ["ryo"] = new[] { "ry", "o" },

            // W
            ["わ"] = new[] { "w", "a" }, ["ワ"] = new[] { "w", "a" }, ["wa"] = new[] { "w", "a" },
            ["うぃ"] = new[] { "w", "i" }, ["ウィ"] = new[] { "w", "i" }, ["wi"] = new[] { "w", "i" },
            ["うぅ"] = new[] { "w", "u" }, ["ウゥ"] = new[] { "w", "u" }, ["wu"] = new[] { "w", "u" },
            ["うぇ"] = new[] { "w", "e" }, ["ウェ"] = new[] { "w", "e" }, ["we"] = new[] { "w", "e" },
            ["を"] = new[] { "o" }, ["ヲ"] = new[] { "o" }, ["wo"] = new[] { "w", "o" },
            ["うぉ"] = new[] { "w", "o" }, ["ウォ"] = new[] { "w", "o" },

            // V
            ["ヴぁ"] = new[] { "v", "a" }, ["ヴァ"] = new[] { "v", "a" }, ["va"] = new[] { "v", "a" },
            ["ヴぃ"] = new[] { "v", "i" }, ["ヴィ"] = new[] { "v", "i" }, ["vi"] = new[] { "v", "i" },
            ["ヴ"] = new[] { "v", "u" }, ["vu"] = new[] { "v", "u" },
            ["ヴぇ"] = new[] { "v", "e" }, ["ヴェ"] = new[] { "v", "e" }, ["ve"] = new[] { "v", "e" },
            ["ヴぉ"] = new[] { "v", "o" }, ["ヴォ"] = new[] { "v", "o" }, ["vo"] = new[] { "v", "o" },

            // Rest / Breath
            ["R"] = new[] { "pau" }, ["r"] = new[] { "pau" }, ["pau"] = new[] { "pau" },
            ["SP"] = new[] { "pau" }, ["sil"] = new[] { "pau" },
            ["br"] = new[] { "br" }, ["AP"] = new[] { "br" },
        };

        public override void SetSinger(USinger singer) {
            this.singer = singer as LeapSingerSinger;
        }

        string[] ResolveLyrics(string lyric, Note? prevNeighbour) {
            string cleaned = (lyric ?? string.Empty).Trim();
            if (cleaned.Length == 0) {
                return new[] { "pau" };
            }
            if (cleaned == "ー" || cleaned == "-") {
                if (prevNeighbour.HasValue) {
                    var prevPhs = ResolveLyrics(prevNeighbour.Value.lyric, null);
                    if (prevPhs.Length > 0) {
                        return new[] { prevPhs[prevPhs.Length - 1] };
                    }
                }
                return new[] { "a" };
            }
            if (KanaAndRomaji.TryGetValue(cleaned, out var exact)) {
                return exact;
            }
            string lower = cleaned.ToLowerInvariant();
            if (KanaAndRomaji.TryGetValue(lower, out var lowerMatch)) {
                return lowerMatch;
            }
            if (singer != null && singer.HasPhoneme(cleaned)) {
                return new[] { cleaned };
            }
            // Space-separated explicit phonemes, e.g. "k a"
            if (cleaned.Contains(' ')) {
                var parts = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0) {
                    return parts;
                }
            }
            return new[] { cleaned };
        }

        // Consonant lengths (ms) from Tsuyone Dudu's cons_dur_profile.json (PrettyPitch floors).
        // Mid = inside a phrase, Lead = first note of a phrase / after a rest (VocaTab uses longer leading consonants).
        static readonly Dictionary<string, double> ConsMs = new Dictionary<string, double>(StringComparer.Ordinal) {
            ["k"] = 80, ["ky"] = 55, ["g"] = 55, ["gy"] = 45,
            ["s"] = 95, ["sh"] = 105, ["z"] = 65, ["j"] = 65,
            ["t"] = 65, ["ts"] = 105, ["ch"] = 90, ["ty"] = 55,
            ["d"] = 50, ["dy"] = 40, ["n"] = 45, ["ny"] = 45,
            ["h"] = 60, ["hy"] = 65, ["f"] = 75, ["fy"] = 55,
            ["b"] = 50, ["by"] = 40, ["p"] = 40, ["py"] = 65,
            ["m"] = 60, ["my"] = 50, ["y"] = 45, ["r"] = 35, ["ry"] = 35,
            ["w"] = 40, ["v"] = 50, ["cl"] = 40,
            ["GlottalStop"] = 50, ["vf"] = 50, ["Edge"] = 45,
        };
        static readonly Dictionary<string, double> LeadConsMs = new Dictionary<string, double>(StringComparer.Ordinal) {
            ["k"] = 100, ["m"] = 110, ["w"] = 75, ["t"] = 50, ["h"] = 100,
            ["s"] = 190, ["f"] = 135, ["sh"] = 205, ["n"] = 110, ["y"] = 120,
            ["ts"] = 175, ["d"] = 70, ["r"] = 95, ["ch"] = 170, ["b"] = 45,
        };
        static readonly HashSet<string> Nuclei = new HashSet<string>(StringComparer.Ordinal) {
            "a", "i", "u", "e", "o", "A", "I", "U", "E", "O", "N",
        };
        static readonly HashSet<string> Rests = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "R", "r", "pau", "SP", "sil", "br", "AP", "-",
        };

        const double DefaultConsMs = 60.0;
        const double MinConsMs = 15.0;
        const double PrevVowelKeepMs = 40.0;   // never eat the previous vowel below this
        const double MaxPrevShare = 0.6;       // nor more than 60% of the previous note

        static bool IsNucleus(string ph) => Nuclei.Contains(ph);

        static bool IsRestNote(Note n) {
            string l = (n.lyric ?? string.Empty).Trim();
            return l.Length == 0 || Rests.Contains(l);
        }

        double NoteMs(Note n) {
            if (timeAxis != null) {
                return timeAxis.TickPosToMsPos(n.position + n.duration) - timeAxis.TickPosToMsPos(n.position);
            }
            return n.duration * 500.0 / 480.0; // fallback ~120 bpm
        }

        int TicksBefore(int tick, double ms) {
            if (timeAxis != null) {
                double msPos = timeAxis.TickPosToMsPos(tick);
                return Math.Max(0, tick - timeAxis.MsPosToTickPos(msPos - ms));
            }
            return Math.Max(0, (int)Math.Round(ms * 480.0 / 500.0));
        }

        int TicksAfter(int tick, double ms) {
            if (timeAxis != null) {
                double msPos = timeAxis.TickPosToMsPos(tick);
                return Math.Max(0, timeAxis.MsPosToTickPos(msPos + ms) - tick);
            }
            return Math.Max(0, (int)Math.Round(ms * 480.0 / 500.0));
        }

        public override Result Process(Note[] notes, Note? prev, Note? next, Note? prevNeighbour, Note? nextNeighbour, Note[] prevNeighbours) {
            var phs = ResolveLyrics(notes[0].lyric, prevNeighbour);
            if (phs.Length == 1) {
                return MakeSimpleResult(phs[0]);
            }

            // Onset consonants = leading non-nucleus phonemes. They are sung BEFORE the beat,
            // so the vowel (nucleus) starts exactly at the note start (position 0), as in VocaTab/PrettyPitch.
            int onsetCount = 0;
            while (onsetCount < phs.Length && !IsNucleus(phs[onsetCount])) {
                onsetCount++;
            }
            if (onsetCount == phs.Length) {
                onsetCount = 0; // no nucleus at all: keep everything on the note
            }

            int notePos = notes[0].position;
            int totalDuration = notes.Sum(n => n.duration);
            var positions = new int[phs.Length];

            if (onsetCount > 0) {
                bool lead = !prev.HasValue || !prevNeighbour.HasValue || IsRestNote(prev.Value);
                var lens = new double[onsetCount];
                double sum = 0;
                for (int i = 0; i < onsetCount; i++) {
                    double ms;
                    if (lead && LeadConsMs.TryGetValue(phs[i], out var leadMs)) {
                        ms = leadMs;
                    } else if (ConsMs.TryGetValue(phs[i], out var midMs)) {
                        ms = midMs;
                    } else {
                        ms = DefaultConsMs;
                    }
                    lens[i] = ms;
                    sum += ms;
                }

                // Room before the beat: the gap after the previous note plus part of the previous note.
                if (prev.HasValue && !IsRestNote(prev.Value)) {
                    double prevMs = NoteMs(prev.Value);
                    double gapMs = 0;
                    if (timeAxis != null) {
                        gapMs = Math.Max(0, timeAxis.TickPosToMsPos(notePos) - timeAxis.TickPosToMsPos(prev.Value.position + prev.Value.duration));
                    } else {
                        gapMs = Math.Max(0, (notePos - (prev.Value.position + prev.Value.duration)) * 500.0 / 480.0);
                    }
                    double intoPrev = Math.Max(0, Math.Min(prevMs * MaxPrevShare, prevMs - PrevVowelKeepMs));
                    double avail = gapMs + intoPrev;
                    if (sum > avail && sum > 0) {
                        double scale = Math.Max(avail, Math.Min(sum, MinConsMs * onsetCount)) / sum;
                        for (int i = 0; i < onsetCount; i++) {
                            lens[i] *= scale;
                        }
                        sum *= scale;
                    }
                }

                double before = sum;
                int prevTick = -TicksBefore(notePos, before);
                for (int i = 0; i < onsetCount; i++) {
                    positions[i] = prevTick;
                    before -= lens[i];
                    prevTick = i == onsetCount - 1 ? 0 : -TicksBefore(notePos, Math.Max(0, before));
                }
            }

            // Nucleus at the beat; anything after it (rare codas) spread inside the note.
            positions[onsetCount] = 0;
            int after = phs.Length - onsetCount - 1;
            if (after > 0) {
                double noteMs = notes.Sum(n => NoteMs(n));
                for (int k = 1; k <= after; k++) {
                    positions[onsetCount + k] = Math.Min(totalDuration - 1, TicksAfter(notePos, noteMs * k / (after + 1)));
                }
            }

            var list = new Phoneme[phs.Length];
            for (int i = 0; i < phs.Length; i++) {
                list[i] = new Phoneme { phoneme = phs[i], position = positions[i] };
            }
            return new Result { phonemes = list };
        }
    }
}

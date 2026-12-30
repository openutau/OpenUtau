using System;
using System.IO;
using Xunit;

namespace OpenUtau.Core.Voicevox {
    public class VoicevoxLyricNormalizationTest {
        [Theory]
        [InlineData("に", "に")]
        [InlineData("きゃ", "きゃ")]
        [InlineData("カ", "か")]
        [InlineData("カタカナ", "かたかな")]
        [InlineData("ヴァ", "ゔぁ")]
        [InlineData("ヴぁ", "ゔぁ")]
        [InlineData("ニンゲン", "にんげん")]
        //Half-width katakana is composed to its full-width form first.
        [InlineData("ｶ", "か")]
        [InlineData("ｶﾀｶﾅ", "かたかな")]
        [InlineData("ｳﾞ", "ゔ")]
        //ヷヸヹヺ have no single hiragana counterpart, so they are left alone.
        [InlineData("ヷ", "ヷ")]
        //The long vowel mark and latin lyrics are left alone.
        [InlineData("ラー", "らー")]
        [InlineData("R", "R")]
        [InlineData("a か", "a か")]
        [InlineData("", "")]
        [InlineData("好", "好")]
        public void NormalizeLyric_OnlyRewritesKatakana(string input, string expected) {
            Assert.Equal(expected, VoicevoxUtils.NormalizeLyric(input));
        }

        [Theory]
        [InlineData("カ", "か")]
        [InlineData("きゃ", "きゃ")]
        [InlineData("ニ", "に")]
        [InlineData("ヴァ", "ゔぁ")]
        [InlineData("ジョ", "じょ")]
        public void NormalizedSingleMoraLyricIsRecognized(string katakana, string expected) {
            string hiragana = VoicevoxUtils.NormalizeLyric(katakana);
            Assert.Equal(expected, hiragana);
            Assert.True(VoicevoxUtils.IsKana(hiragana), $"{hiragana} should be a valid VOICEVOX lyric");
        }

        [Theory]
        [InlineData("カ", "か")]
        [InlineData("か", "か")]
        [InlineData("ｶ", "か")]
        [InlineData("ヴァ", "ゔぁ")]
        //Lyrics the engine cannot use come back empty, which is a rest, not silence without a reason.
        [InlineData("カタカナ", "")]
        [InlineData("好", "")]
        public void ToQueryLyric_UsesTheNormalizedLyric(string lyric, string expected) {
            Assert.Equal(expected, VoicevoxUtils.ToQueryLyric(lyric));
        }

        [Fact]
        public void MultipleMoraeInOneLyricIsStillNotAValidLyric() {
            //The engine takes at most one mora per note, so this still has to be split into
            //several notes by the user (or a batch edit); normalization alone cannot fix it.
            string hiragana = VoicevoxUtils.NormalizeLyric("ニンゲン");
            Assert.Equal("にんげん", hiragana);
            Assert.False(VoicevoxUtils.IsKana(hiragana));
        }

        [Fact]
        public void DictionaryEntriesSpelledInKatakanaAreFoundByBothSpellings() {
            //Kana lyrics are looked up as hiragana, so a dictionary entry spelled in katakana
            //needs the hiragana alias it gets at load time, or it would stop matching.
            string dir = Path.Combine(Path.GetTempPath(), "openutau-voicevox-dict-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                File.WriteAllText(Path.Combine(dir, "dictionary.yaml"),
                    "list:\n" +
                    "- カタカナ: かたかな\n" +
                    "- 漢字: カンジ\n");
                var dic = new Dictionary_list();
                dic.Loaddic(Path.Combine(dir, "character.yaml"));
                Assert.True(dic.IsDic("カタカナ"));
                Assert.True(dic.IsDic("かたかな"));
                Assert.Equal("かたかな", dic.Lyrictodic("かたかな"));
                Assert.True(dic.IsDic("漢字"));
            } finally {
                Directory.Delete(dir, true);
            }
        }
    }
}

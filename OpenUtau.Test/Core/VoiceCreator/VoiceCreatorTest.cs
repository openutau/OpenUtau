using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.VoiceCreator;
using Xunit;

namespace OpenUtau.Core {
    public class VoiceCreatorTest {
        const int Rate = 44100;

        /// <summary>Silence, a noise burst, then a tone: a stand-in for "ka".</summary>
        static WavAudio FakeKa(double roomNoise = 0.001) {
            var random = new Random(1);
            var samples = new float[Rate];
            for (int i = 0; i < samples.Length; i++) {
                double t = (double)i / Rate;
                double s = (random.NextDouble() - 0.5) * 2 * roomNoise;
                if (t >= 0.2 && t < 0.3) {
                    s += (random.NextDouble() - 0.5) * 0.2;
                } else if (t >= 0.3 && t < 0.8) {
                    s += 0.3 * Math.Sin(2 * Math.PI * 220 * t);
                }
                samples[i] = (float)s;
            }
            return new WavAudio(samples, Rate);
        }

        static double Rms(WavAudio audio, double start, double end) =>
            Math.Sqrt(audio.Slice(start, end).Samples.Average(s => (double)s * s));

        [Fact]
        public void WavRoundTrip() {
            var path = Path.GetTempFileName();
            try {
                var audio = FakeKa();
                audio.Save(path);
                var loaded = WavAudio.Load(path);
                Assert.Equal(Rate, loaded.SampleRate);
                Assert.Equal(audio.Samples.Length, loaded.Samples.Length);
                Assert.InRange(Math.Abs(audio.Samples[20000] - loaded.Samples[20000]), 0, 0.001);
            } finally {
                File.Delete(path);
            }
        }

        [Fact]
        public void CleanupLowersNoiseAndRaisesVolume() {
            var audio = FakeKa(0.01);
            var clean = AudioCleanup.Process(audio, new CleanupOptions());
            Assert.Equal(audio.Samples.Length, clean.Samples.Length);
            Assert.InRange(clean.Samples.Max(s => Math.Abs(s)), 0.70, 0.72);
            double before = Rms(audio, 50, 150) / Rms(audio, 400, 700);
            double after = Rms(clean, 50, 150) / Rms(clean, 400, 700);
            Assert.True(after < before * 0.5, $"{before} -> {after}");
        }

        [Fact]
        public void SegmentsAndLabelsASingleMora() {
            var labels = TakeLabeler.Label(FakeKa(), "か");
            Assert.Equal(new[] { "k", "a" }, labels.Select(p => p.Symbol));
            Assert.InRange(labels[0].StartMs, 180, 220);
            Assert.InRange(labels[1].StartMs, 270, 330);
            Assert.InRange(labels[1].EndMs, 780, 830);
        }

        [Fact]
        public void ReadsBothLabelTimeFormats() {
            var hts = LabFile.Parse(new[] { "0 1000000 sil", "1000000 2500000 a" });
            var audacity = LabFile.Parse(new[] { "0.0 0.1 sil", "0.1 0.25 a" });
            Assert.Equal(hts, audacity);
            Assert.Equal(250, hts[1].EndMs, 3);
        }

        [Fact]
        public void GeneratesAliasesForEachStyle() {
            var labels = LabFile.Parse(new[] {
                "0.0 0.1 sil", "0.1 0.2 k", "0.2 0.5 a", "0.5 0.6 s", "0.6 0.9 a", "0.9 1.0 N",
            });
            string[] Aliases(BankStyle style) =>
                OtoGenerator.Generate("x.wav", labels, style).Select(e => e.Alias).ToArray();
            Assert.Equal(new[] { "か", "- か", "さ", "ん" }, Aliases(BankStyle.JapaneseCv));
            Assert.Equal(new[] { "- か", "a さ", "a ん" }, Aliases(BankStyle.JapaneseVcv));
            Assert.Equal(new[] { "か", "- か", "さ", "a s", "ん" }, Aliases(BankStyle.JapaneseCvvc));
        }

        [Fact]
        public void EnglishTakesGiveCPlusVAliases() {
            string[] Aliases(string name) => OtoGenerator.Generate("x.wav",
                TakeLabeler.LabelEnglish(FakeKa(), name).Phonemes, BankStyle.EnglishCPlusV)
                .Select(e => e.Alias).ToArray();
            Assert.Equal(new[] { "- k", "k", "ax", "ax -" }, Aliases("k_ax"));
            Assert.Equal(new[] { "- ay", "ay", "ay-", "ay -" }, Aliases("ay"));
        }

        [Fact]
        public void EnglishVowelToConsonant() {
            var labels = LabFile.Parse(new[] { "0.1 0.2 b", "0.2 0.5 ax", "0.5 0.65 b" });
            var entries = OtoGenerator.Generate("x.wav", labels, BankStyle.EnglishCPlusV);
            Assert.Equal(new[] { "- b", "b", "ax", "ax b", "b -" }, entries.Select(e => e.Alias));
            Assert.True(entries.All(e => e.Offset >= 0 && e.Cutoff < 0 && e.Overlap <= e.Preutter
                && e.Consonant <= -e.Cutoff + 0.001));
        }

        [Fact]
        public void OtoTimingFollowsLabels() {
            var labels = LabFile.Parse(new[] { "0.1 0.2 k", "0.2 0.5 a" });
            var ka = OtoGenerator.Generate("x.wav", labels, BankStyle.JapaneseCv)[0];
            Assert.Equal(90, ka.Offset, 3);
            Assert.Equal(110, ka.Preutter, 3);
            Assert.Equal(-390, ka.Cutoff, 3);
            Assert.True(ka.Overlap < ka.Preutter && ka.Preutter < ka.Consonant);
        }

        [Fact]
        public void KeepsFreeTextOutOfOfficialFields() {
            var text = VoicebankWriter.CharacterTxt(new VoicebankAppearance {
                Name = "Test", AdditionalInfo = "Age: 16\nVoice type: soft",
            });
            Assert.Equal("name=Test\r\nAge: 16\r\n- Voice type: soft\r\n", text);
        }

        [Fact]
        public void ReclistCanNotEscapeItsFolder() {
            var lines = Reclist.Parse("# note\nか ka sound\n../../x\nか\n");
            Assert.Equal(new[] { "か", "x" }, lines.Select(l => l.FileName));
        }

        [Fact]
        public void StretchKeepsPitch() {
            var longer = VowelStretcher.Stretch(FakeKa(), 350, 750, 2);
            Assert.InRange(longer.DurationMs, 1399, 1401);
            var part = longer.Slice(500, 1000).Samples;
            int crossings = part.Skip(1).Where((s, i) => s >= 0 && part[i] < 0).Count();
            Assert.InRange(crossings, 107, 113); // 220 Hz for half a second
        }

        [Fact]
        public void BuildsABankWithAVoiceColor() {
            var root = Directory.CreateTempSubdirectory().FullName;
            try {
                var wav = Path.Combine(root, "か.wav");
                FakeKa().Save(wav);
                var bank = Path.Combine(root, "bank");
                var appearance = new VoicebankAppearance { Name = "Test" };
                var source = new BankSource(wav, TakeLabeler.Label(FakeKa(), "か"));
                BankBuilder.AddColor(bank, new[] { source }, BankStyle.JapaneseCv, appearance);
                BankBuilder.AddColor(bank, new[] { source }, BankStyle.JapaneseCv, appearance,
                    new VoiceColor("low", "_L"));
                Assert.Contains("か.wav=か,", File.ReadAllText(Path.Combine(bank, "oto.ini")));
                Assert.Contains("か.wav=か_L,", File.ReadAllText(Path.Combine(bank, "low", "oto.ini")));
                Assert.Contains("color: \"low\"", File.ReadAllText(Path.Combine(bank, "character.yaml")));
            } finally {
                Directory.Delete(root, true);
            }
        }
    }
}

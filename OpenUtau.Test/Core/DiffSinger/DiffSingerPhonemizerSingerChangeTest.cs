using System;
using System.IO;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core {
    public class DiffSingerPhonemizerSingerChangeTest : IDisposable {
        readonly string tempDir = Directory.CreateTempSubdirectory("openutau-ds-").FullName;

        public void Dispose() => Directory.Delete(tempDir, true);

        class FolderSinger : USinger {
            readonly string location;
            public FolderSinger(string location) => this.location = location;
            public override string Location => location;
        }

        USinger CreateSinger(string name, int hiddenSize) {
            var location = Path.Combine(tempDir, name);
            var dsdur = Directory.CreateDirectory(Path.Combine(location, "dsdur")).FullName;
            File.WriteAllText(Path.Combine(dsdur, "dsconfig.yaml"),
                $"phonemes: phonemes.txt\nhidden_size: {hiddenSize}\nspeakers: [{name}]\n");
            File.WriteAllText(Path.Combine(dsdur, "phonemes.txt"), "SP\n");
            File.WriteAllText(Path.Combine(dsdur, "dsdict.yaml"), "entries: []\n");
            File.WriteAllBytes(Path.Combine(dsdur, name + ".emb"), new byte[hiddenSize * sizeof(float)]);
            return new FolderSinger(location);
        }

        [Fact]
        public void SpeakerEmbedsFollowTheCurrentSinger() {
            var phonemizer = new DiffSingerPhonemizer();
            var first = CreateSinger("first", 2);
            var second = CreateSinger("second", 3);

            // There are no ONNX models, so SetSinger fails after the config is read.
            Assert.ThrowsAny<Exception>(() => phonemizer.SetSinger(first));
            var firstEmbed = phonemizer.getSpeakerEmbedManager()
                .PhraseSpeakerEmbedByPhone(new[] { "first" });
            Assert.Equal(new[] { 1, 1, 2 }, firstEmbed.Dimensions.ToArray());

            Assert.ThrowsAny<Exception>(() => phonemizer.SetSinger(second));
            var secondEmbed = phonemizer.getSpeakerEmbedManager()
                .PhraseSpeakerEmbedByPhone(new[] { "second" });
            Assert.Equal(new[] { 1, 1, 3 }, secondEmbed.Dimensions.ToArray());
        }
    }
}

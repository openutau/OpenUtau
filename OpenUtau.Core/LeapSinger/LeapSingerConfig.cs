using System;

namespace OpenUtau.Core.LeapSinger {
    [Serializable]
    public class LeapSingerConfig {
        public string acoustic = "leapsinger/acoustic.onnx";
        public string phonemes = "leapsinger/phonemes.json";
        public string speaker_json = "leapsinger/speakers.json";
        public string speaker_id = "0";
        public string vocoder = "dsvocoder";
        public int sample_rate = 44100;
        public int hop_size = 256;
        public int num_mel_bins = 128;
        public string mel_base = "e";

        public double FrameMs() {
            return 1000.0 * hop_size / sample_rate;
        }
    }

    [Serializable]
    public class LeapSingerVocoderConfig {
        public string name = "nhvsing";
        public string model = "vocoder.onnx";
        public int sample_rate = 44100;
        public int hop_size = 256;
        public int num_mel_bins = 128;
        public string mel_base = "e";

        public double FrameMs() {
            return 1000.0 * hop_size / sample_rate;
        }
    }
}

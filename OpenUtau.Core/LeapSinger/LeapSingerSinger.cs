using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using K4os.Hash.xxHash;
using Microsoft.ML.OnnxRuntime;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.LeapSinger {
    public class LeapSingerSinger : USinger {
        public override string Id => voicebank.Id;
        public override string Name => voicebank.Name;
        public override Dictionary<string, string> LocalizedNames => voicebank.LocalizedNames;
        public override IList<string> SearchTerms => voicebank.SearchTerms;
        public override USingerType SingerType => USingerType.LeapSinger;
        public override string BasePath => voicebank.BasePath;
        public override string Author => voicebank.Author;
        public override string Voice => voicebank.Voice;
        public override string Location => Path.GetDirectoryName(voicebank.File);
        public override string Web => voicebank.Web;
        public override string Version => voicebank.Version;
        public override string OtherInfo => voicebank.OtherInfo;
        public override IList<string> Errors => errors;
        public override string Avatar => voicebank.Image == null ? null : Path.Combine(Location, voicebank.Image);
        public override byte[] AvatarData => avatarData;
        public override string Portrait => voicebank.Portrait == null ? null : Path.Combine(Location, voicebank.Portrait);
        public override float PortraitOpacity => voicebank.PortraitOpacity;
        public override int PortraitHeight => voicebank.PortraitHeight;
        public override string Sample => voicebank.Sample == null ? null : Path.Combine(Location, voicebank.Sample);
        public override string DefaultPhonemizer => string.IsNullOrEmpty(voicebank.DefaultPhonemizer)
            ? typeof(LeapSingerJapanesePhonemizer).FullName
            : voicebank.DefaultPhonemizer;
        public override Encoding TextFileEncoding => voicebank.TextFileEncoding;
        public override IList<USubbank> Subbanks => subbanks;
        public override IList<UOto> Otos => otos;

        readonly Voicebank voicebank;
        readonly List<string> errors = new List<string>();
        readonly List<USubbank> subbanks = new List<USubbank>();
        readonly List<UOto> otos = new List<UOto>();
        readonly Dictionary<string, UOto> otoMap = new Dictionary<string, UOto>();

        byte[] avatarData;
        Dictionary<string, int> phonemeTokens = new Dictionary<string, int>();
        float[] speakerEmbed;

        public LeapSingerConfig Config { get; private set; } = new LeapSingerConfig();
        public LeapSingerVocoderConfig VocoderConfig { get; private set; } = new LeapSingerVocoderConfig();
        public string VocoderModelPath { get; private set; } = string.Empty;
        public ulong AcousticHash { get; private set; }
        public ulong VocoderHash { get; private set; }
        public readonly object SessionLock = new object();

        InferenceSession acousticSession;
        InferenceSession vocoderSession;

        public LeapSingerSinger(Voicebank voicebank) {
            this.voicebank = voicebank;
            LoadData();
            found = true;
            loaded = true;
        }

        public override void EnsureLoaded() {
            if (!Loaded) {
                Reload();
            }
        }

        public override void Reload() {
            if (!Found) {
                return;
            }
            FreeMemory();
            voicebank.Reload();
            LoadData();
            loaded = true;
        }

        void LoadData() {
            errors.Clear();
            subbanks.Clear();
            otos.Clear();
            otoMap.Clear();
            phonemeTokens.Clear();
            speakerEmbed = null;

            if (Avatar != null && File.Exists(Avatar)) {
                try {
                    avatarData = File.ReadAllBytes(Avatar);
                } catch (Exception e) {
                    avatarData = null;
                    Log.Error(e, $"Failed to load avatar data for {Name}.");
                }
            } else {
                avatarData = null;
            }

            subbanks.AddRange(voicebank.Subbanks.Select(s => new USubbank(s)));

            string configPath = Path.Combine(Location, "leapsinger.yaml");
            if (File.Exists(configPath)) {
                try {
                    Config = Core.Yaml.DefaultDeserializer.Deserialize<LeapSingerConfig>(
                        File.ReadAllText(configPath, Encoding.UTF8)) ?? new LeapSingerConfig();
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load leapsinger.yaml for {Name} from {configPath}");
                    errors.Add($"Failed to load leapsinger.yaml: {e.Message}");
                    Config = new LeapSingerConfig();
                }
            } else {
                Log.Error($"leapsinger.yaml not found for {Name} at {configPath}");
                errors.Add($"leapsinger.yaml not found at {configPath}");
                Config = new LeapSingerConfig();
            }

            string phonemesPath = Path.Combine(Location, Config.phonemes);
            if (File.Exists(phonemesPath)) {
                try {
                    phonemeTokens = LoadPhonemes(phonemesPath);
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load phonemes for {Name} from {phonemesPath}");
                    errors.Add($"Failed to load phonemes: {e.Message}");
                }
            } else {
                Log.Error($"Phonemes file not found for {Name} at {phonemesPath}");
                errors.Add($"Phonemes file not found at {phonemesPath}");
            }

            foreach (var ph in phonemeTokens.Keys) {
                var uOto = UOto.OfDummy(ph);
                if (!otoMap.ContainsKey(uOto.Alias)) {
                    otos.Add(uOto);
                    otoMap.Add(uOto.Alias, uOto);
                }
            }

            LoadVocoderConfig();
        }

        static Dictionary<string, int> LoadPhonemes(string path) {
            var result = new Dictionary<string, int>();
            string text = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || text.StartsWith("{")) {
                using var doc = JsonDocument.Parse(text);
                foreach (var prop in doc.RootElement.EnumerateObject()) {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int id)) {
                        result[prop.Name] = id;
                    }
                }
            } else {
                int idx = 0;
                foreach (var raw in text.Split('\n')) {
                    string line = raw.Trim();
                    if (line.Length == 0) continue;
                    var parts = line.Split('\t', ' ');
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int parsed)) {
                        result[parts[0]] = parsed;
                    } else {
                        result[parts[0]] = idx;
                    }
                    idx++;
                }
            }
            return result;
        }

        void LoadVocoderConfig() {
            string vocSetting = string.IsNullOrEmpty(Config.vocoder) ? "dsvocoder" : Config.vocoder;
            string vocYamlPath = Path.Combine(Location, vocSetting);
            if (Directory.Exists(vocYamlPath)) {
                vocYamlPath = Path.Combine(vocYamlPath, "vocoder.yaml");
            } else if (!File.Exists(vocYamlPath)) {
                string fallback = Path.Combine(Location, "dsvocoder", "vocoder.yaml");
                if (File.Exists(fallback)) {
                    vocYamlPath = fallback;
                }
            }

            if (File.Exists(vocYamlPath)) {
                try {
                    VocoderConfig = Core.Yaml.DefaultDeserializer.Deserialize<LeapSingerVocoderConfig>(
                        File.ReadAllText(vocYamlPath, Encoding.UTF8)) ?? new LeapSingerVocoderConfig();
                    VocoderModelPath = Path.Combine(Path.GetDirectoryName(vocYamlPath), VocoderConfig.model);
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load vocoder.yaml for {Name} from {vocYamlPath}");
                    errors.Add($"Failed to load vocoder.yaml: {e.Message}");
                    VocoderConfig = new LeapSingerVocoderConfig();
                    VocoderModelPath = Path.Combine(Location, "dsvocoder", "vocoder.onnx");
                }
            } else {
                VocoderConfig = new LeapSingerVocoderConfig {
                    sample_rate = Config.sample_rate,
                    hop_size = Config.hop_size,
                    num_mel_bins = Config.num_mel_bins,
                    mel_base = Config.mel_base,
                };
                VocoderModelPath = Path.Combine(Location, "dsvocoder", "vocoder.onnx");
            }
        }

        public bool HasPhoneme(string phoneme) {
            return phoneme != null && phonemeTokens.ContainsKey(phoneme);
        }

        public int PhonemeTokenize(string phoneme) {
            if (phonemeTokens.Count == 0) {
                throw new Exception($"Phoneme vocabulary is not loaded for LeapSinger \"{Name}\". Check leapsinger.yaml and {Config.phonemes}.");
            }
            if (!string.IsNullOrEmpty(phoneme) && phonemeTokens.TryGetValue(phoneme, out int token)) {
                return token;
            }
            string[] fallbacks = phoneme switch {
                "SP" or "sil" or "R" or "" => new[] { "pau" },
                "AP" => new[] { "br", "pau" },
                "br" => new[] { "AP", "pau" },
                "vf" => new[] { "GlottalStop", "cl", "pau" },
                _ => null,
            };
            if (fallbacks != null) {
                foreach (var fb in fallbacks) {
                    if (phonemeTokens.TryGetValue(fb, out token)) {
                        return token;
                    }
                }
            }
            Log.Warning($"LeapSinger \"{Name}\": unknown phoneme \"{phoneme}\", falling back to silence.");
            return phonemeTokens.TryGetValue("pau", out int pauId) ? pauId : 0;
        }

        public float[] GetSpeakerEmbed() {
            if (speakerEmbed != null) {
                return speakerEmbed;
            }
            if (string.IsNullOrEmpty(Config.speaker_json)) {
                return null;
            }
            string spkPath = Path.Combine(Location, Config.speaker_json);
            if (!File.Exists(spkPath)) {
                return null;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(spkPath, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("speakers", out var speakersElem) || speakersElem.ValueKind != JsonValueKind.Object) {
                return null;
            }
            JsonElement target = default;
            bool foundSpk = false;
            if (!string.IsNullOrEmpty(Config.speaker_id) && speakersElem.TryGetProperty(Config.speaker_id, out target)) {
                foundSpk = true;
            } else {
                foreach (var prop in speakersElem.EnumerateObject()) {
                    target = prop.Value;
                    foundSpk = true;
                    break;
                }
            }
            if (!foundSpk || target.ValueKind != JsonValueKind.Array) {
                return null;
            }
            var vec = new List<float>();
            foreach (var v in target.EnumerateArray()) {
                vec.Add(v.GetSingle());
            }
            speakerEmbed = vec.ToArray();
            return speakerEmbed;
        }

        public InferenceSession GetAcousticSession() {
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if (acousticSession == null) {
                    string acousticPath = Path.Combine(Location, Config.acoustic);
                    if (!File.Exists(acousticPath)) {
                        throw new FileNotFoundException($"LeapSinger acoustic model not found: {acousticPath}");
                    }
                    byte[] bytes = File.ReadAllBytes(acousticPath);
                    AcousticHash = XXH64.DigestOf(bytes);
                    acousticSession = Onnx.getInferenceSession(bytes, OnnxRunnerChoice.Default);
                }
                return acousticSession;
            }
        }

        public InferenceSession GetVocoderSession() {
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if (vocoderSession == null) {
                    if (!File.Exists(VocoderModelPath)) {
                        throw new FileNotFoundException($"LeapSinger vocoder model not found: {VocoderModelPath}");
                    }
                    byte[] bytes = File.ReadAllBytes(VocoderModelPath);
                    VocoderHash = XXH64.DigestOf(bytes);
                    vocoderSession = Onnx.getInferenceSession(bytes, OnnxRunnerChoice.Default);
                }
                return vocoderSession;
            }
        }

        public override bool TryGetOto(string phoneme, out UOto oto) {
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override bool TryGetMappedOto(string phoneme, int tone, out UOto oto) {
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto) {
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) {
            string filter = text?.ToLowerInvariant().Replace(" ", "") ?? string.Empty;
            bool all = string.IsNullOrEmpty(filter);
            return phonemeTokens.Keys
                .Where(k => all || k.ToLowerInvariant().Contains(filter))
                .ToDictionary(k => k, k => UOto.OfDummy(k));
        }

        public override byte[] LoadPortrait() {
            return string.IsNullOrEmpty(Portrait) || !File.Exists(Portrait)
                ? null
                : File.ReadAllBytes(Portrait);
        }

        public override void FreeMemory() {
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                acousticSession?.Dispose();
                acousticSession = null;
                vocoderSession?.Dispose();
                vocoderSession = null;
            }
        }
    }
}

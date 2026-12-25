using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenUtau.Core.VoiceCreator {
    /// <summary>One voice color, e.g. "low", recorded into its own subfolder.</summary>
    public record VoiceColor(string Name, string Suffix);

    /// <summary>Everything set in "manage appearance". Image and sample paths are relative to the bank.</summary>
    public class VoicebankAppearance {
        public string Name = string.Empty;
        public string Author = string.Empty;
        public string VoiceProvider = string.Empty;
        public string Web = string.Empty;
        public string Icon = string.Empty;
        public string Portrait = string.Empty;
        public double PortraitOpacity = 0.67;
        public string Sample = string.Empty;
        public string Phonemizer = string.Empty;
        public string Encoding = "utf-8";
        public string AdditionalInfo = string.Empty;
        public List<VoiceColor> Colors = new List<VoiceColor>();
    }

    public static class VoicebankWriter {
        static readonly string[] reservedKeys = {
            "name", "名前", "image", "author", "created by", "cv", "sample", "web", "version",
        };

        public static string CharacterTxt(VoicebankAppearance a) {
            var lines = new List<string>();
            foreach (var raw in a.AdditionalInfo.Split('\n')) {
                var line = raw.Trim();
                var key = line.Split('=', ':', '：')[0].ToLowerInvariant();
                // Keep free text from being read back as one of the official fields.
                bool clash = key.Length < line.Length &&
                    (reservedKeys.Contains(key) || key.StartsWith("voice"));
                lines.Add(clash ? "- " + line : line);
            }
            var result = new StringBuilder();
            void Field(string key, string value) {
                value = OneLine(value);
                if (value.Length > 0) {
                    result.Append(key).Append('=').Append(value).Append("\r\n");
                }
            }
            Field("name", a.Name);
            Field("image", a.Icon);
            Field("author", a.Author);
            Field("voice", a.VoiceProvider);
            Field("web", a.Web);
            Field("sample", a.Sample);
            foreach (var line in lines.Where(l => l.Length > 0)) {
                result.Append(line).Append("\r\n");
            }
            return result.ToString();
        }

        public static string CharacterYaml(VoicebankAppearance a) {
            var result = new StringBuilder();
            void Field(string key, string value, string indent = "") {
                if (value.Length > 0) {
                    result.Append(indent).Append(key).Append(": ").Append(Quote(value)).Append('\n');
                }
            }
            Field("name", a.Name);
            Field("singer_type", "utau");
            Field("text_file_encoding", a.Encoding);
            Field("image", a.Icon);
            Field("portrait", a.Portrait);
            result.Append("portrait_opacity: ")
                .Append(Math.Clamp(a.PortraitOpacity, 0, 1).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                .Append('\n');
            Field("author", a.Author);
            Field("voice", a.VoiceProvider);
            Field("web", a.Web);
            Field("sample", a.Sample);
            Field("default_phonemizer", a.Phonemizer);
            if (a.Colors.Count > 0) {
                result.Append("subbanks:\n");
                // The main bank has no color and no suffix.
                foreach (var color in a.Colors.Prepend(new VoiceColor("", ""))) {
                    result.Append("- color: ").Append(Quote(color.Name)).Append('\n');
                    result.Append("  suffix: ").Append(Quote(color.Suffix)).Append('\n');
                    result.Append("  tone_ranges:\n  - C1-B7\n");
                }
            }
            return result.ToString();
        }

        /// <summary>Writes character.txt and character.yaml, keeping a .bak of files it replaces.</summary>
        public static void Write(string folder, VoicebankAppearance a) {
            System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var encoding = a.Encoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                ? new UTF8Encoding(false)
                : System.Text.Encoding.GetEncoding(a.Encoding);
            Directory.CreateDirectory(folder);
            void Save(string file, string content, System.Text.Encoding enc) {
                var path = Path.Combine(folder, file);
                if (File.Exists(path)) {
                    File.Copy(path, path + ".bak", true);
                }
                File.WriteAllText(path, content, enc);
            }
            Save("character.txt", CharacterTxt(a), encoding);
            Save("character.yaml", CharacterYaml(a), new UTF8Encoding(false));
        }

        static string OneLine(string value) => value.Replace("\r", " ").Replace("\n", " ").Trim();

        static string Quote(string value) =>
            "\"" + OneLine(value).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}

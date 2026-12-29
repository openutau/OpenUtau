using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenUtau.Classic {
    /// <summary>
    /// Finds the image of a singer declared in the voicebank folder:
    /// "image: &lt;file&gt;" in character.yaml and/or "image=&lt;file&gt;" in character.txt.
    /// character.yaml wins when its image exists; otherwise character.txt is used.
    /// Paths are relative to the voicebank folder.
    /// </summary>
    public static class SingerImageResolver {
        static readonly Regex YamlImageLine = new Regex(
            @"^\s*(?:\uFEFF)?[""']?image[""']?\s*:\s*(?<value>.*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico" };

        /// <summary>Returns the full path of the singer image, or null when none is declared or found.</summary>
        public static string? Resolve(string? voicebankDir) {
            if (string.IsNullOrEmpty(voicebankDir) || !Directory.Exists(voicebankDir)) {
                return null;
            }
            try {
                string? yamlFile = FindFile(voicebankDir, VoicebankLoader.kCharYaml);
                string? txtFile = FindFile(voicebankDir, VoicebankLoader.kCharTxt);

                if (yamlFile != null) {
                    string? yamlImage = ReadYamlImage(yamlFile);
                    string? path = FindImage(voicebankDir, yamlImage);
                    if (path != null) {
                        return path;
                    }
                }
                if (txtFile != null) {
                    foreach (var txtImage in ReadTxtImages(txtFile)) {
                        string? path = FindImage(voicebankDir, txtImage);
                        if (path != null) {
                            return path;
                        }
                    }
                }
            } catch (Exception) {
                // A broken or unreadable config must never break the singer list.
            }
            return null;
        }

        /// <summary>Reads the raw "image" value of character.yaml (null when absent).</summary>
        public static string? ReadYamlImage(string yamlFile) {
            string text = DecodeText(File.ReadAllBytes(yamlFile), null);
            foreach (var rawLine in text.Split('\n')) {
                string line = rawLine.TrimEnd('\r');
                if (line.TrimStart().StartsWith("#")) {
                    continue;
                }
                var m = YamlImageLine.Match(line);
                if (!m.Success) {
                    continue;
                }
                string value = CleanValue(m.Groups["value"].Value, yamlComment: true);
                if (value.Length > 0 && !value.Equals("null", StringComparison.OrdinalIgnoreCase) && value != "~") {
                    return value;
                }
            }
            return null;
        }

        /// <summary>
        /// Reads the "image" values of character.txt. The file is decoded as UTF-8 when it is valid
        /// UTF-8 (with or without BOM) and as Shift-JIS otherwise; both results are returned when they differ,
        /// so a Japanese file name is found whichever encoding was used.
        /// </summary>
        public static List<string> ReadTxtImages(string txtFile) {
            var result = new List<string>();
            byte[] bytes = File.ReadAllBytes(txtFile);
            foreach (var text in DecodeCandidates(bytes)) {
                string? value = ParseTxtImage(text);
                if (value != null && !result.Contains(value)) {
                    result.Add(value);
                }
            }
            return result;
        }

        static string? ParseTxtImage(string text) {
            foreach (var rawLine in text.Split('\n')) {
                string line = rawLine.Trim().TrimStart('\uFEFF').Trim();
                int sep = line.IndexOfAny(new[] { '=', ':', '：' });
                if (sep <= 0) {
                    continue;
                }
                string key = line.Substring(0, sep).Trim().Trim('"', '\'').Trim();
                if (!key.Equals("image", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                string value = CleanValue(line.Substring(sep + 1), yamlComment: false);
                if (value.Length > 0) {
                    return value;
                }
            }
            return null;
        }

        static string CleanValue(string value, bool yamlComment) {
            value = value.Trim();
            if (value.Length >= 2 && ((value[0] == '"' && value[value.Length - 1] == '"') ||
                                      (value[0] == '\'' && value[value.Length - 1] == '\''))) {
                return value.Substring(1, value.Length - 2).Trim();
            }
            if (yamlComment) {
                int hash = value.IndexOf(" #");
                if (hash >= 0) {
                    value = value.Substring(0, hash);
                }
            }
            return value.Trim().Trim('"', '\'').Trim();
        }

        static IEnumerable<string> DecodeCandidates(byte[] bytes) {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) {
                yield return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                yield break;
            }
            if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF))) {
                yield return (bytes[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(bytes, 2, bytes.Length - 2);
                yield break;
            }
            string? utf8 = null;
            try {
                utf8 = new UTF8Encoding(false, true).GetString(bytes);
            } catch (DecoderFallbackException) {
            }
            if (utf8 != null) {
                yield return utf8;
            }
            string? sjis = null;
            try {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                sjis = Encoding.GetEncoding(932).GetString(bytes);
            } catch (Exception) {
            }
            if (sjis != null && sjis != utf8) {
                yield return sjis;
            }
        }

        static string DecodeText(byte[] bytes, string? _) {
            return DecodeCandidates(bytes).FirstOrDefault() ?? Encoding.UTF8.GetString(bytes);
        }

        /// <summary>Resolves an image name relative to the voicebank folder, matching case-insensitively.</summary>
        static string? FindImage(string dir, string? image) {
            if (string.IsNullOrWhiteSpace(image)) {
                return null;
            }
            try {
                string relative = image.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                string full = Path.IsPathRooted(relative) ? relative : Path.Combine(dir, relative);
                full = Path.GetFullPath(full);
                if (!File.Exists(full)) {
                    string? parent = Path.GetDirectoryName(full);
                    if (parent == null || !Directory.Exists(parent)) {
                        return null;
                    }
                    string name = Path.GetFileName(full);
                    full = Directory.EnumerateFiles(parent)
                        .FirstOrDefault(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
                    if (full.Length == 0) {
                        return null;
                    }
                }
                return IsImageFile(full) ? full : null;
            } catch (Exception) {
                return null;
            }
        }

        /// <summary>Checks the extension and the first bytes, so a missing or broken image falls back to the other file.</summary>
        static bool IsImageFile(string path) {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (!ImageExtensions.Contains(ext)) {
                return false;
            }
            try {
                byte[] h = new byte[12];
                int n;
                using (var s = File.OpenRead(path)) {
                    n = s.Read(h, 0, h.Length);
                }
                if (n < 4) {
                    return false;
                }
                if (h[0] == 0x89 && h[1] == 'P' && h[2] == 'N' && h[3] == 'G') return true;
                if (h[0] == 0xFF && h[1] == 0xD8) return true; // jpeg
                if (h[0] == 'B' && h[1] == 'M') return true; // bmp
                if (h[0] == 'G' && h[1] == 'I' && h[2] == 'F') return true;
                if (h[0] == 0 && h[1] == 0 && (h[2] == 1 || h[2] == 2) && h[3] == 0) return true; // ico/cur
                if (n >= 12 && h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F' &&
                    h[8] == 'W' && h[9] == 'E' && h[10] == 'B' && h[11] == 'P') return true;
                return false;
            } catch (Exception) {
                return false;
            }
        }

        static string? FindFile(string dir, string name) {
            string direct = Path.Combine(dir, name);
            if (File.Exists(direct)) {
                return direct;
            }
            return Directory.EnumerateFiles(dir)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
        }
    }
}

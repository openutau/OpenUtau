using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenUtau.Core.VoiceCreator {
    public record ReclistLine(string FileName, string Comment);

    /// <summary>OREMO style reclists: one recording per line, optionally followed by a comment.</summary>
    public static class Reclist {
        /// <summary>UTF-8 if the bytes are valid UTF-8, otherwise Shift-JIS, as old reclists are.</summary>
        public static List<ReclistLine> Load(string path) {
            var bytes = File.ReadAllBytes(path);
            string text;
            try {
                text = new UTF8Encoding(false, true).GetString(bytes);
            } catch (DecoderFallbackException) {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                text = Encoding.GetEncoding("shift_jis").GetString(bytes);
            }
            return Parse(text);
        }

        public static List<ReclistLine> Parse(string text) {
            var invalid = new HashSet<char>("\\/:*?\"<>|");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<ReclistLine>();
            foreach (var raw in text.TrimStart('\uFEFF').Split('\n')) {
                var parts = raw.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || parts[0].StartsWith('#')) {
                    continue;
                }
                // Names become file names, so strip anything that could leave the folder.
                var name = new string(parts[0].Where(c => !invalid.Contains(c) && !char.IsControl(c)).ToArray())
                    .Trim('.');
                if (name.Length > 0 && seen.Add(name)) {
                    result.Add(new ReclistLine(name, parts.Length > 1 ? parts[1].Trim() : string.Empty));
                }
            }
            return result;
        }
    }
}

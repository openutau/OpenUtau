using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenUtau.Core.VoiceCreator {
    /// <param name="Phonemes">From a .lab file or <see cref="TakeLabeler"/>.</param>
    public record BankSource(string WavPath, IReadOnlyList<Phoneme> Phonemes);

    /// <summary>Turns labeled audio, recorded or cut from songs and speech, into a voicebank folder.</summary>
    public static class BankBuilder {
        /// <summary>
        /// Writes the wavs and oto.ini of one voice color. The main color goes in the bank folder,
        /// others in a subfolder named after them. Source files are never changed.
        /// </summary>
        public static List<OtoEntry> AddColor(string bankFolder, IEnumerable<BankSource> sources,
            BankStyle style, VoicebankAppearance appearance, VoiceColor? color = null,
            CleanupOptions? cleanup = null) {
            var folder = color == null ? bankFolder : Path.Combine(bankFolder, SafeName(color.Name));
            Directory.CreateDirectory(folder);
            var used = new Dictionary<string, int>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<OtoEntry>();
            foreach (var source in sources) {
                var stem = SafeName(Path.GetFileNameWithoutExtension(source.WavPath));
                var file = stem + ".wav";
                for (int i = 2; !names.Add(file); i++) {
                    file = $"{stem}_{i}.wav";
                }
                var target = Path.Combine(folder, file);
                if (Path.GetFullPath(target) == Path.GetFullPath(source.WavPath)) {
                    throw new ArgumentException("Choose a bank folder other than the source folder.");
                }
                var audio = WavAudio.Load(source.WavPath);
                if (cleanup != null) {
                    audio = AudioCleanup.Process(audio, cleanup);
                }
                audio.Save(target);
                entries.AddRange(OtoGenerator.Generate(file, source.Phonemes, style, used, color?.Suffix ?? ""));
            }
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var encoding = appearance.Encoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                ? new UTF8Encoding(false)
                : Encoding.GetEncoding(appearance.Encoding);
            var oto = Path.Combine(folder, "oto.ini");
            if (File.Exists(oto)) {
                File.Copy(oto, oto + ".bak", true);
            }
            File.WriteAllText(oto, OtoGenerator.ToIni(entries), encoding);
            if (color != null && !appearance.Colors.Contains(color)) {
                appearance.Colors.Add(color);
            }
            VoicebankWriter.Write(bankFolder, appearance);
            return entries;
        }

        static string SafeName(string name) {
            var safe = new string(name.Where(c => !"\\/:*?\"<>|=,".Contains(c) && !char.IsControl(c)).ToArray())
                .Trim(' ', '.');
            return safe.Length > 0 ? safe : throw new ArgumentException($"Not a usable name: \"{name}\"");
        }
    }
}

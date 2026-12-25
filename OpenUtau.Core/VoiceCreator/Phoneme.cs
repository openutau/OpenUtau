using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace OpenUtau.Core.VoiceCreator {
    public record Phoneme(string Symbol, double StartMs, double EndMs) {
        public double LengthMs => EndMs - StartMs;
    }

    public static class LabFile {
        /// <summary>
        /// Reads "start end symbol" lines. Integer times are HTS units of 100 ns,
        /// times with a decimal point are seconds (Audacity label export).
        /// </summary>
        public static List<Phoneme> Parse(IEnumerable<string> lines) {
            var rows = lines
                .Select(line => line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length == 3)
                .ToList();
            bool seconds = rows.Any(r => r[0].Contains('.') || r[1].Contains('.'));
            double scale = seconds ? 1000.0 : 1.0 / 10000.0;
            var result = new List<Phoneme>();
            foreach (var row in rows) {
                if (!double.TryParse(row[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start) ||
                    !double.TryParse(row[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var end)) {
                    throw new FormatException($"Bad label line: {string.Join(" ", row)}");
                }
                if (end > start) {
                    result.Add(new Phoneme(row[2].Trim(), start * scale, end * scale));
                }
            }
            return result.OrderBy(p => p.StartMs).ToList();
        }

        public static List<Phoneme> Load(string path) => Parse(File.ReadLines(path));
    }
}

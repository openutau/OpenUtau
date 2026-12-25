using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Core.VoiceCreator {
    /// <summary>
    /// Splits audio that has no .lab file into "c" (consonant), "v" (vowel) and "sil" parts.
    /// It tells them apart by loudness and periodicity, so it can not name the sounds,
    /// and voiced consonants such as m, n and r usually count as part of a vowel.
    /// </summary>
    public static class Segmenter {
        public const string Consonant = "c";
        public const string Vowel = "v";
        public const string Silence = "sil";

        const double HopMs = 5;
        const double WindowMs = 30;

        public static List<Phoneme> Segment(WavAudio audio) {
            int count = (int)Math.Ceiling(audio.DurationMs / HopMs);
            var db = new double[count];
            var periodic = new double[count];
            int window = audio.MsToSample(WindowMs);
            if (window == 0 || count == 0) {
                return new List<Phoneme>();
            }
            for (int f = 0; f < count; f++) {
                int center = audio.MsToSample(f * HopMs + HopMs / 2);
                int start = Math.Clamp(center - window / 2, 0, Math.Max(0, audio.Samples.Length - window));
                var frame = audio.Samples.AsSpan(start, Math.Min(window, audio.Samples.Length - start));
                double sum = 0;
                foreach (var s in frame) {
                    sum += s * s;
                }
                db[f] = 10 * Math.Log10(sum / Math.Max(1, frame.Length) + 1e-12);
                periodic[f] = Periodicity(frame, audio.SampleRate);
            }
            double max = db.Max();
            if (max < -60) {
                return new List<Phoneme> { new Phoneme(Silence, 0, audio.DurationMs) };
            }
            double floor = db.OrderBy(x => x).ElementAt(count / 20);
            // At least 45 dB below the peak, or a little above the room noise if that is higher.
            double silence = Math.Min(Math.Max(max - 45, floor + 8), max - 20);

            var kinds = new string[count];
            for (int f = 0; f < count; f++) {
                if (db[f] < silence) {
                    kinds[f] = Silence;
                } else {
                    kinds[f] = periodic[f] > 0.6 && db[f] > max - 25 ? Vowel : Consonant;
                }
            }
            var runs = new List<(string kind, int start, int end)>();
            for (int f = 0; f < count; f++) {
                if (runs.Count > 0 && runs[^1].kind == kinds[f]) {
                    runs[^1] = (kinds[f], runs[^1].start, f + 1);
                } else {
                    runs.Add((kinds[f], f, f + 1));
                }
            }
            // Fold glitches shorter than 25 ms into a neighbor.
            for (int i = 0; i < runs.Count && runs.Count > 1;) {
                var run = runs[i];
                if ((run.end - run.start) * HopMs >= 25) {
                    i++;
                    continue;
                }
                if (i > 0) {
                    runs[i - 1] = (runs[i - 1].kind, runs[i - 1].start, run.end);
                } else {
                    runs[1] = (runs[1].kind, run.start, runs[1].end);
                }
                runs.RemoveAt(i);
                if (i > 0 && i < runs.Count && runs[i - 1].kind == runs[i].kind) {
                    runs[i - 1] = (runs[i].kind, runs[i - 1].start, runs[i].end);
                    runs.RemoveAt(i);
                }
            }
            return runs
                .Select(r => new Phoneme(r.kind, r.start * HopMs, Math.Min(r.end * HopMs, audio.DurationMs)))
                .ToList();
        }

        /// <summary>Highest normalized autocorrelation over pitches from 70 to 1100 Hz.</summary>
        static double Periodicity(ReadOnlySpan<float> frame, int sampleRate) {
            int minLag = sampleRate / 1100;
            int maxLag = Math.Min(sampleRate / 70, frame.Length / 2);
            double best = 0;
            for (int lag = Math.Max(2, minLag); lag <= maxLag; lag++) {
                double cross = 0, a = 0, b = 0;
                for (int i = 0; i + lag < frame.Length; i += 2) {
                    cross += frame[i] * frame[i + lag];
                    a += frame[i] * frame[i];
                    b += frame[i + lag] * frame[i + lag];
                }
                if (a > 0 && b > 0) {
                    best = Math.Max(best, cross / Math.Sqrt(a * b));
                }
            }
            return best;
        }
    }
}

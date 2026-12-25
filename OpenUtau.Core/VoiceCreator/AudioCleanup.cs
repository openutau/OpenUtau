using System;
using System.Linq;
using System.Numerics;

namespace OpenUtau.Core.VoiceCreator {
    public class CleanupOptions {
        public bool RemoveDcOffset = true;
        public bool ReduceNoise = true;
        /// <summary>How much of the estimated noise spectrum to subtract.</summary>
        public double NoiseStrength = 1.5;
        public bool Normalize = true;
        /// <summary>Peak level after normalizing, in dBFS.</summary>
        public double TargetPeakDb = -3;
    }

    /// <summary>Fixes noisy and quiet recordings.</summary>
    public static class AudioCleanup {
        const int FrameSize = 1024;
        const int Hop = FrameSize / 4;

        public static WavAudio Process(WavAudio audio, CleanupOptions options) {
            var samples = (float[])audio.Samples.Clone();
            if (samples.Length == 0) {
                return new WavAudio(samples, audio.SampleRate);
            }
            if (options.RemoveDcOffset) {
                float mean = (float)samples.Average(s => (double)s);
                for (int i = 0; i < samples.Length; i++) {
                    samples[i] -= mean;
                }
            }
            if (options.ReduceNoise && samples.Length >= FrameSize * 4) {
                samples = SpectralSubtract(samples, options.NoiseStrength);
            }
            if (options.Normalize) {
                float peak = samples.Max(s => Math.Abs(s));
                // Digital silence has nothing to amplify.
                if (peak > 1e-4f) {
                    float gain = (float)(Math.Pow(10, options.TargetPeakDb / 20) / peak);
                    for (int i = 0; i < samples.Length; i++) {
                        samples[i] *= gain;
                    }
                }
            }
            return new WavAudio(samples, audio.SampleRate);
        }

        /// <summary>
        /// Spectral subtraction. The noise spectrum is taken from the quietest frames,
        /// so the recording needs a short stretch of silence, as UTAU samples usually have.
        /// </summary>
        static float[] SpectralSubtract(float[] input, double strength) {
            var window = Enumerable.Range(0, FrameSize)
                .Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FrameSize))
                .ToArray();
            int pad = FrameSize - Hop;
            int count = (input.Length + pad) / Hop + 1;
            var spectra = new Complex[count][];
            var energy = new double[count];
            for (int f = 0; f < count; f++) {
                var frame = new Complex[FrameSize];
                for (int i = 0; i < FrameSize; i++) {
                    int p = f * Hop - pad + i;
                    double s = p >= 0 && p < input.Length ? input[p] : 0;
                    frame[i] = s * window[i];
                    energy[f] += s * s;
                }
                Fft(frame, false);
                spectra[f] = frame;
            }
            // Only frames fully inside the recording describe the room noise.
            var inside = Enumerable.Range(0, count)
                .Where(f => f * Hop - pad >= 0 && f * Hop - pad + FrameSize <= input.Length)
                .OrderBy(f => energy[f])
                .ToArray();
            var quiet = inside.Take(Math.Max(1, inside.Length / 10)).ToArray();
            var noise = new double[FrameSize];
            foreach (int f in quiet) {
                for (int k = 0; k < FrameSize; k++) {
                    noise[k] += spectra[f][k].Magnitude / quiet.Length;
                }
            }
            // If the quietest part is nearly as loud as the rest, there is no silence to learn from.
            double median = energy[inside[inside.Length / 2]];
            if (quiet.Average(f => energy[f]) > median * 0.5) {
                return input;
            }
            var output = new double[input.Length];
            var weight = new double[input.Length];
            for (int f = 0; f < count; f++) {
                var frame = spectra[f];
                for (int k = 0; k < FrameSize; k++) {
                    double magnitude = frame[k].Magnitude;
                    double gain = magnitude > 0 ? Math.Max(0.05, 1 - strength * noise[k] / magnitude) : 0;
                    frame[k] *= gain;
                }
                Fft(frame, true);
                for (int i = 0; i < FrameSize; i++) {
                    int p = f * Hop - pad + i;
                    if (p >= 0 && p < input.Length) {
                        output[p] += frame[i].Real * window[i];
                        weight[p] += window[i] * window[i];
                    }
                }
            }
            return output.Select((s, i) => (float)(weight[i] > 1e-9 ? s / weight[i] : 0)).ToArray();
        }

        static void Fft(Complex[] data, bool inverse) {
            int n = data.Length;
            for (int i = 1, j = 0; i < n; i++) {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) {
                    j ^= bit;
                }
                j ^= bit;
                if (i < j) {
                    (data[i], data[j]) = (data[j], data[i]);
                }
            }
            for (int len = 2; len <= n; len <<= 1) {
                double angle = 2 * Math.PI / len * (inverse ? 1 : -1);
                var step = new Complex(Math.Cos(angle), Math.Sin(angle));
                for (int i = 0; i < n; i += len) {
                    var w = Complex.One;
                    for (int j = 0; j < len / 2; j++) {
                        var u = data[i + j];
                        var v = data[i + j + len / 2] * w;
                        data[i + j] = u + v;
                        data[i + j + len / 2] = u - v;
                        w *= step;
                    }
                }
            }
            if (inverse) {
                for (int i = 0; i < n; i++) {
                    data[i] /= n;
                }
            }
        }
    }
}

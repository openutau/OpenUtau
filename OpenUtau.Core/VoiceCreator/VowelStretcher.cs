using System;

namespace OpenUtau.Core.VoiceCreator {
    /// <summary>Lengthens or shortens a part of a sample without changing its pitch (WSOLA).</summary>
    public static class VowelStretcher {
        public static WavAudio Stretch(WavAudio audio, double startMs, double endMs, double factor) {
            if (factor < 0.25 || factor > 8) {
                throw new ArgumentOutOfRangeException(nameof(factor), "Stretch factor must be from 0.25 to 8.");
            }
            int start = audio.MsToSample(startMs);
            int end = Math.Max(start, audio.MsToSample(endMs));
            int frame = audio.MsToSample(40);
            int hop = frame / 2;
            int search = audio.MsToSample(10);
            int length = end - start;
            if (hop == 0 || length < frame * 2) {
                return new WavAudio((float[])audio.Samples.Clone(), audio.SampleRate);
            }
            int target = (int)(length * factor);
            var source = audio.Samples.AsSpan(start, length);
            var middle = new float[target];
            source[..Math.Min(frame, target)].CopyTo(middle);
            int previous = 0;
            for (int outPos = hop; outPos < target; outPos += hop) {
                // Pick the piece near the ideal position that best continues the previous one.
                int ideal = (int)(outPos / factor);
                int natural = Math.Min(previous + hop, length - frame);
                int from = Math.Clamp(ideal - search, 0, length - frame);
                int to = Math.Clamp(ideal + search, 0, length - frame);
                int best = from;
                double bestScore = double.NegativeInfinity;
                for (int c = from; c <= to; c++) {
                    double cross = 0, power = 1e-12;
                    for (int i = 0; i < hop; i++) {
                        cross += source[natural + i] * source[c + i];
                        power += source[c + i] * source[c + i];
                    }
                    double score = cross / Math.Sqrt(power);
                    if (score > bestScore) {
                        bestScore = score;
                        best = c;
                    }
                }
                for (int i = 0; i < frame && outPos + i < target; i++) {
                    if (i < hop) {
                        float w = (float)i / hop;
                        middle[outPos + i] = middle[outPos + i] * (1 - w) + source[best + i] * w;
                    } else {
                        middle[outPos + i] = source[best + i];
                    }
                }
                previous = best;
            }
            var result = new float[start + target + audio.Samples.Length - end];
            Array.Copy(audio.Samples, result, start);
            middle.CopyTo(result, start);
            Array.Copy(audio.Samples, end, result, start + target, audio.Samples.Length - end);
            // Blend the join back into the untouched tail.
            int fade = Math.Min(audio.MsToSample(5), Math.Min(target, audio.Samples.Length - end));
            for (int i = 0; i < fade; i++) {
                float w = (float)i / fade;
                int p = start + target - fade + i;
                result[p] = result[p] * (1 - w) + audio.Samples[end - fade + i] * w;
            }
            return new WavAudio(result, audio.SampleRate);
        }
    }
}

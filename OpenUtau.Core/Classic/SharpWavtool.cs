using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using NAudio.Wave;
using NWaves.Filters.Base;
using NWaves.Filters.Fda;
using NWaves.Signals;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;

namespace OpenUtau.Classic {
    class SharpWavtool : IWavtool {
        public const string nameConvergence = "convergence";
        public const string nameSimple = "simple";
        private const int SampleRate = 44100;
        private const int FftSize = 512;
        private const int HopSize = 128;
        private readonly bool phaseComp;
        private readonly double[] hannWindow;

        public SharpWavtool(bool phaseComp) {
            this.phaseComp = phaseComp;
            hannWindow = new double[FftSize];
            for (int i = 0; i < FftSize; i++) {
                hannWindow[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / FftSize));
            }
        }

        class Segment {
            public float[] rawSamples;
            public float[] envCurve;
            public float[] envelopedSamples;
            public int firstActiveSample;
            public int lastActiveSample;
            public double posMs;
            public int posSamples;
            public int skipSamples;
            public int correction = 0;
            public IList<Vector2> envelope;
            public float voicedConfidence = 0f;
        }

        class MorphedRegion {
            public int startInPhrase;
            public float[] samples;
        }

        public float[] Concatenate(List<ResamplerItem> resamplerItems, string tempPath, CancellationTokenSource cancellation) {
            if (cancellation.IsCancellationRequested || resamplerItems == null || resamplerItems.Count == 0) {
                return null;
            }

            var phrase = resamplerItems[0].phrase;
            var segments = new List<Segment>(resamplerItems.Count);

            foreach (var item in resamplerItems) {
                if (cancellation.IsCancellationRequested) {
                    return null;
                }

                var segment = new Segment();
                if (item.phone.direct) {
                    using (var waveStream = Wave.OpenFile(item.inputFile)) {
                        float[] samples = Wave.GetSamples(waveStream.ToSampleProvider().ToMono(1, 0));
                        int offset = (int)(item.offset / 1000.0 * SampleRate);
                        int cutoff = (int)(item.cutoff / 1000.0 * SampleRate);
                        int length = cutoff >= 0 ? (samples.Length - offset - cutoff) : -cutoff;
                        offset = Math.Clamp(offset, 0, samples.Length);
                        length = Math.Clamp(length, 0, samples.Length - offset);
                        segment.rawSamples = samples.Skip(offset).Take(length).ToArray();
                    }
                } else {
                    //Serialize the read with the resampler writes (ClassicRenderer), which
                    //use the same per-path lock, to avoid "file is being used by another
                    //process" when two phrases sharing a resample cache render concurrently.
                    lock (Renderers.GetCacheLock(item.outputFile)) {
                        if (!File.Exists(item.outputFile)) {
                            continue;
                        }
                        using (var waveStream = Wave.OpenFile(item.outputFile)) {
                            segment.rawSamples = Wave.GetSamples(waveStream.ToSampleProvider().ToMono(1, 0));
                        }
                    }
                }

                segment.posMs = item.phone.positionMs - item.phone.leadingMs - (phrase.positionMs - phrase.leadingMs);
                segment.posSamples = (int)Math.Round(segment.posMs * SampleRate / 1000.0);
                segment.skipSamples = (int)Math.Round(item.skipOver * SampleRate / 1000.0);
                segment.envelope = item.EnvelopeMsToSamples();

                segment.envCurve = BuildEnvelopeCurve(segment.envelope, segment.rawSamples.Length,
                    out segment.firstActiveSample, out segment.lastActiveSample);

                segment.envelopedSamples = new float[segment.rawSamples.Length];
                for (int i = 0; i < segment.rawSamples.Length; i++) {
                    segment.envelopedSamples[i] = segment.rawSamples[i] * segment.envCurve[i];
                }

                segments.Add(segment);
            }

            if (segments.Count == 0) {
                return new float[0];
            }

            // Simple mode: standard additive overlap with UTAU envelopes
            if (!phaseComp) {
                int totalLenSimple = 0;
                foreach (var seg in segments) {
                    int end = seg.posSamples + seg.envelopedSamples.Length - seg.skipSamples;
                    if (end > totalLenSimple) {
                        totalLenSimple = end;
                    }
                }
                var simpleOut = new float[Math.Max(0, totalLenSimple)];
                foreach (var seg in segments) {
                    int startI = Math.Max(0, Math.Max(-seg.skipSamples, -seg.posSamples));
                    int endI = seg.envelopedSamples.Length - seg.skipSamples;
                    for (int i = startI; i < endI; i++) {
                        simpleOut[seg.posSamples + i] += seg.envelopedSamples[seg.skipSamples + i];
                    }
                }
                return simpleOut;
            }

            // Sub-period phase alignment strictly inside the active envelope overlap
            for (int i = 1; i < segments.Count; i++) {
                var prev = segments[i - 1];
                var curr = segments[i];

                GetActiveEnvelopeSpan(prev, out int prevStart, out int prevEnd);
                GetActiveEnvelopeSpan(curr, out int currStart, out int currEnd);

                int ovStart = Math.Max(prevStart, currStart);
                int ovEnd = Math.Min(prevEnd, currEnd);
                int ovLen = ovEnd - ovStart;
                if (ovLen < 48) {
                    continue;
                }

                double midF0 = GetF0AtSample(phrase, ovStart + ovLen * 0.5f);
                int idxPrev = ovStart - (prev.posSamples + prev.correction) + prev.skipSamples;
                int idxCurr = ovStart - (curr.posSamples + curr.correction) + curr.skipSamples;

                int bestLag = EstimateFineLag(
                    prev.rawSamples, idxPrev,
                    curr.rawSamples, idxCurr,
                    ovLen, midF0,
                    out float voicedConf);

                curr.correction = -bestLag;
                curr.voicedConfidence = voicedConf;
            }

            // Compute active envelope overlap intervals after sub-period alignment
            var overlapStarts = new int[segments.Count - 1];
            var overlapEnds = new int[segments.Count - 1];
            for (int i = 0; i < segments.Count - 1; i++) {
                GetActiveEnvelopeSpan(segments[i], out int aStart, out int aEnd);
                GetActiveEnvelopeSpan(segments[i + 1], out int bStart, out int bEnd);
                overlapStarts[i] = Math.Max(aStart, bStart);
                overlapEnds[i] = Math.Min(aEnd, bEnd);
            }

            // Prevent overlap collisions on ultra-short notes
            for (int i = 1; i < overlapStarts.Length; i++) {
                if (overlapEnds[i - 1] > overlapStarts[i] &&
                    overlapEnds[i - 1] > overlapStarts[i - 1] &&
                    overlapEnds[i] > overlapStarts[i]) {
                    int split = (overlapEnds[i - 1] + overlapStarts[i]) / 2;
                    overlapEnds[i - 1] = Math.Max(overlapStarts[i - 1], split);
                    overlapStarts[i] = Math.Min(overlapEnds[i], split);
                }
            }

            var morphedRegions = new List<MorphedRegion>();
            var headTrimUntil = new int[segments.Count];
            var tailTrimFrom = new int[segments.Count];
            for (int i = 0; i < segments.Count; i++) {
                GetFullPhraseSpan(segments[i], out int sStart, out int sEnd);
                headTrimUntil[i] = sStart;
                tailTrimFrom[i] = sEnd;
            }

            for (int i = 0; i < segments.Count - 1; i++) {
                if (cancellation.IsCancellationRequested) {
                    return null;
                }

                int ovStart = overlapStarts[i];
                int ovEnd = overlapEnds[i];
                int ovLen = ovEnd - ovStart;
                if (ovLen < 16) {
                    continue;
                }

                float[] morphed = MorphOverlap(
                    segments[i], segments[i + 1],
                    ovStart, ovEnd,
                    phrase, segments[i + 1].voicedConfidence);

                morphedRegions.Add(new MorphedRegion {
                    startInPhrase = ovStart,
                    samples = morphed
                });

                tailTrimFrom[i] = Math.Min(tailTrimFrom[i], ovStart);
                headTrimUntil[i + 1] = Math.Max(headTrimUntil[i + 1], ovEnd);
            }

            // Assemble final phrase buffer
            int totalLength = 0;
            for (int i = 0; i < segments.Count; i++) {
                GetFullPhraseSpan(segments[i], out _, out int sEnd);
                if (sEnd > totalLength) {
                    totalLength = sEnd;
                }
            }
            foreach (var region in morphedRegions) {
                int rEnd = region.startInPhrase + region.samples.Length;
                if (rEnd > totalLength) {
                    totalLength = rEnd;
                }
            }

            var phraseSamples = new float[Math.Max(0, totalLength)];

            for (int i = 0; i < segments.Count; i++) {
                var seg = segments[i];
                GetFullPhraseSpan(seg, out int sStart, out int sEnd);
                int writeStart = Math.Max(sStart, headTrimUntil[i]);
                int writeEnd = Math.Min(sEnd, tailTrimFrom[i]);

                for (int p = writeStart; p < writeEnd; p++) {
                    int segIdx = p - (seg.posSamples + seg.correction) + seg.skipSamples;
                    if (segIdx >= 0 && segIdx < seg.envelopedSamples.Length) {
                        phraseSamples[p] += seg.envelopedSamples[segIdx];
                    }
                }
            }

            foreach (var region in morphedRegions) {
                int start = Math.Max(0, region.startInPhrase);
                int end = Math.Min(phraseSamples.Length, region.startInPhrase + region.samples.Length);
                for (int p = start; p < end; p++) {
                    phraseSamples[p] = region.samples[p - region.startInPhrase];
                }
            }

            return phraseSamples;
        }

        private static void GetFullPhraseSpan(Segment seg, out int startInPhrase, out int endInPhrase) {
            int firstValidI = Math.Max(0, Math.Max(-seg.skipSamples, -(seg.posSamples + seg.correction)));
            startInPhrase = seg.posSamples + seg.correction + firstValidI;
            endInPhrase = Math.Max(startInPhrase, seg.posSamples + seg.correction + seg.rawSamples.Length - seg.skipSamples);
        }

        private static void GetActiveEnvelopeSpan(Segment seg, out int startInPhrase, out int endInPhrase) {
            int origin = seg.posSamples + seg.correction - seg.skipSamples;
            startInPhrase = Math.Max(0, origin + seg.firstActiveSample);
            endInPhrase = Math.Max(startInPhrase, origin + seg.lastActiveSample);
        }

        private static float[] BuildEnvelopeCurve(
            IList<Vector2> envelope, int length,
            out int firstActiveSample, out int lastActiveSample) {
            var curve = new float[length];
            firstActiveSample = 0;
            lastActiveSample = length;
            if (length == 0) {
                return curve;
            }
            if (envelope == null || envelope.Count == 0) {
                Array.Fill(curve, 1f);
                return curve;
            }

            int firstX = Math.Clamp((int)Math.Round(envelope[0].X), 0, length);
            for (int i = 0; i < firstX; i++) {
                curve[i] = envelope[0].Y;
            }

            for (int p = 0; p < envelope.Count - 1; p++) {
                float x0 = envelope[p].X;
                float y0 = envelope[p].Y;
                float x1 = envelope[p + 1].X;
                float y1 = envelope[p + 1].Y;

                int start = Math.Clamp((int)Math.Floor(x0), 0, length);
                int end = Math.Clamp((int)Math.Ceiling(x1), 0, length);
                float span = x1 - x0;

                for (int i = start; i < end; i++) {
                    float t = span > 1e-5f ? Math.Clamp((i - x0) / span, 0f, 1f) : 1f;
                    curve[i] = y0 + (y1 - y0) * t;
                }
            }

            int lastX = Math.Clamp((int)Math.Floor(envelope[envelope.Count - 1].X), 0, length);
            float lastY = envelope[envelope.Count - 1].Y;
            for (int i = lastX; i < length; i++) {
                curve[i] = lastY;
            }

            int firstNonZero = -1;
            int lastNonZero = -1;
            for (int i = 0; i < length; i++) {
                if (curve[i] > 1e-4f) {
                    if (firstNonZero < 0) {
                        firstNonZero = i;
                    }
                    lastNonZero = i;
                }
            }

            if (firstNonZero >= 0) {
                // Include 1 boundary sample on each side so the fade-in/fade-out endpoints are covered
                firstActiveSample = Math.Max(0, firstNonZero - 1);
                lastActiveSample = Math.Min(length, lastNonZero + 2);
            } else {
                firstActiveSample = Math.Clamp((int)Math.Round(envelope[0].X), 0, length);
                lastActiveSample = Math.Clamp((int)Math.Round(envelope[envelope.Count - 1].X), firstActiveSample, length);
            }

            return curve;
        }

        private static int EstimateFineLag(
            float[] rawA, int startA,
            float[] rawB, int startB,
            int ovLen, double f0,
            out float voicedConfidence) {
            voicedConfidence = 0f;
            int maxLag = Math.Clamp((int)Math.Round(0.5 * SampleRate / Math.Clamp(f0, 70.0, 900.0)), 8, 220);
            int corrLen = Math.Min(ovLen, 1102); // Up to 25 ms analysis window
            int centerOffset = Math.Max(0, (ovLen - corrLen) / 2);

            int baseA = startA + centerOffset;
            int baseB = startB + centerOffset;

            int validStart = Math.Max(0, Math.Max(-baseA, maxLag - baseB));
            int validEnd = Math.Min(corrLen, Math.Min(rawA.Length - baseA, rawB.Length - baseB - maxLag));
            int n = validEnd - validStart;
            if (n < 32) {
                return 0;
            }

            double energyA = 0.0;
            for (int k = validStart; k < validEnd; k++) {
                double a = rawA[baseA + k];
                energyA += a * a;
            }
            if (energyA < 1e-8) {
                return 0;
            }

            int bestLag = 0;
            double bestCorr = -1.0;

            for (int lag = -maxLag; lag <= maxLag; lag++) {
                double dot = 0.0;
                double energyB = 0.0;
                for (int k = validStart; k < validEnd; k++) {
                    double a = rawA[baseA + k];
                    double b = rawB[baseB + k + lag];
                    dot += a * b;
                    energyB += b * b;
                }
                double denom = Math.Sqrt(energyA * energyB);
                if (denom > 1e-9) {
                    double r = dot / denom;
                    double score = r - 0.03 * Math.Abs(lag) / maxLag;
                    if (score > bestCorr) {
                        bestCorr = score;
                        bestLag = lag;
                    }
                }
            }

            voicedConfidence = Math.Clamp(((float)bestCorr - 0.35f) / 0.50f, 0f, 1f);
            // Only apply timing lag correction when both sides are strongly periodic (vowels/voiced continuants)
            return bestCorr > 0.55 ? bestLag : 0;
        }

        private float[] MorphOverlap(
            Segment segA, Segment segB,
            int ovStart, int ovEnd,
            RenderPhrase phrase, float voicedConfidence) {
            int ovLen = ovEnd - ovStart;
            int pad = FftSize / 2;
            int bufLen = ovLen + 2 * pad;

            var accum = new double[bufLen];
            var winSum = new double[bufLen];

            var reA = new double[FftSize];
            var imA = new double[FftSize];
            var reB = new double[FftSize];
            var imB = new double[FftSize];
            var magA = new double[FftSize];
            var magB = new double[FftSize];
            var reOut = new double[FftSize];
            var imOut = new double[FftSize];

            int baseIdxA = ovStart - (segA.posSamples + segA.correction) + segA.skipSamples;
            int baseIdxB = ovStart - (segB.posSamples + segB.correction) + segB.skipSamples;

            for (int frameStart = 0; frameStart < bufLen; frameStart += HopSize) {
                int relCenter = Math.Clamp(frameStart + FftSize / 2 - pad, 0, Math.Max(0, ovLen - 1));
                float gA = SampleEnvelopeAt(segA.envCurve, baseIdxA + relCenter);
                float gB = SampleEnvelopeAt(segB.envCurve, baseIdxB + relCenter);
                float gSum = gA + gB;

                double alpha = gSum > 1e-5f
                    ? Math.Clamp(gB / gSum, 0.0, 1.0)
                    : Math.Clamp((double)relCenter / Math.Max(1, ovLen - 1), 0.0, 1.0);

                // Equal-power crossfade weights scaled to the active UTAU envelope level
                double envLevel = gSum > 1e-5f ? gSum : 0.0;
                double wA = envLevel * Math.Cos(0.5 * Math.PI * alpha);
                double wB = envLevel * Math.Sin(0.5 * Math.PI * alpha);

                for (int k = 0; k < FftSize; k++) {
                    int relSample = frameStart + k - pad;
                    int idxA = baseIdxA + relSample;
                    int idxB = baseIdxB + relSample;

                    double sA = (idxA >= 0 && idxA < segA.rawSamples.Length) ? segA.rawSamples[idxA] : 0.0;
                    double sB = (idxB >= 0 && idxB < segB.rawSamples.Length) ? segB.rawSamples[idxB] : 0.0;

                    reA[k] = sA * hannWindow[k];
                    imA[k] = 0.0;
                    reB[k] = sB * hannWindow[k];
                    imB[k] = 0.0;
                }

                Fft(reA, imA, false);
                Fft(reB, imB, false);

                for (int k = 0; k < FftSize; k++) {
                    magA[k] = Math.Sqrt(reA[k] * reA[k] + imA[k] * imA[k]);
                    magB[k] = Math.Sqrt(reB[k] * reB[k] + imB[k] * imB[k]);
                }

                double localF0 = GetF0AtSample(phrase, ovStart + relCenter);
                double[] logEnvA = ExtractFormantLogEnvelope(magA, localF0);
                double[] logEnvB = ExtractFormantLogEnvelope(magB, localF0);

                int halfN = FftSize / 2;
                for (int k = 0; k <= halfN; k++) {
                    double logEnvMorph = (1.0 - alpha) * logEnvA[k] + alpha * logEnvB[k];

                    double gainA = Math.Clamp(Math.Exp(logEnvMorph - logEnvA[k]), 0.20, 5.0);
                    double gainB = Math.Clamp(Math.Exp(logEnvMorph - logEnvB[k]), 0.20, 5.0);

                    double aRe = reA[k] * gainA;
                    double aIm = imA[k] * gainA;
                    double bRe = reB[k] * gainB;
                    double bIm = imB[k] * gainB;

                    // Harmonic phase alignment below 4.2 kHz to prevent comb-filtering dips
                    double freq = (double)k * SampleRate / FftSize;
                    if (k >= 1 && k < halfN && freq <= 4200.0 && voicedConfidence > 0.05f) {
                        double crossRe = bRe * aRe + bIm * aIm;
                        double crossIm = bIm * aRe - bRe * aIm;
                        double crossMag = Math.Sqrt(crossRe * crossRe + crossIm * crossIm);

                        if (crossMag > 1e-10) {
                            double envMorphMag = Math.Exp(logEnvMorph);
                            double envRefPower = Math.Max(envMorphMag * envMorphMag, 1e-10);
                            double prominence = Math.Clamp(crossMag / envRefPower, 0.0, 1.0);

                            double deltaPhi = Math.Atan2(crossIm, crossRe);
                            double theta = voicedConfidence * prominence * deltaPhi;

                            RotatePhase(ref aRe, ref aIm, alpha * theta);
                            RotatePhase(ref bRe, ref bIm, -(1.0 - alpha) * theta);
                        }
                    }

                    double outRe = wA * aRe + wB * bRe;
                    double outIm = wA * aIm + wB * bIm;

                    reOut[k] = outRe;
                    imOut[k] = outIm;
                    if (k > 0 && k < halfN) {
                        reOut[FftSize - k] = outRe;
                        imOut[FftSize - k] = -outIm;
                    }
                }

                Fft(reOut, imOut, true);

                for (int k = 0; k < FftSize; k++) {
                    int outPos = frameStart + k;
                    if (outPos < bufLen) {
                        double w = hannWindow[k];
                        accum[outPos] += reOut[k] * w;
                        winSum[outPos] += w * w;
                    }
                }
            }

            var rawMorphed = new float[ovLen];
            for (int i = 0; i < ovLen; i++) {
                double norm = winSum[pad + i] > 1e-8 ? winSum[pad + i] : 1.0;
                rawMorphed[i] = (float)(accum[pad + i] / norm);
            }

            return StabilizeRmsDip(rawMorphed, segA, baseIdxA, segB, baseIdxB, ovLen);
        }

        private static float[] StabilizeRmsDip(
            float[] morphed,
            Segment segA, int baseIdxA,
            Segment segB, int baseIdxB,
            int ovLen) {
            if (ovLen < 32) {
                return morphed;
            }

            int rmsWin = Math.Min(440, Math.Max(32, ovLen / 2)); // ~10 ms RMS window

            double rmsRawA = ComputeWindowRms(segA.rawSamples, baseIdxA - rmsWin / 2, rmsWin);
            double rmsRawB = ComputeWindowRms(segB.rawSamples, baseIdxB + ovLen - rmsWin / 2, rmsWin);

            float gAStart = SampleEnvelopeAt(segA.envCurve, baseIdxA);
            float gBEnd = SampleEnvelopeAt(segB.envCurve, baseIdxB + ovLen - 1);

            double targetStartRms = gAStart * rmsRawA;
            double targetEndRms = gBEnd * rmsRawB;

            int halfRms = rmsWin / 2;
            var actualRms = new double[ovLen];
            double runningSq = 0.0;
            int count = 0;

            for (int i = 0; i < Math.Min(halfRms, ovLen); i++) {
                double v = morphed[i];
                runningSq += v * v;
                count++;
            }

            for (int i = 0; i < ovLen; i++) {
                int addIdx = i + halfRms;
                if (addIdx < ovLen) {
                    double v = morphed[addIdx];
                    runningSq += v * v;
                    count++;
                }
                int remIdx = i - halfRms - 1;
                if (remIdx >= 0) {
                    double v = morphed[remIdx];
                    runningSq = Math.Max(0.0, runningSq - v * v);
                    count--;
                }
                actualRms[i] = count > 0 ? Math.Sqrt(runningSq / count) : 0.0;
            }

            var corrCurve = new double[ovLen];
            for (int i = 0; i < ovLen; i++) {
                float gA = SampleEnvelopeAt(segA.envCurve, baseIdxA + i);
                float gB = SampleEnvelopeAt(segB.envCurve, baseIdxB + i);
                float gSum = gA + gB;
                double alpha = gSum > 1e-5f
                    ? Math.Clamp(gB / gSum, 0.0, 1.0)
                    : (double)i / Math.Max(1, ovLen - 1);

                double targetRms = (1.0 - alpha) * targetStartRms + alpha * targetEndRms;
                if (actualRms[i] > 1e-5 && targetRms > 1e-5) {
                    corrCurve[i] = Math.Clamp(targetRms / actualRms[i], 0.70, 1.45);
                } else {
                    corrCurve[i] = 1.0;
                }
            }

            // Smooth correction multiplier and taper both ends to 1.0 for exact boundary continuity
            int smoothRadius = Math.Min(110, ovLen / 4); // ~2.5 ms
            int boundaryTaper = Math.Min(48, ovLen / 4);
            var result = new float[ovLen];

            for (int i = 0; i < ovLen; i++) {
                int s0 = Math.Max(0, i - smoothRadius);
                int s1 = Math.Min(ovLen - 1, i + smoothRadius);
                double sum = 0.0;
                for (int j = s0; j <= s1; j++) {
                    sum += corrCurve[j];
                }
                double c = sum / (s1 - s0 + 1);

                if (boundaryTaper > 0) {
                    if (i < boundaryTaper) {
                        double blend = (double)i / boundaryTaper;
                        c = 1.0 * (1.0 - blend) + c * blend;
                    } else if (i >= ovLen - boundaryTaper) {
                        double blend = (double)(ovLen - 1 - i) / boundaryTaper;
                        c = 1.0 * (1.0 - blend) + c * blend;
                    }
                }

                result[i] = (float)(morphed[i] * c);
            }

            return result;
        }

        private static double ComputeWindowRms(float[] samples, int start, int length) {
            if (samples == null || samples.Length == 0) {
                return 0.0;
            }
            int s0 = Math.Clamp(start, 0, samples.Length - 1);
            int s1 = Math.Clamp(start + length, s0 + 1, samples.Length);
            double sumSq = 0.0;
            for (int i = s0; i < s1; i++) {
                double v = samples[i];
                sumSq += v * v;
            }
            return Math.Sqrt(sumSq / (s1 - s0));
        }

        private static float SampleEnvelopeAt(float[] envCurve, int index) {
            if (envCurve == null || envCurve.Length == 0) {
                return 1f;
            }
            return envCurve[Math.Clamp(index, 0, envCurve.Length - 1)];
        }

        private static double[] ExtractFormantLogEnvelope(double[] mag, double f0) {
            int n = mag.Length;
            var re = new double[n];
            var im = new double[n];

            for (int k = 0; k < n; k++) {
                re[k] = Math.Log(Math.Max(mag[k], 1e-7));
            }

            // Inverse FFT to real cepstrum
            Fft(re, im, true);

            // Pitch-adaptive quefrency lifter scaled to 512-point FFT
            double periodSamples = SampleRate / Math.Clamp(f0, 75.0, 800.0);
            int cutoff = Math.Clamp((int)Math.Round(0.75 * periodSamples), 22, 96);
            int halfN = n / 2;

            for (int q = 1; q <= halfN; q++) {
                double lifter = q < cutoff
                    ? 0.5 * (1.0 + Math.Cos(Math.PI * q / cutoff))
                    : 0.0;
                re[q] *= lifter;
                if (q < halfN) {
                    re[n - q] *= lifter;
                }
            }
            Array.Clear(im, 0, n);

            // Forward FFT back to smooth log-formant spectral envelope
            Fft(re, im, false);
            return re;
        }

        private static void RotatePhase(ref double re, ref double im, double angle) {
            double c = Math.Cos(angle);
            double s = Math.Sin(angle);
            double newRe = re * c - im * s;
            double newIm = re * s + im * c;
            re = newRe;
            im = newIm;
        }

        private static void Fft(double[] re, double[] im, bool inverse) {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++) {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) {
                    j ^= bit;
                }
                j ^= bit;
                if (i < j) {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }

            double dir = inverse ? 1.0 : -1.0;
            for (int len = 2; len <= n; len <<= 1) {
                double ang = dir * 2.0 * Math.PI / len;
                double wLenRe = Math.Cos(ang);
                double wLenIm = Math.Sin(ang);
                int half = len >> 1;

                for (int i = 0; i < n; i += len) {
                    double wRe = 1.0;
                    double wIm = 0.0;
                    for (int j = 0; j < half; j++) {
                        int u = i + j;
                        int v = u + half;
                        double tRe = re[v] * wRe - im[v] * wIm;
                        double tIm = re[v] * wIm + im[v] * wRe;
                        re[v] = re[u] - tRe;
                        im[v] = im[u] - tIm;
                        re[u] += tRe;
                        im[u] += tIm;

                        double nextWRe = wRe * wLenRe - wIm * wLenIm;
                        wIm = wRe * wLenIm + wIm * wLenRe;
                        wRe = nextWRe;
                    }
                }
            }

            if (inverse) {
                double invN = 1.0 / n;
                for (int i = 0; i < n; i++) {
                    re[i] *= invN;
                    im[i] *= invN;
                }
            }
        }

        private double GetF0AtSample(RenderPhrase phrase, float sampleIndex) {
            float sampleMs = sampleIndex / (float)SampleRate * 1000f;
            int sampleTick = phrase.timeAxis.MsPosToTickPos(phrase.positionMs - phrase.leadingMs + sampleMs);
            int pitchIndex = (int)Math.Round((double)(sampleTick - (phrase.position - phrase.leading)) / 5);
            pitchIndex = Math.Clamp(pitchIndex, 0, phrase.pitches.Length - 1);
            return MusicMath.ToneToFreq(phrase.pitches[pitchIndex] / 100);
        }

        public void CheckPermissions() { }

        public override string ToString() => phaseComp ? nameConvergence : nameSimple;
    }
}
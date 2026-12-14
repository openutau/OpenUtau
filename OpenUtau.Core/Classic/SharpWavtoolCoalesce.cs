using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using NAudio.Wave;
using NWaves.Transforms;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;

namespace OpenUtau.Classic {
    class SharpWavtoolCoalesce : IWavtool {
        public const string nameCoalesce = "coalesce";

        private const int SampleRate = 44100;
        private const float SoftClipThreshold = 0.95f;
        private const double SoftClipCeiling = 32767.0 / 32768.0;

        private const int MelFftSize = 512;
        private const int MelHopSize = MelFftSize / 4; // 75% overlap for exact Hann^2 OLA unity
        private const int MelBandCount = 36;

        private static readonly object MelBankLock = new object();
        private static int cachedMelSampleRate = -1;
        private static float[][] cachedMelWeights;
        private static float[] cachedMelRowSums;
        private static float[] cachedMelColSums;
        private static float[] cachedHannWindow;

        [ThreadStatic]
        private static RealFft threadRealFft;

        class Segment {
            public float[] rawSamples;
            public float[] envCurve;
            public int firstActiveSample;
            public int lastActiveSample;
            public double posMs;
            public int posSamples;
            public int origSkipSamples;
            public int skipSamples;
            public IList<Vector2> envelope;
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
                    // Serialize the read with the resampler writes (ClassicRenderer), which
                    // use the same per-path lock, to avoid "file is being used by another
                    // process" when two phrases sharing a resample cache render concurrently.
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
                segment.origSkipSamples = (int)Math.Round(item.skipOver * SampleRate / 1000.0);
                segment.skipSamples = segment.origSkipSamples;
                segment.envelope = item.EnvelopeMsToSamples();

                segment.envCurve = BuildEnvelopeCurve(
                    segment.envelope,
                    segment.rawSamples.Length,
                    out segment.firstActiveSample,
                    out segment.lastActiveSample);

                segments.Add(segment);
            }

            if (segments.Count == 0) {
                return new float[0];
            }

            int totalLength = 0;
            foreach (var seg in segments) {
                int minPossibleSkip = Math.Min(0, seg.origSkipSamples);
                int maxEnd = seg.posSamples + seg.rawSamples.Length - minPossibleSkip;
                if (maxEnd > totalLength) {
                    totalLength = maxEnd;
                }
            }

            var phraseSamples = new float[Math.Max(0, totalLength)];
            int phraseWrittenEnd = 0;
            int prevActiveEnd = 0;
            int prevXfadeEnd = 0;

            for (int idx = 0; idx < segments.Count; idx++) {
                if (cancellation.IsCancellationRequested) {
                    return null;
                }

                var seg = segments[idx];
                int startI = Math.Max(0, Math.Max(-seg.origSkipSamples, -seg.posSamples));
                int endI = Math.Max(startI, seg.rawSamples.Length - seg.origSkipSamples);
                int s0 = seg.posSamples + startI;
                int s1 = Math.Min(phraseSamples.Length, seg.posSamples + endI);
                int stepLen = s1 - s0;
                if (stepLen <= 0) {
                    continue;
                }

                GetActiveEnvelopeSpan(seg, out int segActiveStart, out int segActiveEnd);

                if (idx == 0) {
                    float[] firstNote = RenderNoteWithEdgeDeclick(seg, startI, stepLen);
                    Array.Copy(firstNote, 0, phraseSamples, s0, stepLen);
                    phraseWrittenEnd = Math.Max(phraseWrittenEnd, s1);
                    prevActiveEnd = segActiveEnd;
                    continue;
                }

                // Active overlap between already-rendered phrase audio and incoming segment
                int ovStart = Math.Max(s0, segActiveStart);
                int ovEnd = Math.Min(phraseWrittenEnd, Math.Min(s1, Math.Min(prevActiveEnd, segActiveEnd)));
                int existOvrLen = Math.Max(0, ovEnd - ovStart);

                // 1. Voicing-gated zero-drift glottal-pulse read-pointer phase lock:
                // Shifts ONLY seg.skipSamples (never seg.posSamples or seg.origSkipSamples),
                // preserving exact consonant timing and envelope ramps while aligning pitch cycles.
                if (existOvrLen > 0) {
                    int srcStp = ovStart - seg.posSamples + seg.origSkipSamples;
                    int lag = ComputeVoicingGatedPhaseLag(
                        phraseSamples, ovStart, existOvrLen,
                        seg.rawSamples, srcStp, SampleRate);

                    if (lag != 0) {
                        int minLag = -seg.origSkipSamples;
                        int maxLag = Math.Max(0, seg.rawSamples.Length - seg.origSkipSamples - 1);
                        int appliedLag = Math.Clamp(lag, minLag, maxLag);
                        seg.skipSamples = seg.origSkipSamples + appliedLag;

                        int maxEffectiveSkip = Math.Max(seg.origSkipSamples, seg.skipSamples);
                        endI = Math.Max(startI, seg.rawSamples.Length - maxEffectiveSkip);
                        s1 = Math.Min(phraseSamples.Length, seg.posSamples + endI);
                        stepLen = s1 - s0;
                        if (stepLen <= 0) {
                            continue;
                        }
                        ovEnd = Math.Min(phraseWrittenEnd, Math.Min(s1, Math.Min(prevActiveEnd, segActiveEnd)));
                    }
                }

                // 2. Render incoming segment with timeline-anchored UTAU envelope + 0.5 ms edge de-click
                float[] noteBuf = RenderNoteWithEdgeDeclick(seg, startI, stepLen);

                // 3. Resolve crossfade ramp [p1 .. p1 + p2] in invariant phrase coordinates
                int rawOriginInPhrase = seg.posSamples - seg.origSkipSamples;
                int xfStart = ovStart;
                int xfEnd = ovStart;
                float y0 = 0f;
                float y1 = 1f;
                if (seg.envelope != null && seg.envelope.Count >= 2) {
                    xfStart = Math.Clamp(rawOriginInPhrase + (int)Math.Round(seg.envelope[0].X), ovStart, Math.Min(ovEnd, s1));
                    xfEnd = Math.Clamp(rawOriginInPhrase + (int)Math.Round(seg.envelope[1].X), xfStart, Math.Min(ovEnd, s1));
                    y0 = seg.envelope[0].Y;
                    y1 = seg.envelope[1].Y;
                }

                // 4. Zero-phase Parseval-normalized Mel-band formant morphing on voiced crossfades
                bool overlapsPrevXfade = xfStart < prevXfadeEnd;
                if (!overlapsPrevXfade && xfEnd - xfStart >= 256 && y0 < 0.6f * Math.Max(y1, 1e-6f)) {
                    ApplyZeroPhaseFormantMorph(
                        phraseSamples, xfStart, noteBuf, xfStart - s0, xfEnd - xfStart, SampleRate);
                }

                // 5. Block-local correlation-adaptive constant-power crossfade sum
                MixNoteWithAdaptiveCrossfade(
                    phraseSamples, s0, noteBuf, stepLen,
                    xfStart, xfEnd, y0, y1);

                phraseWrittenEnd = Math.Max(phraseWrittenEnd, s1);
                prevActiveEnd = segActiveEnd;
                if (xfEnd > xfStart) {
                    prevXfadeEnd = Math.Max(prevXfadeEnd, xfEnd);
                }
            }

            if (phraseWrittenEnd < phraseSamples.Length) {
                Array.Resize(ref phraseSamples, phraseWrittenEnd);
            }

            // 6. Threshold-transparent C1 soft-knee limiter (bit-exact identity for |x| <= 0.95)
            for (int i = 0; i < phraseSamples.Length; i++) {
                phraseSamples[i] = TransparentSoftClip(phraseSamples[i]);
            }

            return phraseSamples;
        }

        private static void GetActiveEnvelopeSpan(Segment seg, out int startInPhrase, out int endInPhrase) {
            int origin = seg.posSamples - seg.origSkipSamples;
            startInPhrase = Math.Max(0, origin + seg.firstActiveSample);
            endInPhrase = Math.Max(startInPhrase, origin + seg.lastActiveSample);
        }

        private static float[] BuildEnvelopeCurve(
            IList<Vector2> envelope,
            int length,
            out int firstActiveSample,
            out int lastActiveSample) {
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
                firstActiveSample = Math.Max(0, firstNonZero - 1);
                lastActiveSample = Math.Min(length, lastNonZero + 2);
            } else {
                firstActiveSample = Math.Clamp((int)Math.Round(envelope[0].X), 0, length);
                lastActiveSample = Math.Clamp((int)Math.Round(envelope[envelope.Count - 1].X), firstActiveSample, length);
            }

            return curve;
        }

        private static float[] RenderNoteWithEdgeDeclick(Segment seg, int startI, int stepLen) {
            var outBuf = new float[stepLen];
            int rawLen = seg.rawSamples.Length;
            int activeStart = stepLen;
            int activeEnd = 0;

            for (int k = 0; k < stepLen; k++) {
                int srcIdx = seg.skipSamples + startI + k;
                int envIdx = seg.origSkipSamples + startI + k;
                if (srcIdx >= 0 && srcIdx < rawLen && envIdx >= 0 && envIdx < rawLen) {
                    float g = seg.envCurve[envIdx];
                    outBuf[k] = seg.rawSamples[srcIdx] * g;
                    if (g > 1e-4f) {
                        if (k < activeStart) {
                            activeStart = k;
                        }
                        activeEnd = k + 1;
                    }
                }
            }

            if (activeStart >= activeEnd) {
                return outBuf;
            }

            bool hardAttack = seg.envelope == null || seg.envelope.Count < 2 ||
                (seg.envelope[1].X - seg.envelope[0].X) <= 1.0f;
            bool hardRelease = seg.envelope == null || seg.envelope.Count < 2 ||
                (seg.envelope[seg.envelope.Count - 1].X - seg.envelope[seg.envelope.Count - 2].X) <= 1.0f;

            int lastEnvIdx = seg.origSkipSamples + startI + activeEnd - 1;
            int lastSrcIdx = seg.skipSamples + startI + activeEnd - 1;
            bool truncatedMidEnvelope = (lastSrcIdx >= rawLen - 1 || lastEnvIdx >= rawLen - 1) &&
                lastEnvIdx >= 0 && lastEnvIdx < rawLen &&
                seg.envCurve[lastEnvIdx] > 1e-4f;

            int activeSpan = activeEnd - activeStart;
            int declickLen = Math.Min(Math.Clamp((int)Math.Round(0.0005 * SampleRate), 4, 128), activeSpan / 2);
            if (declickLen <= 0) {
                return outBuf;
            }

            double invM = 1.0 / declickLen;
            if (hardAttack && activeStart + declickLen <= activeEnd) {
                for (int m = 0; m < declickLen; m++) {
                    float w = (float)(0.5 * (1.0 - Math.Cos(Math.PI * (m + 0.5) * invM)));
                    outBuf[activeStart + m] *= w;
                }
            }
            if ((hardRelease || truncatedMidEnvelope) && activeEnd >= activeStart + declickLen) {
                for (int m = 0; m < declickLen; m++) {
                    float w = (float)(0.5 * (1.0 - Math.Cos(Math.PI * (m + 0.5) * invM)));
                    outBuf[activeEnd - 1 - m] *= w;
                }
            }

            return outBuf;
        }

        private static bool EstimateFundamentalPeriodAndVoicing(
            float[] buffer,
            int offset,
            int length,
            int sampleRate,
            double minVoicing,
            out int periodT0) {
            periodT0 = 0;
            double srF = sampleRate;
            int minPeriod = Math.Max(4, (int)Math.Round(srF / 1100.0));
            int maxPeriod = Math.Min(length / 2, (int)Math.Round(srF / 50.0));
            if (length < minPeriod * 2 || maxPeriod < minPeriod) {
                return false;
            }

            double mean = 0.0;
            for (int i = 0; i < length; i++) {
                mean += buffer[offset + i];
            }
            mean /= length;

            var xc = new double[length];
            double eTotal = 0.0;
            int crossings = 0;
            for (int i = 0; i < length; i++) {
                double c = buffer[offset + i] - mean;
                xc[i] = c;
                eTotal += c * c;
                if (i > 0 && (xc[i - 1] >= 0.0) != (c >= 0.0)) {
                    crossings++;
                }
            }

            double acRms = Math.Sqrt(eTotal / length);
            if (acRms < 1e-3) {
                return false;
            }

            double zcr = (double)crossings / (length - 1);
            double maxVoicedZcr = Math.Clamp(0.25 * 44100.0 / srF, 0.12, 0.35);
            if (zcr > maxVoicedZcr) {
                return false;
            }

            int maxCorrSpan = Math.Max(1024, (int)Math.Round(0.025 * srF));
            int corrSpan = Math.Max(minPeriod, Math.Min(length - maxPeriod, maxCorrSpan));

            double EvalNacf(int tau) {
                int span = Math.Min(corrSpan, length - tau);
                if (span <= 0) {
                    return 0.0;
                }
                double dot = 0.0;
                double ea = 0.0;
                double eb = 0.0;
                for (int i = 0; i < span; i++) {
                    double a = xc[i];
                    double b = xc[i + tau];
                    dot += a * b;
                    ea += a * a;
                    eb += b * b;
                }
                double denom = Math.Sqrt(ea * eb);
                return denom <= 1e-12 ? 0.0 : dot / denom;
            }

            int stride = Math.Max(1, sampleRate / 22050) * 2;
            int coarseCount = (maxPeriod - minPeriod) / stride + 1;
            var coarseTau = new int[coarseCount];
            var coarseR = new double[coarseCount];

            double globalMax = -1.0;
            int globalArgmax = minPeriod;
            int idx = 0;
            for (int tau = minPeriod; tau <= maxPeriod; tau += stride) {
                double r = EvalNacf(tau);
                if (r > globalMax) {
                    globalMax = r;
                    globalArgmax = tau;
                }
                coarseTau[idx] = tau;
                coarseR[idx] = r;
                idx++;
            }

            if (globalMax < minVoicing * 0.92) {
                return false;
            }

            double peakThresh = Math.Max(globalMax * 0.85, minVoicing * 0.92);
            int chosenCoarse = globalArgmax;
            bool passedDip = idx == 0 || coarseR[0] < peakThresh;

            for (int i = 0; i < idx; i++) {
                double rCur = coarseR[i];
                if (rCur < 0.40) {
                    passedDip = true;
                }
                if (!passedDip && i > 0 && rCur > coarseR[i - 1]) {
                    passedDip = true;
                }
                if (passedDip && rCur >= peakThresh) {
                    bool gePrev = i == 0 || rCur >= coarseR[i - 1];
                    bool geNext = i + 1 == idx || rCur >= coarseR[i + 1];
                    if (gePrev && geNext) {
                        chosenCoarse = coarseTau[i];
                        break;
                    }
                }
            }

            int fineLo = Math.Max(minPeriod, chosenCoarse - stride);
            int fineHi = Math.Min(maxPeriod, chosenCoarse + stride);
            int bestT0 = chosenCoarse;
            double bestR = -1.0;
            for (int t = fineLo; t <= fineHi; t++) {
                double r = EvalNacf(t);
                if (r > bestR) {
                    bestR = r;
                    bestT0 = t;
                }
            }

            if (bestR >= minVoicing) {
                periodT0 = bestT0;
                return true;
            }
            return false;
        }

        private static void ZeroPhaseLowPass600Hz(double[] buf, int sampleRate) {
            if (buf == null || buf.Length < 2 || sampleRate <= 0) {
                return;
            }
            double dt = 1.0 / sampleRate;
            double rc = 1.0 / (2.0 * Math.PI * 600.0);
            double alpha = dt / (rc + dt);

            double y = buf[0];
            for (int i = 1; i < buf.Length; i++) {
                y += alpha * (buf[i] - y);
                buf[i] = y;
            }
            for (int i = buf.Length - 2; i >= 0; i--) {
                y += alpha * (buf[i] - y);
                buf[i] = y;
            }
        }

        private static int ComputeVoicingGatedPhaseLag(
            float[] phraseSamples,
            int ovStart,
            int existOvrLen,
            float[] inSamples,
            int stpSamples,
            int sampleRate) {
            if (stpSamples < 0 || existOvrLen <= 0 || inSamples == null || stpSamples >= inSamples.Length) {
                return 0;
            }

            double srF = sampleRate;
            int minPeriod = Math.Max(4, (int)Math.Round(srF / 1100.0));
            int analysisCap = Math.Max(minPeriod * 2, (int)Math.Round(0.080 * srF));
            int analysisLen = Math.Min(
                existOvrLen,
                Math.Min(phraseSamples.Length - ovStart, Math.Min(inSamples.Length - stpSamples, analysisCap)));

            if (analysisLen < minPeriod * 2) {
                return 0;
            }

            // 1. Stationarity gate on the second half (vowel body) to reject plosive closures/bursts
            int qLen = analysisLen / 4;
            if (qLen >= 8) {
                double qMin = double.PositiveInfinity;
                double qMax = 0.0;
                for (int q = 1; q < 4; q++) {
                    double eq = 0.0;
                    int qOff = stpSamples + q * qLen;
                    for (int k = 0; k < qLen; k++) {
                        double v = inSamples[qOff + k];
                        eq += v * v;
                    }
                    if (eq < qMin) qMin = eq;
                    if (eq > qMax) qMax = eq;
                }
                if (qMax > 1e-8 && qMin < 0.12 * qMax) {
                    return 0;
                }
            }

            // 2. Voicing gate on Note 1 and Note 2
            int prevVoicingLen = Math.Min(analysisLen, Math.Max(minPeriod * 2, (analysisLen * 3) / 4));
            if (!EstimateFundamentalPeriodAndVoicing(phraseSamples, ovStart, prevVoicingLen, sampleRate, 0.55, out _)) {
                return 0;
            }
            if (!EstimateFundamentalPeriodAndVoicing(inSamples, stpSamples, analysisLen, sampleRate, 0.62, out int t0Next)) {
                return 0;
            }

            int halfT0 = t0Next / 2;
            if (halfT0 <= 0) {
                return 0;
            }

            int maxSymCap = Math.Max(1, (int)Math.Round(0.008 * srF));
            int maxPosCap = Math.Max(maxSymCap, (int)Math.Round(0.010 * srF));
            int halfBound = Math.Min(halfT0, maxSymCap);

            int lagMin = Math.Max(-halfBound, -stpSamples);
            int negDeficit = Math.Max(0, halfBound + lagMin);
            int availPos = inSamples.Length - stpSamples - analysisLen;
            int lagMax = Math.Min(halfBound + negDeficit, Math.Min(maxPosCap, Math.Max(0, availPos)));
            if (lagMin > lagMax) {
                return 0;
            }

            // 3. Zero-phase 600 Hz glottal-pulse cross-correlation around the crossfade midpoint
            int maxWLen = Math.Max(1536, (int)Math.Round(0.035 * srF));
            int wLen = Math.Min(analysisLen, Math.Clamp((analysisLen * 5) / 7, minPeriod * 2, maxWLen));
            int wStart = Math.Max(0, analysisLen / 2 - wLen / 2);
            int wEnd = Math.Min(analysisLen, wStart + wLen);
            wLen = wEnd - wStart;

            var aPulse = new double[wLen];
            for (int i = 0; i < wLen; i++) {
                aPulse[i] = phraseSamples[ovStart + wStart + i];
            }
            ZeroPhaseLowPass600Hz(aPulse, sampleRate);

            double aMean = 0.0;
            for (int i = 0; i < wLen; i++) {
                aMean += aPulse[i];
            }
            aMean /= wLen;

            double ea = 0.0;
            for (int i = 0; i < wLen; i++) {
                aPulse[i] -= aMean;
                ea += aPulse[i] * aPulse[i];
            }
            if (ea <= 1e-12) {
                return 0;
            }

            var bPulse = new double[wLen];
            double EvalLagNcc(int lag) {
                int baseIdx = stpSamples + lag + wStart;
                for (int i = 0; i < wLen; i++) {
                    bPulse[i] = inSamples[baseIdx + i];
                }
                ZeroPhaseLowPass600Hz(bPulse, sampleRate);

                double bMean = 0.0;
                for (int i = 0; i < wLen; i++) {
                    bMean += bPulse[i];
                }
                bMean /= wLen;

                double dot = 0.0;
                double eb = 0.0;
                for (int i = 0; i < wLen; i++) {
                    double bc = bPulse[i] - bMean;
                    dot += aPulse[i] * bc;
                    eb += bc * bc;
                }
                double denom = Math.Sqrt(ea * eb);
                return denom <= 1e-12 ? 0.0 : dot / denom;
            }

            double corrZero = (0 >= lagMin && 0 <= lagMax) ? EvalLagNcc(0) : -1.0;
            double t0F = Math.Max(1, t0Next);
            double ScoreOf(int lag, double r) => r - 0.012 * (Math.Abs(lag) / t0F);

            int lagStride = Math.Max(2, sampleRate / 22050);
            int bestCoarseLag = Math.Clamp(0, lagMin, lagMax);
            double bestCoarseScore = double.NegativeInfinity;

            for (int lag = lagMin; lag <= lagMax; lag += lagStride) {
                double r = EvalLagNcc(lag);
                double sc = ScoreOf(lag, r);
                if (sc > bestCoarseScore) {
                    bestCoarseScore = sc;
                    bestCoarseLag = lag;
                }
            }

            int fineLo = Math.Max(lagMin, bestCoarseLag - lagStride);
            int fineHi = Math.Min(lagMax, bestCoarseLag + lagStride);
            int bestLag = bestCoarseLag;
            double bestCorr = -1.0;
            double bestScore = double.NegativeInfinity;

            for (int l = fineLo; l <= fineHi; l++) {
                double r = EvalLagNcc(l);
                double sc = ScoreOf(l, r);
                if (sc > bestScore) {
                    bestScore = sc;
                    bestCorr = r;
                    bestLag = l;
                }
            }

            if (bestCorr > 0.40 && (bestCorr - corrZero) > 0.015) {
                return bestLag;
            }
            return 0;
        }

        private static void EnsureMelFilterbank(int sampleRate) {
            if (cachedMelSampleRate == sampleRate && cachedMelWeights != null) {
                return;
            }
            lock (MelBankLock) {
                if (cachedMelSampleRate == sampleRate && cachedMelWeights != null) {
                    return;
                }

                int numBins = MelFftSize / 2 + 1;
                double nyquist = sampleRate * 0.5;
                double minHz = 60.0;
                double maxHz = Math.Min(18000.0, nyquist);

                double HzToMel(double hz) => 2595.0 * Math.Log10(1.0 + hz / 700.0);
                double MelToHz(double mel) => 700.0 * (Math.Pow(10.0, mel / 2595.0) - 1.0);

                double melMin = HzToMel(minHz);
                double melMax = HzToMel(maxHz);
                var binPoints = new double[MelBandCount + 2];
                for (int m = 0; m < MelBandCount + 2; m++) {
                    double mel = melMin + (melMax - melMin) * m / (MelBandCount + 1);
                    double hz = MelToHz(mel);
                    binPoints[m] = hz * MelFftSize / sampleRate;
                }

                var weights = new float[MelBandCount][];
                var rowSums = new float[MelBandCount];
                var colSums = new float[numBins];

                for (int m = 0; m < MelBandCount; m++) {
                    weights[m] = new float[numBins];
                    double left = binPoints[m];
                    double center = binPoints[m + 1];
                    double right = binPoints[m + 2];

                    for (int k = 0; k < numBins; k++) {
                        double w = 0.0;
                        if (k >= left && k <= center && center > left) {
                            w = (k - left) / (center - left);
                        } else if (k > center && k <= right && right > center) {
                            w = (right - k) / (right - center);
                        }
                        float wf = (float)w;
                        weights[m][k] = wf;
                        rowSums[m] += wf;
                        colSums[k] += wf;
                    }
                }

                var hann = new float[MelFftSize];
                for (int n = 0; n < MelFftSize; n++) {
                    hann[n] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * n / MelFftSize)));
                }

                cachedMelWeights = weights;
                cachedMelRowSums = rowSums;
                cachedMelColSums = colSums;
                cachedHannWindow = hann;
                cachedMelSampleRate = sampleRate;
            }
        }

        /// <summary>
        /// Zero-phase Parseval-normalized Mel-band spectral envelope morphing.
        /// Preserves 100% of bin phase and exact per-frame RMS energy while smoothly
        /// interpolating vocal-tract formants between Note 1 and Note 2.
        /// </summary>
        private static void ApplyZeroPhaseFormantMorph(
            float[] bufA,
            int offsetA,
            float[] bufB,
            int offsetB,
            int length,
            int sampleRate) {
            if (length < MelFftSize / 2) {
                return;
            }
            if (offsetA < 0 || offsetA + length > bufA.Length ||
                offsetB < 0 || offsetB + length > bufB.Length) {
                return;
            }

            int minPeriod = Math.Max(4, (int)Math.Round(sampleRate / 1100.0));
            int checkLen = Math.Min(length, (int)Math.Round(0.080 * sampleRate));
            if (checkLen < minPeriod * 2) {
                return;
            }

            if (!EstimateFundamentalPeriodAndVoicing(bufA, offsetA, checkLen, sampleRate, 0.50, out _) ||
                !EstimateFundamentalPeriodAndVoicing(bufB, offsetB, checkLen, sampleRate, 0.55, out _)) {
                return;
            }

            EnsureMelFilterbank(sampleRate);
            var realFft = threadRealFft ??= new RealFft(MelFftSize);
            int numBins = MelFftSize / 2 + 1;

            var accA = new float[length];
            var accB = new float[length];
            var wAcc = new float[length];

            var frameA = new float[MelFftSize];
            var frameB = new float[MelFftSize];
            var reA = new float[numBins];
            var imA = new float[numBins];
            var reB = new float[numBins];
            var imB = new float[numBins];

            var magA = new float[numBins];
            var magB = new float[numBins];
            var melA = new float[MelBandCount];
            var melB = new float[MelBandCount];
            var melBlend = new float[MelBandCount];
            var envA = new float[numBins];
            var envB = new float[numBins];
            var envBlend = new float[numBins];

            const float MinGain = 0.55f; // -5.2 dB floor
            const float MaxGain = 1.55f; // +3.8 dB ceiling
            const float Eps = 1e-6f;

            for (int frameStart = -MelFftSize / 2; frameStart < length; frameStart += MelHopSize) {
                Array.Clear(frameA, 0, MelFftSize);
                Array.Clear(frameB, 0, MelFftSize);

                for (int n = 0; n < MelFftSize; n++) {
                    int idx = frameStart + n;
                    float w = cachedHannWindow[n];
                    if (idx >= 0 && idx < length) {
                        frameA[n] = bufA[offsetA + idx] * w;
                        frameB[n] = bufB[offsetB + idx] * w;
                    }
                }

                realFft.Direct(frameA, reA, imA);
                realFft.Direct(frameB, reB, imB);

                float eBeforeA = 0f;
                float eBeforeB = 0f;
                for (int k = 0; k < numBins; k++) {
                    float mSqA = reA[k] * reA[k] + imA[k] * imA[k];
                    float mSqB = reB[k] * reB[k] + imB[k] * imB[k];
                    eBeforeA += mSqA;
                    eBeforeB += mSqB;
                    magA[k] = MathF.Sqrt(mSqA);
                    magB[k] = MathF.Sqrt(mSqB);
                }

                float meanA = 0f;
                float meanB = 0f;
                for (int m = 0; m < MelBandCount; m++) {
                    float sumA = 0f;
                    float sumB = 0f;
                    float[] wRow = cachedMelWeights[m];
                    for (int k = 0; k < numBins; k++) {
                        float w = wRow[k];
                        if (w > 0f) {
                            sumA += w * magA[k];
                            sumB += w * magB[k];
                        }
                    }
                    float norm = MathF.Max(cachedMelRowSums[m], Eps);
                    melA[m] = sumA / norm;
                    melB[m] = sumB / norm;
                    meanA += melA[m];
                    meanB += melB[m];
                }
                meanA /= MelBandCount;
                meanB /= MelBandCount;

                if (meanA < 1e-4f || meanB < 1e-4f || eBeforeA <= 1e-12f || eBeforeB <= 1e-12f) {
                    for (int n = 0; n < MelFftSize; n++) {
                        int idx = frameStart + n;
                        if (idx >= 0 && idx < length) {
                            float w = cachedHannWindow[n];
                            accA[idx] += frameA[n] * w;
                            accB[idx] += frameB[n] * w;
                            wAcc[idx] += w * w;
                        }
                    }
                    continue;
                }

                for (int m = 0; m < MelBandCount; m++) {
                    melA[m] /= meanA;
                    melB[m] /= meanB;
                }

                float frameCenter = frameStart + MelFftSize * 0.5f;
                float alpha = Math.Clamp(frameCenter / length, 0f, 1f);
                float smoothAlpha = 0.5f * (1f - MathF.Cos(MathF.PI * alpha));

                for (int m = 0; m < MelBandCount; m++) {
                    float logA = MathF.Log(melA[m] + Eps);
                    float logB = MathF.Log(melB[m] + Eps);
                    melBlend[m] = MathF.Exp((1f - smoothAlpha) * logA + smoothAlpha * logB);
                }

                for (int k = 0; k < numBins; k++) {
                    float colNorm = cachedMelColSums[k];
                    if (colNorm > Eps) {
                        float eA = 0f, eB = 0f, eM = 0f;
                        for (int m = 0; m < MelBandCount; m++) {
                            float w = cachedMelWeights[m][k];
                            if (w > 0f) {
                                eA += w * melA[m];
                                eB += w * melB[m];
                                eM += w * melBlend[m];
                            }
                        }
                        envA[k] = eA / colNorm;
                        envB[k] = eB / colNorm;
                        envBlend[k] = eM / colNorm;
                    } else {
                        int edgeBand = k < MelFftSize / 4 ? 0 : MelBandCount - 1;
                        envA[k] = melA[edgeBand];
                        envB[k] = melB[edgeBand];
                        envBlend[k] = melBlend[edgeBand];
                    }
                }

                float eAfterA = 0f;
                float eAfterB = 0f;
                for (int k = 0; k < numBins; k++) {
                    float hA = Math.Clamp((envBlend[k] + Eps) / (envA[k] + Eps), MinGain, MaxGain);
                    float hB = Math.Clamp((envBlend[k] + Eps) / (envB[k] + Eps), MinGain, MaxGain);

                    reA[k] *= hA;
                    imA[k] *= hA;
                    reB[k] *= hB;
                    imB[k] *= hB;

                    eAfterA += reA[k] * reA[k] + imA[k] * imA[k];
                    eAfterB += reB[k] * reB[k] + imB[k] * imB[k];
                }
                imA[0] = 0f;
                imA[numBins - 1] = 0f;
                imB[0] = 0f;
                imB[numBins - 1] = 0f;

                // Parseval energy normalization: guarantees 0.0 dB frame loudness change
                float normA = eAfterA > 1e-12f ? MathF.Sqrt(eBeforeA / eAfterA) : 1f;
                float normB = eAfterB > 1e-12f ? MathF.Sqrt(eBeforeB / eAfterB) : 1f;
                for (int k = 0; k < numBins; k++) {
                    reA[k] *= normA;
                    imA[k] *= normA;
                    reB[k] *= normB;
                    imB[k] *= normB;
                }

                realFft.InverseNorm(reA, imA, frameA);
                realFft.InverseNorm(reB, imB, frameB);

                for (int n = 0; n < MelFftSize; n++) {
                    int idx = frameStart + n;
                    if (idx >= 0 && idx < length) {
                        float w = cachedHannWindow[n];
                        accA[idx] += frameA[n] * w;
                        accB[idx] += frameB[n] * w;
                        wAcc[idx] += w * w;
                    }
                }
            }

            for (int i = 0; i < length; i++) {
                float wNorm = wAcc[i];
                if (wNorm > Eps) {
                    bufA[offsetA + i] = accA[i] / wNorm;
                    bufB[offsetB + i] = accB[i] / wNorm;
                }
            }
        }

        /// <summary>
        /// Block-local Correlation-Adaptive Constant-Power Crossfade:
        /// Evaluates waveform coherence in ~8 ms blocks across the crossfade so coherent
        /// phase-aligned vowels sum at 1.0x unity while pitch-drifting or breath transitions
        /// receive smooth constant-power compensation with zero midpoint dip and 1.0x boundary unity.
        /// </summary>
        private static void MixNoteWithAdaptiveCrossfade(
            float[] phraseSamples,
            int s0,
            float[] noteBuf,
            int stepLen,
            int xfStartPhrase,
            int xfEndPhrase,
            float y0,
            float y1) {
            if (s0 < 0 || s0 >= phraseSamples.Length) {
                return;
            }
            int safeStepLen = Math.Min(stepLen, Math.Min(noteBuf.Length, phraseSamples.Length - s0));
            if (safeStepLen <= 0) {
                return;
            }

            int xfStart = Math.Clamp(xfStartPhrase - s0, 0, safeStepLen);
            int xfEnd = Math.Clamp(xfEndPhrase - s0, xfStart, safeStepLen);
            int xfadeLen = xfEnd - xfStart;

            if (xfadeLen >= 16 && y0 < 0.6f * Math.Max(y1, 1e-6f)) {
                int half = xfadeLen / 2;
                double eA = 0.0;
                double eBFirst = 0.0;
                double eBSecond = 0.0;

                for (int k = 0; k < xfadeLen; k++) {
                    int idx = xfStart + k;
                    double a = phraseSamples[s0 + idx];
                    double b = noteBuf[idx];
                    eA += a * a;
                    if (k < half) {
                        eBFirst += b * b;
                    } else {
                        eBSecond += b * b;
                    }
                }

                double eB = eBFirst + eBSecond;
                if (eA > 1e-10 && eB > 1e-10 && eBFirst <= 0.75 * eBSecond) {
                    int blockSize = Math.Max(32, SampleRate / 125); // ~8 ms blocks
                    int numBlocks = Math.Clamp(xfadeLen / blockSize, 1, 24);
                    var blockCoh = new double[numBlocks];
                    var blockCenter = new double[numBlocks];

                    for (int blk = 0; blk < numBlocks; blk++) {
                        int bStart = (blk * xfadeLen) / numBlocks;
                        int bEnd = ((blk + 1) * xfadeLen) / numBlocks;
                        int bLen = Math.Max(1, bEnd - bStart);
                        blockCenter[blk] = 0.5 * (bStart + bEnd - 1);

                        double bEa = 0.0;
                        double bEb = 0.0;
                        double bDot = 0.0;
                        for (int k = bStart; k < bEnd; k++) {
                            int idx = xfStart + k;
                            double a = phraseSamples[s0 + idx];
                            double b = noteBuf[idx];
                            bEa += a * a;
                            bEb += b * b;
                            bDot += a * b;
                        }

                        if (bEa > 1e-12 && bEb > 1e-12) {
                            double rmsA = Math.Sqrt(bEa / bLen);
                            double rmsB = Math.Sqrt(bEb / bLen);
                            double balance = (2.0 * rmsA * rmsB) / (rmsA * rmsA + rmsB * rmsB);
                            double rho = Math.Clamp(bDot / Math.Sqrt(bEa * bEb), -0.20, 1.0);
                            double uncorr = Math.Clamp(balance * (1.0 - rho), 0.0, 1.2);
                            blockCoh[blk] = 1.0 - uncorr;
                        } else {
                            blockCoh[blk] = 1.0;
                        }
                    }

                    for (int i = 0; i < xfStart; i++) {
                        phraseSamples[s0 + i] += noteBuf[i];
                    }

                    double invN = 1.0 / xfadeLen;
                    int curBlk = 0;
                    for (int k = 0; k < xfadeLen; k++) {
                        while (curBlk + 1 < numBlocks && k > blockCenter[curBlk + 1]) {
                            curBlk++;
                        }

                        double coh;
                        if (numBlocks == 1 || k <= blockCenter[0]) {
                            coh = blockCoh[0];
                        } else if (k >= blockCenter[numBlocks - 1]) {
                            coh = blockCoh[numBlocks - 1];
                        } else {
                            double span = Math.Max(1.0, blockCenter[curBlk + 1] - blockCenter[curBlk]);
                            double frac = Math.Clamp((k - blockCenter[curBlk]) / span, 0.0, 1.0);
                            coh = blockCoh[curBlk] + frac * (blockCoh[curBlk + 1] - blockCoh[curBlk]);
                        }

                        int idx = xfStart + k;
                        double alpha = k * invN;
                        double oneMinusAlpha = 1.0 - alpha;
                        double d = Math.Max(0.45, oneMinusAlpha * oneMinusAlpha + alpha * alpha + 2.0 * alpha * oneMinusAlpha * coh);
                        float comp = (float)(1.0 / Math.Sqrt(d));
                        phraseSamples[s0 + idx] = (phraseSamples[s0 + idx] + noteBuf[idx]) * comp;
                    }

                    for (int i = xfEnd; i < safeStepLen; i++) {
                        phraseSamples[s0 + i] += noteBuf[i];
                    }
                    return;
                }
            }

            for (int i = 0; i < safeStepLen; i++) {
                phraseSamples[s0 + i] += noteBuf[i];
            }
        }

        private static float TransparentSoftClip(float x) {
            if (!float.IsFinite(x)) {
                return 0f;
            }
            float ax = MathF.Abs(x);
            if (ax <= SoftClipThreshold) {
                return x;
            }
            double knee = SoftClipCeiling - SoftClipThreshold;
            double excess = (ax - SoftClipThreshold) / knee;
            double shaped = SoftClipThreshold + knee * Math.Tanh(excess);
            return MathF.CopySign((float)shaped, x);
        }

        public void CheckPermissions() { }

        public override string ToString() => nameCoalesce;
    }
}
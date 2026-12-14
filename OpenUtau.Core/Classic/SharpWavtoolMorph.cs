using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;

namespace OpenUtau.Classic {
    class CoalesceWavtool : IWavtool {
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

        class Segment {
            public float[] rawSamples;
            public float[] envCurve;
            public int firstActiveSample;
            public int lastActiveSample;
            public double posMs;
            public int posSamples;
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
                segment.skipSamples = (int)Math.Round(item.skipOver * SampleRate / 1000.0);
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

            // Allocate phrase output buffer with full headroom for negative skipSamples phase shifts
            int totalLength = 0;
            foreach (var seg in segments) {
                int minPossibleSkip = Math.Min(0, seg.skipSamples);
                int maxEnd = seg.posSamples + seg.rawSamples.Length - minPossibleSkip;
                if (maxEnd > totalLength) {
                    totalLength = maxEnd;
                }
            }

            var phraseSamples = new float[Math.Max(0, totalLength)];
            int phraseWrittenEnd = 0;
            int prevActiveEnd = 0;

            for (int idx = 0; idx < segments.Count; idx++) {
                if (cancellation.IsCancellationRequested) {
                    return null;
                }

                var seg = segments[idx];
                int startI = Math.Max(0, Math.Max(-seg.skipSamples, -seg.posSamples));
                int endI = Math.Max(startI, seg.rawSamples.Length - seg.skipSamples);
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

                // Voicing-gated zero-drift read-pointer phase lock:
                // Shifts ONLY seg.skipSamples (never seg.posSamples), preserving exact timeline placement.
                if (existOvrLen > 0) {
                    int srcStp = ovStart - seg.posSamples + seg.skipSamples;
                    int lag = ComputeVoicingGatedPhaseLag(
                        phraseSamples, ovStart, existOvrLen,
                        seg.rawSamples, srcStp, SampleRate);

                    if (lag != 0) {
                        int minLag = -seg.skipSamples;
                        int maxLag = Math.Max(0, seg.rawSamples.Length - seg.skipSamples - 1);
                        int appliedLag = Math.Clamp(lag, minLag, maxLag);
                        seg.skipSamples += appliedLag;

                        // Recompute valid read end after shifting source read pointer
                        endI = Math.Max(startI, seg.rawSamples.Length - seg.skipSamples);
                        s1 = Math.Min(phraseSamples.Length, seg.posSamples + endI);
                        stepLen = s1 - s0;
                        if (stepLen <= 0) {
                            continue;
                        }
                        GetActiveEnvelopeSpan(seg, out segActiveStart, out segActiveEnd);
                        ovStart = Math.Max(s0, segActiveStart);
                        ovEnd = Math.Min(phraseWrittenEnd, Math.Min(s1, Math.Min(prevActiveEnd, segActiveEnd)));
                    }
                }

                // Render incoming segment with UTAU envelope + 0.5 ms raised-cosine edge de-click
                float[] noteBuf = RenderNoteWithEdgeDeclick(seg, startI, stepLen);

                int rawOriginInPhrase = seg.posSamples - seg.skipSamples;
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

                // Zero-phase Mel-band spectral envelope morphing on voiced crossfades >= 256 samples (~5.8 ms)
                if (xfEnd - xfStart >= 256 && y0 < 0.6f * Math.Max(y1, 1e-6f)) {
                    ApplyZeroPhaseMelBlend(phraseSamples, xfStart, noteBuf, xfStart - s0, xfEnd - xfStart, SampleRate);
                }

                // Correlation-adaptive dip-free crossfade sum
                MixNoteWithAdaptiveCrossfade(
                    phraseSamples, s0, noteBuf, stepLen,
                    xfStart, xfEnd, y0, y1);

                phraseWrittenEnd = Math.Max(phraseWrittenEnd, s1);
                prevActiveEnd = segActiveEnd;
            }

            if (phraseWrittenEnd < phraseSamples.Length) {
                Array.Resize(ref phraseSamples, phraseWrittenEnd);
            }

            // Threshold-transparent C1 soft-knee limiter (bit-exact identity for |x| <= 0.95)
            for (int i = 0; i < phraseSamples.Length; i++) {
                phraseSamples[i] = TransparentSoftClip(phraseSamples[i]);
            }

            return phraseSamples;
        }

        private static void GetActiveEnvelopeSpan(Segment seg, out int startInPhrase, out int endInPhrase) {
            int origin = seg.posSamples - seg.skipSamples;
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

        /// <summary>
        /// Renders incoming segment samples with UTAU envelope and 0.5 ms raised-cosine Edge De-Click
        /// when p2 == 0, p3 == 0, or audio truncates mid-envelope.
        /// </summary>
        private static float[] RenderNoteWithEdgeDeclick(Segment seg, int startI, int stepLen) {
            var outBuf = new float[stepLen];
            int rawLen = seg.rawSamples.Length;
            int activeStart = stepLen;
            int activeEnd = 0;

            for (int k = 0; k < stepLen; k++) {
                int srcIdx = seg.skipSamples + startI + k;
                if (srcIdx >= 0 && srcIdx < rawLen) {
                    float g = seg.envCurve[srcIdx];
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

            int lastSrcIdx = seg.skipSamples + startI + activeEnd - 1;
            bool truncatedMidEnvelope = lastSrcIdx >= rawLen - 1 &&
                lastSrcIdx >= 0 && lastSrcIdx < rawLen &&
                seg.envCurve[lastSrcIdx] > 1e-4f;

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

        /// <summary>
        /// Melos-style 2-stage coarse/fine Normalized Autocorrelation (NACF) pitch period and voicing detector
        /// with ZCR sibilant gating and McLeod/YIN first-strong-peak selection.
        /// </summary>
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

            // Reject unvoiced sibilants / fricatives (`s`, `sh`, `f`, `ch`) via zero-crossing rate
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

            // McLeod/YIN first strong peak picker so we lock onto T0 rather than 2*T0 subharmonics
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

        /// <summary>
        /// Melos-style voicing-gated zero-drift read-pointer phase offset (in samples).
        /// </summary>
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

            // 4-quarter envelope stationarity gate: reject plosives / stop closures / glottal bursts
            int qLen = analysisLen / 4;
            if (qLen >= 8) {
                double qMin = double.PositiveInfinity;
                double qMax = 0.0;
                for (int q = 0; q < 4; q++) {
                    double eq = 0.0;
                    int qOff = stpSamples + q * qLen;
                    for (int k = 0; k < qLen; k++) {
                        double v = inSamples[qOff + k];
                        eq += v * v;
                    }
                    if (eq < qMin) qMin = eq;
                    if (eq > qMax) qMax = eq;
                }
                if (qMax > 1e-8 && qMin < 0.05 * qMax) {
                    return 0;
                }
            }

            // Voicing gate on Note 1 (front 75% before release tail) and Note 2
            int prevVoicingLen = Math.Min(analysisLen, Math.Max(minPeriod * 2, (analysisLen * 3) / 4));
            if (!EstimateFundamentalPeriodAndVoicing(phraseSamples, ovStart, prevVoicingLen, sampleRate, 0.55, out _)) {
                return 0;
            }
            if (!EstimateFundamentalPeriodAndVoicing(inSamples, stpSamples, analysisLen, sampleRate, 0.65, out int t0Next)) {
                return 0;
            }

            int halfT0 = t0Next / 2;
            if (halfT0 <= 0) {
                return 0;
            }

            int maxSymCap = Math.Max(1, (int)Math.Round(0.010 * srF));
            int maxPosCap = Math.Max(maxSymCap, (int)Math.Round(0.015 * srF));
            int halfBound = Math.Min(halfT0, maxSymCap);

            // Guarantee stpSamples + lag >= 0 without inserting leading silence
            int lagMin = Math.Max(-halfBound, -stpSamples);
            int negDeficit = Math.Max(0, halfBound + lagMin);
            int availPos = inSamples.Length - stpSamples - analysisLen;
            int lagMax = Math.Min(halfBound + negDeficit, Math.Min(maxPosCap, Math.Max(0, availPos)));
            if (lagMin > lagMax) {
                return 0;
            }

            // Center cross-correlation window around the crossfade midpoint
            int maxWLen = Math.Max(1536, (int)Math.Round(0.035 * srF));
            int wLen = Math.Min(analysisLen, Math.Clamp((analysisLen * 5) / 7, minPeriod * 2, maxWLen));
            int wStart = Math.Max(0, analysisLen / 2 - wLen / 2);
            int wEnd = Math.Min(analysisLen, wStart + wLen);
            wLen = wEnd - wStart;

            double aMean = 0.0;
            for (int i = 0; i < wLen; i++) {
                aMean += phraseSamples[ovStart + wStart + i];
            }
            aMean /= wLen;

            var aCentered = new double[wLen];
            double ea = 0.0;
            for (int i = 0; i < wLen; i++) {
                double c = phraseSamples[ovStart + wStart + i] - aMean;
                aCentered[i] = c;
                ea += c * c;
            }
            if (ea <= 1e-12) {
                return 0;
            }

            double EvalLagNcc(int lag) {
                int baseIdx = stpSamples + lag + wStart;
                double bMean = 0.0;
                for (int i = 0; i < wLen; i++) {
                    bMean += inSamples[baseIdx + i];
                }
                bMean /= wLen;

                double dot = 0.0;
                double eb = 0.0;
                for (int i = 0; i < wLen; i++) {
                    double bc = inSamples[baseIdx + i] - bMean;
                    dot += aCentered[i] * bc;
                    eb += bc * bc;
                }
                double denom = Math.Sqrt(ea * eb);
                return denom <= 1e-12 ? 0.0 : dot / denom;
            }

            double corrZero = (0 >= lagMin && 0 <= lagMax) ? EvalLagNcc(0) : -1.0;
            double t0F = Math.Max(1, t0Next);
            double ScoreOf(int lag, double r) => r - 0.015 * (Math.Abs(lag) / t0F);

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

            if (bestCorr > 0.35 && (bestCorr - corrZero) > 0.05) {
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
        /// Zero-phase Mel-band spectral envelope morphing across [0 .. length).
        /// Smoothly interpolates log-Mel formants from Note 1 (a) to Note 2 (b) while preserving
        /// 100% of the time-domain phase alignment established by ComputeVoicingGatedPhaseLag.
        /// </summary>
        private static void ApplyZeroPhaseMelBlend(
            float[] bufA,
            int offsetA,
            float[] bufB,
            int offsetB,
            int length,
            int sampleRate) {
            if (length < MelFftSize / 2) {
                return;
            }

            // Gate behind stationarity + voicing so consonants and plosives stay crisp
            int minPeriod = Math.Max(4, (int)Math.Round(sampleRate / 1100.0));
            int checkLen = Math.Min(length, (int)Math.Round(0.080 * sampleRate));
            if (checkLen < minPeriod * 2) {
                return;
            }

            int qLen = checkLen / 4;
            if (qLen >= 8) {
                double qMin = double.PositiveInfinity;
                double qMax = 0.0;
                for (int q = 0; q < 4; q++) {
                    double eq = 0.0;
                    int qOff = offsetB + q * qLen;
                    for (int k = 0; k < qLen; k++) {
                        double v = bufB[qOff + k];
                        eq += v * v;
                    }
                    if (eq < qMin) qMin = eq;
                    if (eq > qMax) qMax = eq;
                }
                if (qMax > 1e-8 && qMin < 0.05 * qMax) {
                    return;
                }
            }

            if (!EstimateFundamentalPeriodAndVoicing(bufA, offsetA, checkLen, sampleRate, 0.50, out _) ||
                !EstimateFundamentalPeriodAndVoicing(bufB, offsetB, checkLen, sampleRate, 0.55, out _)) {
                return;
            }

            EnsureMelFilterbank(sampleRate);
            int numBins = MelFftSize / 2 + 1;

            var accA = new float[length];
            var accB = new float[length];
            var wAcc = new float[length];

            var reA = new float[MelFftSize];
            var imA = new float[MelFftSize];
            var reB = new float[MelFftSize];
            var imB = new float[MelFftSize];

            var magA = new float[numBins];
            var magB = new float[numBins];
            var melA = new float[MelBandCount];
            var melB = new float[MelBandCount];
            var melBlend = new float[MelBandCount];
            var envA = new float[numBins];
            var envB = new float[numBins];
            var envBlend = new float[numBins];

            const float MinGain = 0.25f; // -12 dB floor
            const float MaxGain = 3.00f; // +9.5 dB ceiling
            const float Eps = 1e-6f;

            // Step frames across [-MelFftSize/2 .. length) so edges have full OLA coverage
            for (int frameStart = -MelFftSize / 2; frameStart < length; frameStart += MelHopSize) {
                Array.Clear(reA, 0, MelFftSize);
                Array.Clear(imA, 0, MelFftSize);
                Array.Clear(reB, 0, MelFftSize);
                Array.Clear(imB, 0, MelFftSize);

                for (int n = 0; n < MelFftSize; n++) {
                    int idx = frameStart + n;
                    float w = cachedHannWindow[n];
                    if (idx >= 0 && idx < length) {
                        reA[n] = bufA[offsetA + idx] * w;
                        reB[n] = bufB[offsetB + idx] * w;
                    }
                }

                FftRadix2(reA, imA, inverse: false);
                FftRadix2(reB, imB, inverse: false);

                for (int k = 0; k < numBins; k++) {
                    magA[k] = MathF.Sqrt(reA[k] * reA[k] + imA[k] * imA[k]);
                    magB[k] = MathF.Sqrt(reB[k] * reB[k] + imB[k] * imB[k]);
                }

                // Project onto Mel bands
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
                }

                // Frame center crossfade progress alpha in [0, 1]
                float frameCenter = frameStart + MelFftSize * 0.5f;
                float alpha = Math.Clamp(frameCenter / length, 0f, 1f);
                // Smooth cosine progression so formant velocity eases in/out at crossfade endpoints
                float smoothAlpha = 0.5f * (1f - MathF.Cos(MathF.PI * alpha));

                // Interpolate in log-Mel domain
                for (int m = 0; m < MelBandCount; m++) {
                    float logA = MathF.Log(melA[m] + Eps);
                    float logB = MathF.Log(melB[m] + Eps);
                    melBlend[m] = MathF.Exp((1f - smoothAlpha) * logA + smoothAlpha * logB);
                }

                // Reconstruct smooth per-bin envelopes (with edge-band clamping outside [minHz, maxHz])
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

                // Apply zero-phase real transfer ratios to positive & conjugate mirror bins
                for (int k = 0; k < numBins; k++) {
                    float hA = Math.Clamp((envBlend[k] + Eps) / (envA[k] + Eps), MinGain, MaxGain);
                    float hB = Math.Clamp((envBlend[k] + Eps) / (envB[k] + Eps), MinGain, MaxGain);

                    reA[k] *= hA;
                    imA[k] *= hA;
                    reB[k] *= hB;
                    imB[k] *= hB;

                    if (k > 0 && k < MelFftSize / 2) {
                        int mirror = MelFftSize - k;
                        reA[mirror] = reA[k];
                        imA[mirror] = -imA[k];
                        reB[mirror] = reB[k];
                        imB[mirror] = -imB[k];
                    }
                }
                imA[0] = 0f;
                imA[MelFftSize / 2] = 0f;
                imB[0] = 0f;
                imB[MelFftSize / 2] = 0f;

                FftRadix2(reA, imA, inverse: true);
                FftRadix2(reB, imB, inverse: true);

                for (int n = 0; n < MelFftSize; n++) {
                    int idx = frameStart + n;
                    if (idx >= 0 && idx < length) {
                        float w = cachedHannWindow[n];
                        accA[idx] += reA[n] * w;
                        accB[idx] += reB[n] * w;
                        wAcc[idx] += w * w;
                    }
                }
            }

            // Normalize OLA output by exact accumulated window energy
            for (int i = 0; i < length; i++) {
                float wNorm = wAcc[i];
                if (wNorm > Eps) {
                    bufA[offsetA + i] = accA[i] / wNorm;
                    bufB[offsetB + i] = accB[i] / wNorm;
                }
            }
        }

        private static void FftRadix2(float[] re, float[] im, bool inverse) {
            int n = re.Length;
            int j = 0;
            for (int i = 1; i < n; i++) {
                int bit = n >> 1;
                while ((j & bit) != 0) {
                    j ^= bit;
                    bit >>= 1;
                }
                j ^= bit;
                if (i < j) {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }

            double sign = inverse ? 1.0 : -1.0;
            for (int len = 2; len <= n; len <<= 1) {
                double ang = sign * 2.0 * Math.PI / len;
                float wLenRe = (float)Math.Cos(ang);
                float wLenIm = (float)Math.Sin(ang);
                int halfLen = len >> 1;

                for (int i = 0; i < n; i += len) {
                    float wRe = 1f;
                    float wIm = 0f;
                    for (int k = 0; k < halfLen; k++) {
                        int uIdx = i + k;
                        int vIdx = uIdx + halfLen;
                        float uRe = re[uIdx];
                        float uIm = im[uIdx];
                        float vRe = re[vIdx] * wRe - im[vIdx] * wIm;
                        float vIm = re[vIdx] * wIm + im[vIdx] * wRe;

                        re[uIdx] = uRe + vRe;
                        im[uIdx] = uIm + vIm;
                        re[vIdx] = uRe - vRe;
                        im[vIdx] = uIm - vIm;

                        float nextWRe = wRe * wLenRe - wIm * wLenIm;
                        wIm = wRe * wLenIm + wIm * wLenRe;
                        wRe = nextWRe;
                    }
                }
            }

            if (inverse) {
                float invN = 1f / n;
                for (int i = 0; i < n; i++) {
                    re[i] *= invN;
                    im[i] *= invN;
                }
            }
        }

        /// <summary>
        /// Melos-style Correlation-Adaptive Dip-Free Crossfade:
        /// Preserves g1 + g2 = 1 for coherent phase-locked vowels while lifting uncorrelated
        /// pitch-jump / noise transitions to eliminate the -3 dB midpoint dip.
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
                double eAFirst = 0.0;
                double eASecond = 0.0;
                double eBFirst = 0.0;
                double eBSecond = 0.0;
                double wDot = 0.0;
                double wEa = 0.0;
                double wEb = 0.0;
                double invN = 1.0 / xfadeLen;

                for (int k = 0; k < xfadeLen; k++) {
                    int idx = xfStart + k;
                    double a = phraseSamples[s0 + idx];
                    double b = noteBuf[idx];
                    double a2 = a * a;
                    double b2 = b * b;

                    if (k < half) {
                        eAFirst += a2;
                        eBFirst += b2;
                    } else {
                        eASecond += a2;
                        eBSecond += b2;
                    }

                    double alpha = (k + 0.5) * invN;
                    double wa = alpha * a;
                    double wb = (1.0 - alpha) * b;
                    wDot += wa * wb;
                    wEa += wa * wa;
                    wEb += wb * wb;
                }

                double eA = eAFirst + eASecond;
                double eB = eBFirst + eBSecond;
                double maxDecayRatio = xfadeLen < 128 ? 0.55 : 0.45;
                bool hasOpposingFades =
                    eASecond <= maxDecayRatio * eAFirst &&
                    eBFirst <= maxDecayRatio * eBSecond;

                if (hasOpposingFades && eA > 1e-10 && eB > 1e-10) {
                    double rA = Math.Sqrt(eA * invN);
                    double rB = Math.Sqrt(eB * invN);
                    double balance = (2.0 * rA * rB) / (rA * rA + rB * rB);

                    double denom = Math.Sqrt(wEa * wEb);
                    double rhoPlus = denom <= 1e-14 ? 1.0 : Math.Clamp(wDot / denom, 0.0, 1.0);
                    double uncorrStrength = Math.Clamp(balance * (1.0 - rhoPlus), 0.0, 1.0);

                    if (uncorrStrength > 1e-4) {
                        for (int i = 0; i < xfStart; i++) {
                            phraseSamples[s0 + i] += noteBuf[i];
                        }
                        for (int k = 0; k < xfadeLen; k++) {
                            int idx = xfStart + k;
                            double alpha = k * invN;
                            double d = Math.Max(0.5, 1.0 - 2.0 * alpha * (1.0 - alpha) * uncorrStrength);
                            float comp = (float)(1.0 / Math.Sqrt(d));
                            phraseSamples[s0 + idx] = (phraseSamples[s0 + idx] + noteBuf[idx]) * comp;
                        }
                        for (int i = xfEnd; i < safeStepLen; i++) {
                            phraseSamples[s0 + i] += noteBuf[i];
                        }
                        return;
                    }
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
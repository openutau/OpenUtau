using System;
using System.Collections.Generic;
using System.Linq;
using NWaves.Transforms;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.SignalChain {
    public class CrossSynthDSP {
        const int SAMPLE_RATE = 44100;
        const float EPS = 1e-8f;
        const int FFT_SIZE = 1024;
        const int HOP_SIZE = 256;
        const int HALF = FFT_SIZE / 2 + 1;
        const float BYPASS_RATIO = 0.005f;

        public static float[] MorphN(
            float[] baseAudio,
            List<float[]> colorAudios,
            List<float[]> colorCurves,
            List<double[]> trackAnchors = null,
            double[] baseAnchors = null) {

            if (baseAudio == null || baseAudio.Length == 0) return Array.Empty<float>();
            if (colorAudios == null || colorAudios.Count == 0 || colorCurves == null || colorCurves.Count == 0) {
                return (float[])baseAudio.Clone();
            }

            int numColors = Math.Min(colorAudios.Count, colorCurves.Count);

            bool anyActive = false;
            for (int c = 0; c < numColors; c++) {
                if (colorCurves[c] != null && colorCurves[c].Any(w => w > 0.001f)) {
                    anyActive = true;
                    break;
                }
            }
            if (!anyActive) {
                return (float[])baseAudio.Clone();
            }

            int maxLen = baseAudio.Length;
            for (int c = 0; c < numColors; c++) {
                if (colorAudios[c] != null && colorAudios[c].Length > maxLen) {
                    maxLen = colorAudios[c].Length;
                }
            }

            float[] baseBuf = PadBuffer(baseAudio, maxLen);
            List<float[]> colorBufs = new List<float[]>(numColors);
            for (int c = 0; c < numColors; c++) {
                colorBufs.Add(PadBuffer(colorAudios[c] ?? baseAudio, maxLen));
            }

            var fft = new Fft(FFT_SIZE);
            float[] win = MakeHann(FFT_SIZE);
            float invN = 1.0f / FFT_SIZE;

            float[] output = new float[maxLen];
            float[] wsum = new float[maxLen];

            int totalFrames = (maxLen - FFT_SIZE) / HOP_SIZE + 1;
            if (totalFrames <= 0) return (float[])baseAudio.Clone();

            // Remember the original curve hop assumption (512 in caller) so curve indexing stays aligned
            const double callerHopSize = 512.0;

            bool usePhaseLocked = Preferences.Default.PhaseLocked;

            float[] reBase = new float[FFT_SIZE];
            float[] imBase = new float[FFT_SIZE];
            float[] reOut = new float[FFT_SIZE];
            float[] imOut = new float[FFT_SIZE];

            var reColors = new float[numColors][];
            var imColors = new float[numColors][];
            for (int c = 0; c < numColors; c++) {
                reColors[c] = new float[FFT_SIZE];
                imColors[c] = new float[FFT_SIZE];
            }

            for (int f = 0; f < totalFrames; f++) {
                int posBase = f * HOP_SIZE;
                double callerFramePos = f * (HOP_SIZE / callerHopSize);

                double sumWeights = 0;
                double[] weights = new double[numColors];
                for (int c = 0; c < numColors; c++) {
                    float r = SampleCurveLinear(colorCurves[c], callerFramePos);
                    weights[c] = Math.Clamp(r / 100.0, 0.0, 1.0);
                    sumWeights += weights[c];
                }

                // Bypass unmodulated frames
                if (sumWeights < BYPASS_RATIO) {
                    for (int i = 0; i < FFT_SIZE; i++) {
                        float ww = win[i] * win[i];
                        output[posBase + i] += baseBuf[posBase + i] * ww;
                        wsum[posBase + i] += ww;
                    }
                    continue;
                }

                if (sumWeights > 1.0) {
                    for (int c = 0; c < numColors; c++) weights[c] /= sumWeights;
                    sumWeights = 1.0;
                }
                double baseWeight = 1.0 - sumWeights;

                // Determine the dominant source for clean, echo-free phase locking
                int dominantIdx = -1; // -1 = baseAudio
                double dominantWeight = baseWeight;
                for (int c = 0; c < numColors; c++) {
                    if (weights[c] > dominantWeight) {
                        dominantWeight = weights[c];
                        dominantIdx = c;
                    }
                }

                Array.Clear(reBase, 0, FFT_SIZE);
                Array.Clear(imBase, 0, FFT_SIZE);
                for (int i = 0; i < FFT_SIZE; i++) reBase[i] = baseBuf[posBase + i] * win[i];
                fft.Direct(reBase, imBase);

                for (int c = 0; c < numColors; c++) {
                    if (weights[c] <= 1e-4) continue;
                    int posColor = posBase;
                    if (trackAnchors != null && baseAnchors != null && c < trackAnchors.Count && trackAnchors[c] != null) {
                        posColor = ResolveAnchoredPosition(posBase, maxLen, baseAnchors, trackAnchors[c]);
                    }
                    Array.Clear(reColors[c], 0, FFT_SIZE);
                    Array.Clear(imColors[c], 0, FFT_SIZE);
                    for (int i = 0; i < FFT_SIZE; i++) reColors[c][i] = colorBufs[c][posColor + i] * win[i];
                    fft.Direct(reColors[c], imColors[c]);
                }

                for (int k = 0; k < HALF; k++) {
                    double reB = reBase[k];
                    double imB = imBase[k];
                    double magBase = Math.Sqrt(reB * reB + imB * imB);

                    // Power-weighted magnitude blend preserves vocal body even when harmonics/transients aren't aligned
                    double linMag = baseWeight * magBase;
                    double powMag = baseWeight * magBase * magBase;

                    double reDom = reB;
                    double imDom = imB;
                    double magDom = magBase;

                    for (int c = 0; c < numColors; c++) {
                        if (weights[c] <= 1e-4) continue;
                        double reC = reColors[c][k];
                        double imC = imColors[c][k];
                        double magC = Math.Sqrt(reC * reC + imC * imC);

                        linMag += weights[c] * magC;
                        powMag += weights[c] * magC * magC;

                        if (c == dominantIdx) {
                            reDom = reC;
                            imDom = imC;
                            magDom = magC;
                        }
                    }

                    double rmsMag = Math.Sqrt(Math.Max(0.0, powMag));
                    // Gentle 50/50 mix of linear and RMS magnitude avoids both hollowing and harsh peaks
                    double magOut = 0.5 * linMag + 0.5 * rmsMag;

                    double reOutBin;
                    double imOutBin;

                    if (usePhaseLocked) {
                        // Lock strictly to the dominant source's phase to prevent comb-filtering and echoing
                        if (magDom > EPS) {
                            double scale = magOut / magDom;
                            reOutBin = reDom * scale;
                            imOutBin = imDom * scale;
                        } else if (magBase > EPS) {
                            double scale = magOut / magBase;
                            reOutBin = reB * scale;
                            imOutBin = imB * scale;
                        } else {
                            reOutBin = 0.0;
                            imOutBin = 0.0;
                        }
                    } else {
                        // Unlocked: blend unit-direction phase vectors with dominant fallback when cancelling
                        double sumRe = reB * baseWeight;
                        double sumIm = imB * baseWeight;
                        for (int c = 0; c < numColors; c++) {
                            if (weights[c] <= 1e-4) continue;
                            sumRe += reColors[c][k] * weights[c];
                            sumIm += imColors[c][k] * weights[c];
                        }
                        double sumMag = Math.Sqrt(sumRe * sumRe + sumIm * sumIm);
                        if (sumMag > EPS) {
                            double scale = magOut / sumMag;
                            reOutBin = sumRe * scale;
                            imOutBin = sumIm * scale;
                        } else if (magDom > EPS) {
                            double scale = magOut / magDom;
                            reOutBin = reDom * scale;
                            imOutBin = imDom * scale;
                        } else {
                            reOutBin = 0.0;
                            imOutBin = 0.0;
                        }
                    }

                    reOut[k] = (float)reOutBin;
                    imOut[k] = (k == 0 || k == HALF - 1) ? 0f : (float)imOutBin;

                    if (k > 0 && k < FFT_SIZE - k) {
                        reOut[FFT_SIZE - k] = reOut[k];
                        imOut[FFT_SIZE - k] = -imOut[k];
                    }
                }

                fft.Inverse(reOut, imOut);
                for (int i = 0; i < FFT_SIZE; i++) {
                    float w = win[i];
                    // Analysis already applied w, so synthesis applies a single w to match wsum += w * w
                    output[posBase + i] += reOut[i] * invN * w;
                    wsum[posBase + i] += w * w;
                }
            }

            const float steadyWsum = 1.5f;
            for (int i = 0; i < maxLen; i++) {
                if (wsum[i] >= 0.25f) {
                    output[i] /= wsum[i];
                } else if (wsum[i] > EPS) {
                    // At the very start/end where OLA lacks full coverage, fade cleanly
                    // from the unwindowed base sample to avoid 1/w division spikes because it pops off slay
                    float t = wsum[i] / 0.25f;
                    float morphed = output[i] / steadyWsum;
                    output[i] = baseBuf[i] * (1f - t) + morphed * t;
                } else {
                    output[i] = baseBuf[i];
                }
            }

            return output;
        }

        private static float SampleCurveLinear(float[] curve, double pos) {
            if (curve == null || curve.Length == 0) return 0f;
            if (pos <= 0) return curve[0];
            if (pos >= curve.Length - 1) return curve[^1];
            int idx = (int)Math.Floor(pos);
            double frac = pos - idx;
            return (float)(curve[idx] + frac * (curve[idx + 1] - curve[idx]));
        }

        private static int ResolveAnchoredPosition(int posBase, int maxLen, double[] anchorBase, double[] anchorTarget) {
            double tMs = posBase * 1000.0 / SAMPLE_RATE;
            double targetMs;
            if (tMs <= anchorBase[0]) targetMs = anchorTarget[0];
            else if (tMs >= anchorBase[^1]) targetMs = anchorTarget[^1];
            else {
                int idx = 0;
                while (idx < anchorBase.Length - 1 && anchorBase[idx + 1] < tMs) idx++;
                double span = anchorBase[idx + 1] - anchorBase[idx];
                double factor = span < 1e-9 ? 0 : (tMs - anchorBase[idx]) / span;
                targetMs = anchorTarget[idx] + factor * (anchorTarget[idx + 1] - anchorTarget[idx]);
            }
            return (int)Math.Clamp(targetMs * SAMPLE_RATE / 1000.0, 0, maxLen - FFT_SIZE);
        }

        private static float[] PadBuffer(float[] src, int length) {
            if (src.Length == length) return src;
            float[] b = new float[length];
            Array.Copy(src, b, Math.Min(src.Length, length));
            return b;
        }

        private static float[] MakeHann(int size) {
            var w = new float[size];
            for (int i = 0; i < size; i++) {
                w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / size)));
            }
            return w;
        }
    }
}

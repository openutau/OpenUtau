using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Classic {
    /// <summary>
    /// Selects optimal alternate oto indices across a note sequence using dynamic programming
    /// over WAV filename continuity and multi-phoneme chunk overlap.
    /// Instance-scoped so each phonemizer/track maintains its own phrase continuity state.
    /// </summary>
    public class AutoAltsSelector {
        private List<UNote> unotes = new();
        private UOto? runningOto = null;

        private class AltCandidate {
            public int Alt;
            public UOto? Oto;
            public string WavNorm = "";
            public string? PaddedWav;
            public bool IsPhonetic;
        }

        public void SetUp(UProject project, UTrack track) {
            runningOto = null;
            int trackNo = project.tracks.IndexOf(track);
            if (trackNo < 0 && track != null) {
                trackNo = track.TrackNo;
            }
            var part = project.parts.OfType<UVoicePart>()
                .FirstOrDefault(p => p.trackNo == trackNo)
                ?? project.parts.OfType<UVoicePart>().FirstOrDefault();

            unotes = part?.notes.OrderBy(n => n.position).ToList() ?? new List<UNote>();
        }

        public void Reset() {
            runningOto = null;
        }

        private (UNote? un, UNote? unNext) UNoteAt(int absPos) {
            if (unotes.Count == 0) return (null, null);
            var un = unotes.LastOrDefault(n => n.position <= absPos) ?? unotes[0];
            int idx = unotes.IndexOf(un);
            return (un, idx + 1 < unotes.Count ? unotes[idx + 1] : null);
        }

        private string GetPureAlias(string rawAlias, USinger singer) {
            if (string.IsNullOrWhiteSpace(rawAlias) || singer == null)
                return rawAlias ?? "";

            string cleanAlias = rawAlias;

            if (singer.Subbanks != null) {
                var suffixes = singer.Subbanks.Select(s => s.Suffix)
                    .Where(s => !string.IsNullOrEmpty(s)).Distinct().OrderByDescending(s => s.Length);
                foreach (var suffix in suffixes) {
                    if (cleanAlias.EndsWith(suffix)) {
                        cleanAlias = cleanAlias.Substring(0, cleanAlias.Length - suffix.Length);
                        break;
                    }
                }

                var prefixes = singer.Subbanks.Select(s => s.Prefix)
                    .Where(s => !string.IsNullOrEmpty(s)).Distinct().OrderByDescending(s => s.Length);
                foreach (var prefix in prefixes) {
                    if (cleanAlias.StartsWith(prefix)) {
                        cleanAlias = cleanAlias.Substring(prefix.Length);
                        break;
                    }
                }
            }
            cleanAlias = Regex.Replace(cleanAlias, @"\s*\d+$", "");

            return cleanAlias.Trim();
        }

        private bool TryGetMappedOtoAnyFormat(USinger singer, string baseAlias, int alt, int tone, string color, out UOto? testOto) {
            testOto = null;
            var formats = alt == 0
                ? new[] { baseAlias }
                : new[] { $"{baseAlias}{alt}" };

            foreach (var format in formats) {
                if (singer.TryGetMappedOto(format, tone, color, out testOto)) {
                    return true;
                }
            }
            return false;
        }

        private string FormatForChunking(string cleanAlias) {
            if (string.IsNullOrEmpty(cleanAlias)) return "";
            string pure = cleanAlias.ToLower();
            pure = pure.Replace("-", "").Trim();
            pure = pure.Replace(" ", "_");
            while (pure.Contains("__")) pure = pure.Replace("__", "_");
            return pure;
        }

        private string MergeChunks(string left, string right) {
            if (string.IsNullOrEmpty(left)) return right;
            if (string.IsNullOrEmpty(right)) return left;

            var lParts = left.Split('_');
            var rParts = right.Split('_');

            if (lParts.Length > 0 && rParts.Length > 0 && lParts.Last() == rParts.First()) {
                return left + "_" + string.Join("_", rParts.Skip(1));
            }

            return left + "_" + right;
        }

        private List<AltCandidate> GetCandidates(string cleanAlias, USinger singer, int tone, string color) {
            var list = new List<AltCandidate>();
            string baseAlias = cleanAlias;

            for (int alt = 0; alt < 25; alt++) {
                if (TryGetMappedOtoAnyFormat(singer, baseAlias, alt, tone, color, out var oto)) {
                    string wav = oto.File;
                    if (string.IsNullOrEmpty(wav)) continue;

                    string norm = Path.GetFileNameWithoutExtension(wav).ToLower()
                        .Replace("-", "").Trim().Replace(" ", "_");
                    while (norm.Contains("__")) norm = norm.Replace("__", "_");

                    list.Add(new AltCandidate {
                        Alt = alt,
                        Oto = oto,
                        WavNorm = norm,
                        PaddedWav = $"_{norm}_",
                        IsPhonetic = norm.Any(char.IsLetter)
                    });
                }
            }

            if (list.Count == 0 && TryGetMappedOtoAnyFormat(singer, baseAlias, 0, tone, color, out var defaultOto)) {
                list.Add(new AltCandidate { Alt = 0, Oto = defaultOto, WavNorm = "", PaddedWav = "", IsPhonetic = false });
            }

            if (list.Count == 0) {
                list.Add(new AltCandidate { Alt = 0, Oto = null, WavNorm = "", PaddedWav = "", IsPhonetic = false });
            }

            return list;
        }

        private int ScoreTransition(AltCandidate? curr, AltCandidate? prev, string currChunk, string prevChunk) {
            if (curr == null) return 0;
            int score = 0;

            if (!string.IsNullOrEmpty(curr.PaddedWav) && !string.IsNullOrEmpty(currChunk)) {
                if (curr.PaddedWav.Contains($"_{currChunk}_")) score += 30;
            }

            if (prev != null && !string.IsNullOrEmpty(prev.Oto?.File) && !string.IsNullOrEmpty(curr.Oto?.File)) {
                if (string.Equals(curr.Oto.File, prev.Oto.File, StringComparison.OrdinalIgnoreCase)) {
                    score += curr.IsPhonetic ? 150 : 250;
                }
            }

            if (!string.IsNullOrEmpty(prevChunk) && !string.IsNullOrEmpty(currChunk)) {
                string backwardOverlap = MergeChunks(prevChunk, currChunk);
                if (!string.IsNullOrEmpty(backwardOverlap)) {
                    if (curr.PaddedWav != null && curr.PaddedWav.Contains($"_{backwardOverlap}_")) score += 180;
                    if (prev?.PaddedWav != null && prev.PaddedWav.Contains($"_{backwardOverlap}_")) score += 180;
                }
            }

            if (!string.IsNullOrEmpty(prevChunk) && curr.PaddedWav != null && curr.PaddedWav.Contains($"_{prevChunk}_")) score += 40;
            if (!string.IsNullOrEmpty(currChunk) && prev?.PaddedWav != null && prev.PaddedWav.Contains($"_{currChunk}_")) score += 40;

            return score;
        }

        /// <summary>
        /// Resolves alternate indices in place inside <paramref name="attrList"/> before
        /// SyllableBasedPhonemizer calculates timing, preutter, overlap, and layout.
        /// Values of <see cref="Phonemizer.PhonemeAttributes.alternate"/> that are null or negative
        /// (e.g. <see cref="Phonemizer.AutoAlternate"/>) use automatic selection;
        /// values &gt;= 0 lock to that manual alternate (0 = unnumbered base alias).
        /// </summary>
        public void SyncAttributes(
            USinger? singer,
            Phonemizer.Note[] notes,
            List<string> phonemeSymbols,
            int startIndex,
            List<Phonemizer.PhonemeAttributes> attrList,
            Func<Phonemizer.Note, string[]?> getSymbols) {
            if (singer == null || !singer.Loaded || phonemeSymbols.Count == 0 || notes == null || notes.Length == 0) return;

            int tone = notes[0].tone;
            int n = phonemeSymbols.Count;

            var (curUN, nextUN) = UNoteAt(notes[0].position);
            int curIdx = curUN != null ? unotes.IndexOf(curUN) : -1;
            var prevUN = curIdx > 0 ? unotes[curIdx - 1] : null;

            int noteStartPos = notes[0].position;
            int noteEndPos = notes.Last().position + notes.Last().duration;

            bool isPhraseStart = prevUN == null || noteStartPos > (prevUN.position + prevUN.duration + 10);
            bool isPhraseEnd = nextUN == null || nextUN.position > (noteEndPos + 10);

            if (isPhraseStart) {
                runningOto = null;
            }

            string[] cleanAliases = new string[n];
            string[] chunks = new string[n];
            List<AltCandidate>[] candidatesPerPhoneme = new List<AltCandidate>[n];

            for (int i = 0; i < n; i++) {
                int globalIdx = startIndex + i;
                var attr = attrList.FirstOrDefault(a => a.index == globalIdx);

                cleanAliases[i] = GetPureAlias(phonemeSymbols[i], singer);
                chunks[i] = FormatForChunking(cleanAliases[i]);

                string color = attr.voiceColor ?? "";
                int shiftTone = tone + (attr.toneShift ?? 0);

                bool isManual = attr.alternate.HasValue && attr.alternate.Value >= 0;
                if (isManual) {
                    if (TryGetMappedOtoAnyFormat(singer, cleanAliases[i], attr.alternate!.Value, shiftTone, color, out var manualOto)) {
                        string norm = Path.GetFileNameWithoutExtension(manualOto.File ?? "").ToLower()
                            .Replace("-", "").Trim().Replace(" ", "_");
                        while (norm.Contains("__")) norm = norm.Replace("__", "_");

                        candidatesPerPhoneme[i] = new List<AltCandidate> {
                            new AltCandidate {
                                Alt = attr.alternate.Value,
                                Oto = manualOto,
                                WavNorm = norm,
                                PaddedWav = $"_{norm}_",
                                IsPhonetic = norm.Any(char.IsLetter)
                            }
                        };
                    } else {
                        // Never fall back to auto-selection when the user manually locked ALT (>= 0).
                        candidatesPerPhoneme[i] = new List<AltCandidate> {
                            new AltCandidate {
                                Alt = attr.alternate.Value,
                                Oto = null,
                                WavNorm = "",
                                PaddedWav = "",
                                IsPhonetic = false
                            }
                        };
                    }
                } else {
                    candidatesPerPhoneme[i] = GetCandidates(cleanAliases[i], singer, shiftTone, color);
                }
            }

            AltCandidate? initialPrev = null;
            string initialPrevChunk = "";
            if (!isPhraseStart && runningOto != null) {
                string norm = Path.GetFileNameWithoutExtension(runningOto.File ?? "").ToLower()
                    .Replace("-", "").Trim().Replace(" ", "_");
                while (norm.Contains("__")) norm = norm.Replace("__", "_");

                initialPrev = new AltCandidate {
                    Alt = 0,
                    Oto = runningOto,
                    WavNorm = norm,
                    PaddedWav = $"_{norm}_",
                    IsPhonetic = norm.Any(char.IsLetter)
                };
                initialPrevChunk = FormatForChunking(GetPureAlias(runningOto.Alias, singer));
            }

            List<AltCandidate>? nextNoteCandidates = null;
            string nextNoteChunk = "";
            if (!isPhraseEnd && nextUN != null) {
                var nextSymbols = getSymbols(new Phonemizer.Note { lyric = nextUN.lyric, tone = nextUN.tone });
                if (nextSymbols != null && nextSymbols.Length > 0) {
                    string nextFirstClean = GetPureAlias(nextSymbols[0], singer);
                    nextNoteChunk = FormatForChunking(nextFirstClean);
                    nextNoteCandidates = GetCandidates(nextFirstClean, singer, nextUN.tone, "");
                }
            }

            int[][] dp = new int[n][];
            int[][] parent = new int[n][];
            for (int i = 0; i < n; i++) {
                dp[i] = new int[candidatesPerPhoneme[i].Count];
                parent[i] = new int[candidatesPerPhoneme[i].Count];
            }

            for (int c = 0; c < candidatesPerPhoneme[0].Count; c++) {
                dp[0][c] = ScoreTransition(candidatesPerPhoneme[0][c], initialPrev, chunks[0], initialPrevChunk);
                parent[0][c] = -1;
            }

            for (int i = 1; i < n; i++) {
                for (int currIdx = 0; currIdx < candidatesPerPhoneme[i].Count; currIdx++) {
                    var curr = candidatesPerPhoneme[i][currIdx];
                    int maxScore = int.MinValue;
                    int bestParent = 0;
                    for (int prevIdx = 0; prevIdx < candidatesPerPhoneme[i - 1].Count; prevIdx++) {
                        int total = dp[i - 1][prevIdx] + ScoreTransition(curr, candidatesPerPhoneme[i - 1][prevIdx], chunks[i], chunks[i - 1]);
                        if (total > maxScore) {
                            maxScore = total;
                            bestParent = prevIdx;
                        }
                    }
                    dp[i][currIdx] = maxScore;
                    parent[i][currIdx] = bestParent;
                }
            }

            if (nextNoteCandidates != null && nextNoteCandidates.Count > 0) {
                for (int c = 0; c < candidatesPerPhoneme[n - 1].Count; c++) {
                    var curr = candidatesPerPhoneme[n - 1][c];
                    int bestNextBonus = 0;
                    foreach (var nextCand in nextNoteCandidates) {
                        int forwardScore = ScoreTransition(nextCand, curr, nextNoteChunk, chunks[n - 1]);
                        if (forwardScore > bestNextBonus) {
                            bestNextBonus = forwardScore;
                        }
                    }
                    dp[n - 1][c] += bestNextBonus;
                }
            }

            int bestEndIdx = 0;
            int highestFinalScore = int.MinValue;
            for (int c = 0; c < candidatesPerPhoneme[n - 1].Count; c++) {
                if (dp[n - 1][c] > highestFinalScore) {
                    highestFinalScore = dp[n - 1][c];
                    bestEndIdx = c;
                }
            }

            int[] optimalAltIndices = new int[n];
            int currTrackIdx = bestEndIdx;
            for (int i = n - 1; i >= 0; i--) {
                optimalAltIndices[i] = currTrackIdx;
                currTrackIdx = parent[i][currTrackIdx];
            }

            for (int i = 0; i < n; i++) {
                int globalIdx = startIndex + i;
                int existingIdx = attrList.FindIndex(a => a.index == globalIdx);
                var attr = existingIdx >= 0 ? attrList[existingIdx] : new Phonemizer.PhonemeAttributes { index = globalIdx };

                var candidates = candidatesPerPhoneme[i];
                int pickIdx = optimalAltIndices[i];
                if (pickIdx < 0 || pickIdx >= candidates.Count) {
                    pickIdx = 0;
                }

                bool isManual = attr.alternate.HasValue && attr.alternate.Value >= 0;
                if (candidates.Count > 0) {
                    var chosenCandidate = candidates[pickIdx];
                    if (!isManual) {
                        attr.alternate = chosenCandidate.Alt > 0 ? chosenCandidate.Alt : (int?)null;
                    }

                    if (chosenCandidate.Oto != null) {
                        runningOto = chosenCandidate.Oto;
                    }
                }

                if (existingIdx >= 0) attrList[existingIdx] = attr;
                else attrList.Add(attr);
            }

            if (isPhraseEnd) {
                runningOto = null;
            }
        }

        /// <summary>
        /// Runs auto-alt selection across all phonemized note groups returned by a phonemizer.
        /// Any phoneme whose ALT attribute is null or negative (AutoAlternate) gets the optimal
        /// alternate index scored for WAV/chunk continuity and written to its expressions list.
        /// Phonemes with manual ALT >= 0 (including explicit 0) are locked to that manual alternate.
        /// </summary>
        public void ApplyToResult(
            USinger singer,
            Phonemizer.Note[][] notes,
            List<Phonemizer.Phoneme[]> result,
            int? parentAlternate = null,
            UProject? project = null,
            UTrack? track = null,
            UVoicePart? part = null,
            OpenUtau.Core.Doc.VoicePartDoc? partDoc = null,
            TimeAxis? timeAxis = null) {
            if (singer == null || !singer.Loaded || notes == null || result == null) {
                return;
            }
            runningOto = null;
            int count = Math.Min(notes.Length, result.Count);

            for (int noteIdx = 0; noteIdx < count; noteIdx++) {
                var noteGroup = notes[noteIdx];
                var phonemes = result[noteIdx];
                if (noteGroup == null || noteGroup.Length == 0 || phonemes == null || phonemes.Length == 0) {
                    continue;
                }
                if (phonemes.Any(p => p.error != null)) {
                    runningOto = null;
                    continue;
                }

                int noteStartPos = noteGroup[0].position;
                int noteEndPos = noteGroup.Last().position + noteGroup.Last().duration;
                bool isPhraseStart = noteIdx == 0 || notes[noteIdx - 1] == null || notes[noteIdx - 1].Length == 0
                    || noteStartPos > (notes[noteIdx - 1].Last().position + notes[noteIdx - 1].Last().duration + 10);
                bool isPhraseEnd = noteIdx == count - 1 || notes[noteIdx + 1] == null || notes[noteIdx + 1].Length == 0
                    || notes[noteIdx + 1][0].position > (noteEndPos + 10);

                if (isPhraseStart) {
                    runningOto = null;
                }

                int n = phonemes.Length;
                int tone = noteGroup[0].tone;
                var attrs = noteGroup[0].phonemeAttributes;

                string[] cleanAliases = new string[n];
                string[] chunks = new string[n];
                bool[] isManualArr = new bool[n];
                string[] colors = new string[n];
                int[] shiftTones = new int[n];
                List<AltCandidate>[] candidatesPerPhoneme = new List<AltCandidate>[n];

                for (int i = 0; i < n; i++) {
                    int pIndex = phonemes[i].index ?? i;
                    Phonemizer.PhonemeAttributes attr = default;
                    bool hasAttr = false;
                    if (attrs != null) {
                        for (int a = 0; a < attrs.Length; a++) {
                            if (attrs[a].index == pIndex) {
                                attr = attrs[a];
                                hasAttr = true;
                                break;
                            }
                        }
                    }

                    cleanAliases[i] = GetPureAlias(phonemes[i].phoneme, singer);
                    chunks[i] = FormatForChunking(cleanAliases[i]);

                    string color = hasAttr ? (attr.voiceColor ?? "") : "";
                    int shiftTone = tone + (hasAttr ? (attr.toneShift ?? 0) : 0);
                    colors[i] = color;
                    shiftTones[i] = shiftTone;

                    int? effectiveAlt = (hasAttr && attr.alternate.HasValue) ? attr.alternate : parentAlternate;
                    if (partDoc != null) {
                        for (int k = 0; k < partDoc.Notes.Length; k++) {
                            var nd = partDoc.Notes[k];
                            if (nd.Position == noteStartPos) {
                                var exps = nd.PhonemeExpressions;
                                for (int e = 0; e < exps.Length; e++) {
                                    if (exps[e].Abbr == Core.Format.Ustx.ALT && exps[e].Index == pIndex) {
                                        effectiveAlt = (int)exps[e].Value;
                                        break;
                                    }
                                }
                                break;
                            }
                        }
                    }
                    bool isManual = effectiveAlt.HasValue && effectiveAlt.Value >= 0;
                    isManualArr[i] = isManual;

                    if (isManual) {
                        if (TryGetMappedOtoAnyFormat(singer, cleanAliases[i], effectiveAlt!.Value, shiftTone, color, out var manualOto)) {
                            string norm = Path.GetFileNameWithoutExtension(manualOto.File ?? "").ToLower()
                                .Replace("-", "").Trim().Replace(" ", "_");
                            while (norm.Contains("__")) norm = norm.Replace("__", "_");

                            candidatesPerPhoneme[i] = new List<AltCandidate> {
                                new AltCandidate {
                                    Alt = effectiveAlt.Value,
                                    Oto = manualOto,
                                    WavNorm = norm,
                                    PaddedWav = $"_{norm}_",
                                    IsPhonetic = norm.Any(char.IsLetter)
                                }
                            };
                        } else {
                            // Never fall back to auto-selection when the user manually locked ALT (>= 0).
                            candidatesPerPhoneme[i] = new List<AltCandidate> {
                                new AltCandidate {
                                    Alt = effectiveAlt.Value,
                                    Oto = null,
                                    WavNorm = "",
                                    PaddedWav = "",
                                    IsPhonetic = false
                                }
                            };
                        }
                    } else {
                        candidatesPerPhoneme[i] = GetCandidates(cleanAliases[i], singer, shiftTone, color);
                    }
                }

                AltCandidate? initialPrev = null;
                string initialPrevChunk = "";
                if (!isPhraseStart && runningOto != null) {
                    string norm = Path.GetFileNameWithoutExtension(runningOto.File ?? "").ToLower()
                        .Replace("-", "").Trim().Replace(" ", "_");
                    while (norm.Contains("__")) norm = norm.Replace("__", "_");

                    initialPrev = new AltCandidate {
                        Alt = 0,
                        Oto = runningOto,
                        WavNorm = norm,
                        PaddedWav = $"_{norm}_",
                        IsPhonetic = norm.Any(char.IsLetter)
                    };
                    initialPrevChunk = FormatForChunking(GetPureAlias(runningOto.Alias, singer));
                }

                List<AltCandidate>? nextNoteCandidates = null;
                string nextNoteChunk = "";
                if (!isPhraseEnd && result[noteIdx + 1] != null && result[noteIdx + 1].Length > 0 && result[noteIdx + 1][0].error == null) {
                    string nextFirstClean = GetPureAlias(result[noteIdx + 1][0].phoneme, singer);
                    nextNoteChunk = FormatForChunking(nextFirstClean);
                    nextNoteCandidates = GetCandidates(nextFirstClean, singer, notes[noteIdx + 1][0].tone, "");
                }

                int[][] dp = new int[n][];
                int[][] parent = new int[n][];
                for (int i = 0; i < n; i++) {
                    dp[i] = new int[candidatesPerPhoneme[i].Count];
                    parent[i] = new int[candidatesPerPhoneme[i].Count];
                }

                for (int c = 0; c < candidatesPerPhoneme[0].Count; c++) {
                    dp[0][c] = ScoreTransition(candidatesPerPhoneme[0][c], initialPrev, chunks[0], initialPrevChunk);
                    parent[0][c] = -1;
                }

                for (int i = 1; i < n; i++) {
                    for (int currIdx = 0; currIdx < candidatesPerPhoneme[i].Count; currIdx++) {
                        var curr = candidatesPerPhoneme[i][currIdx];
                        int maxScore = int.MinValue;
                        int bestParent = 0;
                        for (int prevIdx = 0; prevIdx < candidatesPerPhoneme[i - 1].Count; prevIdx++) {
                            int total = dp[i - 1][prevIdx] + ScoreTransition(curr, candidatesPerPhoneme[i - 1][prevIdx], chunks[i], chunks[i - 1]);
                            if (total > maxScore) {
                                maxScore = total;
                                bestParent = prevIdx;
                            }
                        }
                        dp[i][currIdx] = maxScore;
                        parent[i][currIdx] = bestParent;
                    }
                }

                if (nextNoteCandidates != null && nextNoteCandidates.Count > 0) {
                    for (int c = 0; c < candidatesPerPhoneme[n - 1].Count; c++) {
                        var curr = candidatesPerPhoneme[n - 1][c];
                        int bestNextBonus = 0;
                        foreach (var nextCand in nextNoteCandidates) {
                            int forwardScore = ScoreTransition(nextCand, curr, nextNoteChunk, chunks[n - 1]);
                            if (forwardScore > bestNextBonus) {
                                bestNextBonus = forwardScore;
                            }
                        }
                        dp[n - 1][c] += bestNextBonus;
                    }
                }

                int bestEndIdx = 0;
                int highestFinalScore = int.MinValue;
                for (int c = 0; c < candidatesPerPhoneme[n - 1].Count; c++) {
                    if (dp[n - 1][c] > highestFinalScore) {
                        highestFinalScore = dp[n - 1][c];
                        bestEndIdx = c;
                    }
                }

                int[] optimalAltIndices = new int[n];
                int currTrackIdx = bestEndIdx;
                for (int i = n - 1; i >= 0; i--) {
                    optimalAltIndices[i] = currTrackIdx;
                    currTrackIdx = parent[i][currTrackIdx];
                }

                for (int i = 0; i < n; i++) {
                    var candidates = candidatesPerPhoneme[i];
                    int pickIdx = optimalAltIndices[i];
                    if (pickIdx < 0 || pickIdx >= candidates.Count) {
                        pickIdx = 0;
                    }

                    if (candidates.Count > 0) {
                        var chosenCandidate = candidates[pickIdx];
                        var p = phonemes[i];
                        bool changed = false;
                        if (chosenCandidate.Oto != null && !string.IsNullOrEmpty(chosenCandidate.Oto.Alias)) {
                            if (!isManualArr[i] || p.phoneme != chosenCandidate.Oto.Alias) {
                                if (timeAxis != null && !string.Equals(p.phoneme, chosenCandidate.Oto.Alias, StringComparison.Ordinal)) {
                                    if (singer.TryGetMappedOto(p.phoneme, shiftTones[i], colors[i], out var oldOto) && oldOto != null) {
                                        double preutterDeltaMs = chosenCandidate.Oto.Preutter - oldOto.Preutter;
                                        if (Math.Abs(preutterDeltaMs) > 0.01) {
                                            double posMs = timeAxis.TickPosToMsPos(p.position);
                                            p.position = timeAxis.MsPosToTickPos(posMs - preutterDeltaMs);
                                        }
                                    }
                                }
                                p.phoneme = chosenCandidate.Oto.Alias;
                                changed = true;
                            }
                        }
                        if (!isManualArr[i]) {
                            p.expressions ??= new List<Phonemizer.PhonemeExpression>();
                            int expIdx = p.expressions.FindIndex(e => e.abbr == Core.Format.Ustx.ALT);
                            var exp = new Phonemizer.PhonemeExpression {
                                abbr = Core.Format.Ustx.ALT,
                                value = chosenCandidate.Alt
                            };
                            if (expIdx >= 0) p.expressions[expIdx] = exp;
                            else p.expressions.Add(exp);
                            changed = true;
                        }
                        if (changed) {
                            phonemes[i] = p;
                        }

                        if (chosenCandidate.Oto != null) {
                            runningOto = chosenCandidate.Oto;
                        }
                    }
                }

                if (isPhraseEnd) {
                    runningOto = null;
                }
            }
        }
    }
}

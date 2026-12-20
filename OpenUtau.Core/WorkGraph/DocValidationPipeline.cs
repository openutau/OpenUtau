using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using OpenUtau.Api;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.WorkGraph {
    internal sealed class RawPhonemeEntry {
        public Guid NoteId;
        public int PhonemeIndex;
        public int RawPosition;
        public string RawPhoneme = string.Empty;
        public Exception? ErrorException;
        public ImmutableArray<NoteExpressionDoc> PhonemizerExpressions = ImmutableArray<NoteExpressionDoc>.Empty;
    }

    internal sealed class PartPhonemeState {
        public long NotesTimestamp;
        public long PhonemesTimestamp;
        public PhonemizerResponse? PendingResponse;
        public RawPhonemeEntry[] RawPhonemes = Array.Empty<RawPhonemeEntry>();
        public bool PhonemesUpToDate => NotesTimestamp == PhonemesTimestamp;
    }

    /// <summary>
    /// Pure <see cref="ProjectDoc"/>-driven validation pipeline: builds <see cref="PhonemizerRequest"/>s,
    /// validates phonemes into <see cref="LivePhonemeSnapshot"/>, and builds <see cref="PhraseSource"/>s
    /// into <see cref="WorkGraphEngine"/>.
    /// </summary>
    internal static class DocValidationPipeline {
        private static readonly Regex PhoneticHintPattern = new Regex(@"\[(.*)\]", RegexOptions.Compiled);
        private static long nextPhonemizeTimestamp;

        [ThreadStatic]
        private static List<Phonemizer.PhonemeAttributes>? attributesBuffer;

        public static void ValidateProject(
                WorkGraphEngine workGraph, ProjectSession session, ProjectDoc doc, ValidateOptions options) {
            ArgumentNullException.ThrowIfNull(workGraph);
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(doc);

            // Ensure referenced singers are loaded and reflected in SingerSnapshotStore.
            for (int i = 0; i < doc.Tracks.Length; i++) {
                var track = doc.Tracks[i];
                if (string.IsNullOrEmpty(track.SingerId)) {
                    continue;
                }
                var singer = SingerManager.Inst.GetSinger(track.SingerId);
                if (singer != null && singer.Found) {
                    if (!singer.Loaded) {
                        singer.EnsureLoaded();
                    }
                    session.Singers.GetOrCapture(singer);
                }
            }

            Guid? targetPartId = options.TargetPartId;
            for (int i = 0; i < doc.Parts.Length; i++) {
                if (targetPartId != null && doc.Parts[i].Id != targetPartId.Value) {
                    continue;
                }
                if (doc.Parts[i] is WavePartDoc wavePart) {
                    workGraph.EnsureWaveLoaded(wavePart);
                }
                if (doc.Parts[i] is not VoicePartDoc voicePart) {
                    continue;
                }
                var track = doc.GetTrackByNo(voicePart.TrackNo);
                if (track == null) {
                    continue;
                }
                ValidateVoicePart(workGraph, session, doc, track, voicePart, options);
            }
        }

        public static void ValidateVoicePart(
                WorkGraphEngine workGraph, ProjectSession session, ProjectDoc doc,
                TrackDoc track, VoicePartDoc part, ValidateOptions options) {
            var singer = !string.IsNullOrEmpty(track.SingerId)
                ? SingerManager.Inst.GetSinger(track.SingerId)
                : null;
            var singerSnap = singer != null ? session.Singers.GetOrCapture(singer) : null;
            var layout = workGraph.GetOrBuildNoteLayout(doc, part.Id, singerSnap);
            if (layout == null) {
                return;
            }
            var state = workGraph.GetOrCreatePartState(part.Id);

            if (!options.SkipPhonemizer) {
                var request = BuildPhonemizerRequest(doc, track, part, layout, singer);
                state.NotesTimestamp = request.timestamp;
                workGraph.SchedulePhonemize(request, OnPhonemizerResponse);
            }

            var resp = Interlocked.Exchange(ref state.PendingResponse, null);
            if (resp != null && resp.timestamp == state.NotesTimestamp) {
                ApplyResponseToState(doc, track, part, state, resp);
            }

            if (!options.SkipPhoneme) {
                var snapshot = ValidatePhonemes(doc, track, part, layout, singer, state.RawPhonemes);
                workGraph.PublishLivePhonemes(part.Id, snapshot);
            }

            if (!state.PhonemesUpToDate) {
                ClearLivePhrases(workGraph, session, part.Id);
                return;
            }

            long generation = session.NextPhraseGeneration();
            workGraph.TryGetLivePhonemes(part.Id, out var live);
            var source = PhraseSource.FromDoc(doc, track, part, layout, live, generation);
            if (source == null) {
                ClearLivePhrases(workGraph, session, part.Id);
                return;
            }
            workGraph.MarkPhraseBuildPending(part.Id, generation);
            if (workGraph.SchedulePhraseBuild(source, OnPhraseBuildCompleted)) {
                return;
            }
            // No background DocWorker (headless unit tests): build inline.
            try {
                ApplyPhraseSourceResult(workGraph, source, source.BuildPhrases());
            } catch (Exception e) {
                Log.Error(e, "Failed to build phrase source {part}", part.Id);
                ApplyPhraseSourceResult(workGraph, source, null);
            }
        }

        private static void OnPhonemizerResponse(PhonemizerResponse response) {
            var session = AppSession.Current;
            var workGraph = session.WorkGraph;
            var doc = DocManager.Inst.ProjectDoc;
            if (doc.TryGetVoicePart(response.partId, out _)) {
                var state = workGraph.GetOrCreatePartState(response.partId);
                if (response.timestamp != Volatile.Read(ref state.NotesTimestamp)) {
                    return;
                }
                Volatile.Write(ref state.PendingResponse, response);
                workGraph.ValidateProject(doc, new ValidateOptions {
                    SkipTiming = true,
                    PartId = response.partId,
                    SkipPhonemizer = true,
                });
            }
            DocManager.Inst.ExecuteCmd(new PhonemizedNotification(response.partId));
        }

        private static void OnPhraseBuildCompleted(PhraseSource source, RenderPhrase[]? phrases) {
            var workGraph = AppSession.Current.WorkGraph;
            if (!DocManager.Inst.ProjectDoc.TryGetVoicePart(source.PartId, out _)) {
                workGraph.MarkPhraseBuildCompleted(source.PartId, source.Generation);
                return;
            }
            ApplyPhraseSourceResult(workGraph, source, phrases);
        }

        internal static void ApplyPhraseSourceResult(WorkGraphEngine workGraph, PhraseSource source, RenderPhrase[]? phrases) {
            ImmutableArray<RenderPhrase>? array = phrases != null
                ? ImmutableArray.Create(phrases)
                : null;
            if (!workGraph.TryPublishRenderPhrases(source.PartId, source.Generation, array, cancelPending: false)) {
                return;
            }
            workGraph.MarkPhraseBuildCompleted(source.PartId, source.Generation);
            if (DocManager.Inst.HasUiHost) {
                RenderView.Inst.InvalidateAll();
            }
        }

        private static void ClearLivePhrases(WorkGraphEngine workGraph, ProjectSession session, Guid partId) {
            long gen = session.NextPhraseGeneration();
            workGraph.TryPublishRenderPhrases(partId, gen, null, cancelPending: true);
            workGraph.MarkPhraseBuildCompleted(partId, gen);
        }

        private static PhonemizerRequest BuildPhonemizerRequest(
                ProjectDoc doc, TrackDoc track, VoicePartDoc part, PartNoteLayout layout, USinger? singer) {
            var groups = new List<Phonemizer.Note[]>();
            var noteIndexes = new List<int>();
            var notePhonemizerOverrides = new List<string?>();
            string[]? voiceColors = ResolveVoiceColors(singer, track);

            int count = part.Notes.Length;
            for (int i = 0; i < count; i++) {
                var entry = layout.Entries[i];
                if (entry.OverlapError || entry.ExtendsIndex >= 0) {
                    continue;
                }
                var group = new List<Phonemizer.Note> {
                    ToPhonemizerNote(part.Notes[i], entry, part.Position, voiceColors)
                };
                int nextIdx = entry.NextIndex;
                while (nextIdx >= 0 && nextIdx < count && layout.Entries[nextIdx].ExtendsIndex == i) {
                    group.Add(ToPhonemizerNote(part.Notes[nextIdx], layout.Entries[nextIdx], part.Position, voiceColors));
                    nextIdx = layout.Entries[nextIdx].NextIndex;
                }
                groups.Add(group.ToArray());
                noteIndexes.Add(i);
                var noteOverride = part.Notes[i].PhonemizerOverride;
                notePhonemizerOverrides.Add(string.IsNullOrEmpty(noteOverride) ? null : noteOverride);
            }

            return new PhonemizerRequest {
                singer = singer,
                partId = part.Id,
                timestamp = Interlocked.Increment(ref nextPhonemizeTimestamp),
                noteIndexes = noteIndexes.ToArray(),
                notes = groups.ToArray(),
                trackId = track.Id,
                trackNo = track.TrackNo,
                trackPhonemizerId = track.PhonemizerName,
                trackPrePhonemizerId = track.PrePhonemizerName,
                notePhonemizerOverrides = notePhonemizerOverrides.ToArray(),
                timeAxis = doc.TimeAxis.CloneTimeAxis(),
                doc = doc,
            };
        }

        private static Phonemizer.Note ToPhonemizerNote(
                NoteDoc note, NoteLayoutEntry entry, int partPosition, string[]? voiceColors) {
            string? phoneticHint = null;
            string lrc = PhoneticHintPattern.Replace(note.Lyric, match => {
                phoneticHint = match.Groups[1].Value;
                return "";
            });
            var buffer = attributesBuffer ??= new List<Phonemizer.PhonemeAttributes>();
            buffer.Clear();
            var exps = note.PhonemeExpressions;
            for (int i = 0; i < exps.Length; i++) {
                var exp = exps[i];
                if (exp.Index == null) {
                    continue;
                }
                if (exp.Abbr != Format.Ustx.VEL &&
                    exp.Abbr != Format.Ustx.ALT &&
                    exp.Abbr != Format.Ustx.CLR &&
                    exp.Abbr != Format.Ustx.SHFT) {
                    continue;
                }
                int expIndex = exp.Index.Value;
                int posInBuffer = -1;
                for (int b = 0; b < buffer.Count; b++) {
                    if (buffer[b].index == expIndex) {
                        posInBuffer = b;
                        break;
                    }
                }
                if (posInBuffer < 0) {
                    posInBuffer = buffer.Count;
                    buffer.Add(new Phonemizer.PhonemeAttributes { index = expIndex });
                }
                var attr = buffer[posInBuffer];
                attr.index = expIndex;
                if (exp.Abbr == Format.Ustx.VEL) {
                    attr.consonantStretchRatio = Math.Pow(2, 1.0 - exp.Value / 100.0);
                } else if (exp.Abbr == Format.Ustx.ALT && exp.Value != 0) {
                    attr.alternate = (int)exp.Value;
                } else if (exp.Abbr == Format.Ustx.CLR && voiceColors != null) {
                    int optionIdx = (int)exp.Value;
                    if (optionIdx >= 0 && optionIdx < voiceColors.Length) {
                        attr.voiceColor = voiceColors[optionIdx];
                    }
                } else if (exp.Abbr == Format.Ustx.SHFT) {
                    attr.toneShift = (int)exp.Value;
                }
                buffer[posInBuffer] = attr;
            }
            var attributes = buffer.ToArray();
            buffer.Clear();
            return new Phonemizer.Note {
                lyric = lrc.Trim(),
                phoneticHint = phoneticHint?.Trim(),
                tone = note.Tone,
                position = partPosition + note.Position,
                duration = entry.ClampedDuration,
                phonemeAttributes = attributes,
            };
        }

        private static void ApplyResponseToState(
                ProjectDoc doc, TrackDoc track, VoicePartDoc part,
                PartPhonemeState state, PhonemizerResponse resp) {
            var entries = new List<RawPhonemeEntry>();
            var seenIndexes = new HashSet<(Guid, int)>();
            for (int i = 0; i < resp.phonemes.Length; i++) {
                int noteIdx = resp.noteIndexes[i];
                if (noteIdx < 0 || noteIdx >= part.Notes.Length) {
                    continue;
                }
                var note = part.Notes[noteIdx];
                for (int j = 0; j < resp.phonemes[i].Length; j++) {
                    var rp = resp.phonemes[i][j];
                    int pIndex = rp.index ?? j;
                    if (!seenIndexes.Add((note.Id, pIndex))) {
                        try {
                            throw new ArgumentException("Duplicate phoneme index.");
                        } catch (Exception e) {
                            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                            continue;
                        }
                    }
                    ImmutableArray<NoteExpressionDoc> phExps = ImmutableArray<NoteExpressionDoc>.Empty;
                    if (rp.expressions != null && rp.expressions.Count > 0) {
                        var expBuilder = ImmutableArray.CreateBuilder<NoteExpressionDoc>();
                        for (int e = 0; e < rp.expressions.Count; e++) {
                            var exp = rp.expressions[e];
                            if (doc.TryGetTrackExpression(track.TrackNo, exp.abbr, out var descriptor) &&
                                descriptor.Type != UExpressionType.Curve &&
                                descriptor.Min <= exp.value && exp.value <= descriptor.Max) {
                                expBuilder.Add(new NoteExpressionDoc(pIndex, exp.abbr, exp.value));
                            }
                        }
                        if (expBuilder.Count > 0) {
                            phExps = expBuilder.ToImmutable();
                        }
                    }
                    entries.Add(new RawPhonemeEntry {
                        NoteId = note.Id,
                        PhonemeIndex = pIndex,
                        RawPosition = rp.position - part.Position,
                        RawPhoneme = rp.phoneme ?? string.Empty,
                        ErrorException = rp.error,
                        PhonemizerExpressions = phExps,
                    });
                }
            }
            state.RawPhonemes = entries.ToArray();
            state.PhonemesTimestamp = resp.timestamp;
        }

        private sealed class WorkingPhoneme {
            public RawPhonemeEntry Raw = null!;
            public NoteDoc Note = null!;
            public NoteLayoutEntry NoteEntry;
            public NoteDoc LeadingNote = null!;
            public NoteLayoutEntry LeadingEntry;
            public int Position;
            public string Phoneme = string.Empty;
            public string PhonemeMapped = string.Empty;
            public int Duration;
            public double PositionMs;
            public double EndMs;
            public double DurationMs => EndMs - PositionMs;
            public bool Error;
            public Exception? ErrorException;
            public UOto? Oto;
            public double AutoPreutter;
            public double AutoOverlap;
            public double MaxOtoPreutter;
            public double MaxFilePreutter;
            public double Preutter;
            public double Overlap;
            public double TailIntrude;
            public double TailOverlap;
            public bool Adjacent;
            public bool Overlapped;
            public double? PreutterDelta;
            public double? OverlapDelta;
            public double? AttackTimeDelta;
            public double? ReleaseTimeDelta;
            public double FadeIn = 5;
            public double FadeOut = 35;
            public ImmutableArray<Vector2> Envelope = ImmutableArray<Vector2>.Empty;
        }

        internal static LivePhonemeSnapshot ValidatePhonemes(
                ProjectDoc doc, TrackDoc track, VoicePartDoc part,
                PartNoteLayout layout, USinger? singer, RawPhonemeEntry[] rawPhonemes) {
            if (rawPhonemes.Length == 0) {
                return new LivePhonemeSnapshot(part.Id, ImmutableArray<PhonemeDoc>.Empty);
            }

            // Pass 1: Resolve parent notes and apply user phoneme overrides.
            var items = new List<WorkingPhoneme>(rawPhonemes.Length);
            for (int i = 0; i < rawPhonemes.Length; i++) {
                var raw = rawPhonemes[i];
                if (!layout.TryGetEntry(raw.NoteId, out var noteEntry) ||
                    noteEntry.Index < 0 || noteEntry.Index >= part.Notes.Length) {
                    continue;
                }
                var note = part.Notes[noteEntry.Index];
                int leadingIdx = noteEntry.ExtendsIndex >= 0 ? noteEntry.ExtendsIndex : noteEntry.Index;
                var leadingEntry = layout.Entries[leadingIdx];
                var leadingNote = part.Notes[leadingIdx];

                int pos = raw.RawPosition;
                string ph = raw.RawPhoneme;
                double? preutterDelta = null;
                double? overlapDelta = null;
                double? attackTimeDelta = null;
                double? releaseTimeDelta = null;

                var overrides = leadingNote.PhonemeOverrides;
                for (int o = 0; o < overrides.Length; o++) {
                    if (overrides[o].Index == raw.PhonemeIndex) {
                        var ov = overrides[o];
                        pos += ov.Offset ?? 0;
                        if (!string.IsNullOrWhiteSpace(ov.Phoneme)) {
                            ph = ov.Phoneme;
                        }
                        preutterDelta = ov.PreutterDelta;
                        overlapDelta = ov.OverlapDelta;
                        attackTimeDelta = ov.AttackTimeDelta;
                        releaseTimeDelta = ov.ReleaseTimeDelta;
                        break;
                    }
                }

                items.Add(new WorkingPhoneme {
                    Raw = raw,
                    Note = note,
                    NoteEntry = noteEntry,
                    LeadingNote = leadingNote,
                    LeadingEntry = leadingEntry,
                    Position = pos,
                    Phoneme = ph,
                    ErrorException = raw.ErrorException,
                    PreutterDelta = preutterDelta,
                    OverlapDelta = overlapDelta,
                    AttackTimeDelta = attackTimeDelta,
                    ReleaseTimeDelta = releaseTimeDelta,
                });
            }

            int count = items.Count;
            if (count == 0) {
                return new LivePhonemeSnapshot(part.Id, ImmutableArray<PhonemeDoc>.Empty);
            }

            // Report out-of-order raw phonemizer output once.
            for (int i = 0; i < count - 1; i++) {
                if (items[i].Raw.RawPosition > items[i + 1].Raw.RawPosition) {
                    Log.Warning("Out-of-order phonemes in part {Part}: {Phoneme} at {Position} comes after {Next} at {NextPosition}.",
                        part.Name, items[i].Raw.RawPhoneme, items[i].Raw.RawPosition,
                        items[i + 1].Raw.RawPhoneme, items[i + 1].Raw.RawPosition);
                    break;
                }
            }

            // Safety clamp after overrides.
            for (int i = count - 2; i >= 0; i--) {
                items[i].Position = Math.Min(items[i].Position, items[i + 1].Position - 10);
            }

            float GetExpressionValue(WorkingPhoneme wp, string abbr) {
                var exps = wp.LeadingNote.PhonemeExpressions;
                for (int i = 0; i < exps.Length; i++) {
                    if (exps[i].Abbr == abbr && exps[i].Index == wp.Raw.PhonemeIndex) {
                        return exps[i].Value;
                    }
                }
                var phExps = wp.Raw.PhonemizerExpressions;
                for (int i = 0; i < phExps.Length; i++) {
                    if (phExps[i].Abbr == abbr && phExps[i].Index == wp.Raw.PhonemeIndex) {
                        return phExps[i].Value;
                    }
                }
                return doc.TryGetTrackExpression(track.TrackNo, abbr, out var desc)
                    ? desc.CustomDefaultValue
                    : 0f;
            }

            // Pass 2: Duration, Oto, Overlap/Preutter, and updating Prev's TailIntrude/TailOverlap.
            var timeAxis = doc.TimeAxis;
            bool singerReady = singer != null && singer.Found && singer.Loaded;
            for (int i = 0; i < count; i++) {
                var cur = items[i];
                var prev = i > 0 ? items[i - 1] : null;
                var next = i + 1 < count ? items[i + 1] : null;

                cur.Error = cur.NoteEntry.Error;

                // ValidateDuration
                if (!cur.Error) {
                    int leadingExtendedEnd = cur.LeadingNote.Position + cur.LeadingEntry.ExtendedDuration;
                    int dur = leadingExtendedEnd - cur.Position;
                    if (next != null) {
                        int noteEnd = cur.Note.Position + cur.NoteEntry.ClampedDuration;
                        if (next.NoteEntry.Index == cur.NoteEntry.NextIndex && noteEnd == next.Note.Position) {
                            dur = int.MaxValue;
                        }
                        dur = Math.Min(dur, next.Position - cur.Position);
                    }
                    cur.Duration = dur;
                    cur.PositionMs = timeAxis.TickPosToMsPos(part.Position + cur.Position);
                    cur.EndMs = timeAxis.TickPosToMsPos(part.Position + cur.Position + dur);
                    if (dur <= 0) {
                        cur.Error = true;
                        cur.ErrorException ??= new Exception("Phoneme duration is not positive.");
                    }
                }
                if (cur.ErrorException != null) {
                    cur.Error = true;
                }

                // ValidateOto
                if (!cur.Error) {
                    if (!singerReady) {
                        cur.Error = true;
                        cur.ErrorException ??= new Exception("Singer is not loaded.");
                    } else if (singer!.TryGetOto(cur.Phoneme, out var oto)) {
                        cur.Oto = oto;
                        cur.PhonemeMapped = oto.Alias ?? string.Empty;
                    } else {
                        cur.Error = true;
                        cur.ErrorException ??= new Exception($"Oto not found for \"{cur.Phoneme}\".");
                    }
                }

                // ValidateOverlap
                if (!cur.Error && cur.Oto != null) {
                    double consonantStretch = Math.Pow(2f, 1.0f - GetExpressionValue(cur, Format.Ustx.VEL) / 100f);
                    cur.AutoOverlap = cur.Oto.Overlap * consonantStretch;
                    cur.AutoPreutter = cur.MaxOtoPreutter = cur.Oto.Preutter * consonantStretch;
                    cur.MaxFilePreutter = (cur.Oto.Preutter + Math.Max(0, cur.Oto.Offset)) * consonantStretch;
                    cur.Adjacent = false;
                    cur.TailIntrude = 0;
                    cur.TailOverlap = 0;

                    if (prev != null) {
                        double gapMs = cur.PositionMs - prev.EndMs;
                        double prevDur = prev.DurationMs;
                        double maxPreutter = cur.AutoPreutter;
                        if (gapMs <= 0) {
                            cur.Adjacent = true;
                            if (cur.AutoOverlap > 0 && cur.AutoPreutter - cur.AutoOverlap > prevDur * 0.5f) {
                                maxPreutter = prevDur * 0.5f / (cur.AutoPreutter - cur.AutoOverlap) * cur.AutoPreutter;
                            }
                            maxPreutter = Math.Min(maxPreutter, prevDur);
                            if (prev.Preutter < 5) {
                                maxPreutter = Math.Min(maxPreutter, prevDur + prev.Preutter - 5);
                            }
                        } else if (gapMs < cur.AutoPreutter) {
                            maxPreutter = gapMs;
                        }
                        if (cur.AutoPreutter > maxPreutter) {
                            double ratio = cur.AutoPreutter > 0 ? maxPreutter / cur.AutoPreutter : 0d;
                            cur.AutoPreutter = maxPreutter;
                            cur.AutoOverlap *= ratio;
                        }
                        if (cur.AutoOverlap < 0) {
                            cur.AutoOverlap = Math.Max(cur.AutoOverlap, Math.Min(0, 35 - prevDur + cur.AutoPreutter));
                        }
                    }

                    cur.Preutter = Math.Max(0, cur.AutoPreutter + (cur.PreutterDelta ?? 0));
                    cur.Overlap = cur.AutoOverlap + (cur.OverlapDelta ?? 0);
                    if (prev != null) {
                        if (prev.DurationMs - cur.Preutter < 5) {
                            double minOverlap = 5 - (prev.DurationMs - cur.Preutter);
                            cur.Overlap = Math.Max(cur.Overlap, minOverlap);
                        }
                        prev.TailIntrude = cur.Adjacent ? Math.Max(cur.Preutter, cur.Preutter - cur.Overlap) : 0;
                        prev.TailOverlap = cur.Adjacent ? Math.Max(cur.Overlap, 0) : 0;
                        cur.Overlapped = cur.Adjacent && cur.Overlap > 0;
                    }
                }
            }

            // Pass 3: Envelopes and final PhonemeDoc construction.
            var builder = ImmutableArray.CreateBuilder<PhonemeDoc>(count);
            for (int i = 0; i < count; i++) {
                var cur = items[i];
                var next = i + 1 < count ? items[i + 1] : null;
                cur.FadeIn = cur.Overlapped ? cur.Overlap : 5;
                cur.FadeOut = (next != null && next.Overlapped) ? cur.TailOverlap : 35;

                if (!cur.Error) {
                    float vol = GetExpressionValue(cur, Format.Ustx.VOL);
                    float atk = GetExpressionValue(cur, Format.Ustx.ATK);
                    float dec = GetExpressionValue(cur, Format.Ustx.DEC);

                    Vector2 p0, p1, p2, p3, p4;
                    p0.X = (float)-cur.Preutter;
                    p1.X = (float)Math.Max(p0.X + 5, p0.X + cur.FadeIn + (cur.AttackTimeDelta ?? 0));
                    p2.X = Math.Max(0f, p1.X);
                    p4.X = (float)(cur.DurationMs - cur.TailIntrude + cur.TailOverlap);
                    p3.X = (float)Math.Max(p2.X, p4.X - cur.FadeOut - (cur.ReleaseTimeDelta ?? 0));

                    p0.Y = 0f;
                    p1.Y = atk * vol / 100f;
                    p2.Y = vol;
                    p3.Y = vol * (1f - dec / 100f);
                    p4.Y = 0f;
                    cur.Envelope = ImmutableArray.Create(p0, p1, p2, p3, p4);
                } else {
                    cur.Envelope = ImmutableArray.Create(
                        new Vector2(0, 0), new Vector2(0, 100), new Vector2(0, 100),
                        new Vector2(0, 100), new Vector2(0, 0));
                }

                builder.Add(new PhonemeDoc(
                    NoteId: cur.Note.Id,
                    NoteIndex: cur.NoteEntry.Index,
                    PhonemeIndex: cur.Raw.PhonemeIndex,
                    Phoneme: cur.Phoneme,
                    PhonemeMapped: cur.PhonemeMapped,
                    Position: cur.Position,
                    Duration: cur.Duration,
                    PositionMs: cur.PositionMs,
                    DurationMs: cur.DurationMs,
                    Preutter: cur.Preutter,
                    Overlap: cur.Overlap,
                    TailIntrude: cur.TailIntrude,
                    TailOverlap: cur.TailOverlap,
                    Error: cur.Error,
                    Oto: null,
                    RawPosition: cur.Raw.RawPosition,
                    IsOverridden: cur.Phoneme != cur.Raw.RawPhoneme,
                    ParentOverlapError: cur.NoteEntry.OverlapError,
                    Adjacent: cur.Adjacent,
                    HasPreutterDelta: cur.PreutterDelta.HasValue,
                    HasAttackTimeDelta: cur.AttackTimeDelta.HasValue,
                    HasReleaseTimeDelta: cur.ReleaseTimeDelta.HasValue,
                    HasOverlapDelta: cur.OverlapDelta.HasValue,
                    Envelope: cur.Envelope,
                    RawPhoneme: cur.Raw.RawPhoneme,
                    AutoPreutter: cur.AutoPreutter,
                    AutoOverlap: cur.AutoOverlap,
                    MaxOtoPreutter: cur.MaxOtoPreutter,
                    PhonemizerExpressions: cur.Raw.PhonemizerExpressions,
                    FadeIn: cur.FadeIn,
                    FadeOut: cur.FadeOut,
                    MaxFilePreutter: cur.MaxFilePreutter,
                    PreutterDelta: cur.PreutterDelta,
                    OverlapDelta: cur.OverlapDelta,
                    AttackTimeDelta: cur.AttackTimeDelta,
                    ReleaseTimeDelta: cur.ReleaseTimeDelta,
                    ErrorException: cur.ErrorException));
            }
            return new LivePhonemeSnapshot(part.Id, builder.MoveToImmutable());
        }

        private static string[]? ResolveVoiceColors(USinger? singer, TrackDoc track) {
            if (singer != null && singer.Found && singer.Loaded && singer.Subbanks.Count > 0) {
                return singer.Subbanks.Select(s => s.Color).Distinct().OrderBy(c => c).ToArray();
            }
            return !track.VoiceColorNames.IsDefaultOrEmpty ? track.VoiceColorNames.ToArray() : null;
        }
    }
}

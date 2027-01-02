using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Api;
using Serilog;

namespace OpenUtau.Core.Doc {
    /// <summary>
    /// Pure <see cref="ProjectDoc"/> transforms for project, track, part, note, and curve edits.
    /// Every transform returns a new immutable <see cref="ProjectDoc"/> sharing unchanged subtrees
    /// (and returns the original instance when an edit is a no-op).
    /// </summary>
    public static class ProjectDocReducers {
        // --- Project / TimeAxis ---

        public static ProjectDoc SetTempo(ProjectDoc doc, int position, double bpm) {
            ArgumentNullException.ThrowIfNull(doc);
            if (position < 0) {
                throw new ArgumentOutOfRangeException(nameof(position), "Tempo position must be non-negative.");
            }
            if (!(bpm > 0)) {
                throw new ArgumentOutOfRangeException(nameof(bpm), "Tempo BPM must be positive.");
            }
            var list = new List<TempoPoint>(doc.TimeAxis.Tempos);
            int idx = list.FindIndex(t => t.Position == position);
            if (idx >= 0) {
                if (list[idx].Bpm == bpm) {
                    return doc;
                }
                list[idx] = new TempoPoint(position, bpm);
            } else {
                list.Add(new TempoPoint(position, bpm));
                list.Sort((a, b) => a.Position.CompareTo(b.Position));
            }
            var timeAxis = TimeAxisDoc.Create(doc.TimeAxis.Resolution, doc.TimeAxis.TimeSignatures, list.ToImmutableArray());
            return doc with { TimeAxis = timeAxis };
        }

        public static ProjectDoc RemoveTempo(ProjectDoc doc, int position) {
            ArgumentNullException.ThrowIfNull(doc);
            if (position == 0) {
                return doc;
            }
            int idx = -1;
            for (int i = 0; i < doc.TimeAxis.Tempos.Length; i++) {
                if (doc.TimeAxis.Tempos[i].Position == position) {
                    idx = i;
                    break;
                }
            }
            if (idx < 0) {
                return doc;
            }
            var tempos = doc.TimeAxis.Tempos.RemoveAt(idx);
            var timeAxis = TimeAxisDoc.Create(doc.TimeAxis.Resolution, doc.TimeAxis.TimeSignatures, tempos);
            return doc with { TimeAxis = timeAxis };
        }

        public static ProjectDoc SetTimeSignature(ProjectDoc doc, int barPosition, int beatPerBar, int beatUnit) {
            ArgumentNullException.ThrowIfNull(doc);
            if (barPosition < 0) {
                throw new ArgumentOutOfRangeException(nameof(barPosition), "Bar position must be non-negative.");
            }
            if (beatPerBar <= 0) {
                throw new ArgumentOutOfRangeException(nameof(beatPerBar), "Beats per bar must be positive.");
            }
            if (beatUnit <= 0) {
                throw new ArgumentOutOfRangeException(nameof(beatUnit), "Beat unit must be positive.");
            }
            var list = new List<TimeSignaturePoint>(doc.TimeAxis.TimeSignatures);
            int idx = list.FindIndex(ts => ts.BarPosition == barPosition);
            var point = new TimeSignaturePoint(barPosition, beatPerBar, beatUnit);
            if (idx >= 0) {
                if (list[idx] == point) {
                    return doc;
                }
                list[idx] = point;
            } else {
                list.Add(point);
                list.Sort((a, b) => a.BarPosition.CompareTo(b.BarPosition));
            }
            var timeAxis = TimeAxisDoc.Create(doc.TimeAxis.Resolution, list.ToImmutableArray(), doc.TimeAxis.Tempos);
            return doc with { TimeAxis = timeAxis };
        }

        public static ProjectDoc RemoveTimeSignature(ProjectDoc doc, int barPosition) {
            ArgumentNullException.ThrowIfNull(doc);
            if (barPosition == 0) {
                return doc;
            }
            int idx = -1;
            for (int i = 0; i < doc.TimeAxis.TimeSignatures.Length; i++) {
                if (doc.TimeAxis.TimeSignatures[i].BarPosition == barPosition) {
                    idx = i;
                    break;
                }
            }
            if (idx < 0) {
                return doc;
            }
            var timeSigs = doc.TimeAxis.TimeSignatures.RemoveAt(idx);
            var timeAxis = TimeAxisDoc.Create(doc.TimeAxis.Resolution, timeSigs, doc.TimeAxis.Tempos);
            return doc with { TimeAxis = timeAxis };
        }

        public static ProjectDoc SetKey(ProjectDoc doc, int key) {
            ArgumentNullException.ThrowIfNull(doc);
            return doc.Key == key ? doc : doc with { Key = key };
        }

        public static ProjectDoc ConfigureExpressions(
            ProjectDoc doc,
            ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>> projectExpressions,
            Guid? trackId = null,
            ImmutableArray<ExpressionDescriptorDoc>? trackExpressions = null) {
            ArgumentNullException.ThrowIfNull(doc);
            var next = doc with { Expressions = projectExpressions };
            if (trackId.HasValue && trackExpressions.HasValue) {
                var trackExps = trackExpressions.Value;
                next = UpdateTrack(next, trackId.Value, t => t with { TrackExpressions = trackExps });
            }
            return next;
        }

        // --- Tracks ---

        public static ProjectDoc AddTrack(ProjectDoc doc, TrackDoc track) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(track);
            var normalized = track with { TrackNo = doc.Tracks.Length };
            return doc with { Tracks = doc.Tracks.Add(normalized) };
        }

        public static ProjectDoc InsertTrack(ProjectDoc doc, TrackDoc track, int index) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(track);
            int insertAt = index >= 0 && index < doc.Tracks.Length ? index : doc.Tracks.Length;
            var nextTracks = ImmutableArray.CreateBuilder<TrackDoc>(doc.Tracks.Length + 1);
            for (int i = 0; i < insertAt; i++) {
                var t = doc.Tracks[i];
                nextTracks.Add(t.TrackNo == i ? t : t with { TrackNo = i });
            }
            nextTracks.Add(track.TrackNo == insertAt ? track : track with { TrackNo = insertAt });
            for (int i = insertAt; i < doc.Tracks.Length; i++) {
                var t = doc.Tracks[i];
                int newNo = i + 1;
                nextTracks.Add(t.TrackNo == newNo ? t : t with { TrackNo = newNo });
            }
            var nextParts = ImmutableArray.CreateBuilder<PartDoc>(doc.Parts.Length);
            bool partsChanged = false;
            for (int i = 0; i < doc.Parts.Length; i++) {
                var p = doc.Parts[i];
                if (p.TrackNo >= insertAt) {
                    nextParts.Add(p with { TrackNo = p.TrackNo + 1 });
                    partsChanged = true;
                } else {
                    nextParts.Add(p);
                }
            }
            return doc with {
                Tracks = nextTracks.MoveToImmutable(),
                Parts = partsChanged ? nextParts.MoveToImmutable() : doc.Parts,
            };
        }

        public static ProjectDoc SwapTracks(ProjectDoc doc, int indexA, int indexB) {
            ArgumentNullException.ThrowIfNull(doc);
            if (indexA == indexB || indexA < 0 || indexB < 0 ||
                indexA >= doc.Tracks.Length || indexB >= doc.Tracks.Length) {
                return doc;
            }
            var trackA = doc.Tracks[indexA];
            var trackB = doc.Tracks[indexB];
            var nextTracks = doc.Tracks
                .SetItem(indexA, trackB with { TrackNo = indexA })
                .SetItem(indexB, trackA with { TrackNo = indexB });
            var nextParts = ImmutableArray.CreateBuilder<PartDoc>(doc.Parts.Length);
            bool partsChanged = false;
            for (int i = 0; i < doc.Parts.Length; i++) {
                var p = doc.Parts[i];
                if (p.TrackNo == indexA) {
                    nextParts.Add(p with { TrackNo = indexB });
                    partsChanged = true;
                } else if (p.TrackNo == indexB) {
                    nextParts.Add(p with { TrackNo = indexA });
                    partsChanged = true;
                } else {
                    nextParts.Add(p);
                }
            }
            return doc with {
                Tracks = nextTracks,
                Parts = partsChanged ? nextParts.MoveToImmutable() : doc.Parts,
            };
        }

        public static ProjectDoc MoveTrack(ProjectDoc doc, int oldIndex, int newIndex) {
            ArgumentNullException.ThrowIfNull(doc);
            if (oldIndex == newIndex || oldIndex < 0 || newIndex < 0 ||
                oldIndex >= doc.Tracks.Length || newIndex >= doc.Tracks.Length) {
                return doc;
            }
            var list = new List<TrackDoc>(doc.Tracks);
            var item = list[oldIndex];
            list.RemoveAt(oldIndex);
            list.Insert(newIndex, item);

            var remap = new int[doc.Tracks.Length];
            var nextTracks = ImmutableArray.CreateBuilder<TrackDoc>(list.Count);
            for (int i = 0; i < list.Count; i++) {
                var t = list[i];
                if (t.TrackNo >= 0 && t.TrackNo < remap.Length) {
                    remap[t.TrackNo] = i;
                }
                nextTracks.Add(t.TrackNo == i ? t : t with { TrackNo = i });
            }
            var nextParts = ImmutableArray.CreateBuilder<PartDoc>(doc.Parts.Length);
            bool partsChanged = false;
            for (int i = 0; i < doc.Parts.Length; i++) {
                var p = doc.Parts[i];
                if (p.TrackNo >= 0 && p.TrackNo < remap.Length && remap[p.TrackNo] != p.TrackNo) {
                    nextParts.Add(p with { TrackNo = remap[p.TrackNo] });
                    partsChanged = true;
                } else {
                    nextParts.Add(p);
                }
            }
            return doc with {
                Tracks = nextTracks.MoveToImmutable(),
                Parts = partsChanged ? nextParts.MoveToImmutable() : doc.Parts,
            };
        }

        public static ProjectDoc RemoveTrack(ProjectDoc doc, Guid trackId) {
            ArgumentNullException.ThrowIfNull(doc);
            int idx = IndexOfTrack(doc.Tracks, trackId);
            if (idx < 0) {
                return doc;
            }
            var nextTracks = ImmutableArray.CreateBuilder<TrackDoc>(doc.Tracks.Length - 1);
            for (int i = 0; i < doc.Tracks.Length; i++) {
                if (i == idx) {
                    continue;
                }
                var t = doc.Tracks[i];
                int newNo = nextTracks.Count;
                nextTracks.Add(t.TrackNo == newNo ? t : t with { TrackNo = newNo });
            }
            var nextParts = ImmutableArray.CreateBuilder<PartDoc>(doc.Parts.Length);
            for (int i = 0; i < doc.Parts.Length; i++) {
                var p = doc.Parts[i];
                if (p.TrackNo == idx) {
                    continue;
                }
                nextParts.Add(p.TrackNo > idx ? p with { TrackNo = p.TrackNo - 1 } : p);
            }
            return doc with {
                Tracks = nextTracks.MoveToImmutable(),
                Parts = nextParts.ToImmutable(),
            };
        }

        public static ProjectDoc UpdateTrack(ProjectDoc doc, Guid trackId, Func<TrackDoc, TrackDoc> transform) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(transform);
            int idx = IndexOfTrack(doc.Tracks, trackId);
            if (idx < 0) {
                return doc;
            }
            var current = doc.Tracks[idx];
            var updated = transform(current);
            if (ReferenceEquals(updated, current)) {
                return doc;
            }
            return doc with { Tracks = doc.Tracks.SetItem(idx, updated) };
        }

        /// <summary>
        /// Copies the state that is edited without undo entries — where the project is saved and the
        /// expression selectors — from <paramref name="current"/> into <paramref name="restored"/>, a
        /// snapshot that undo, redo or a rolled-back gesture is about to publish. Without this,
        /// restoring any snapshot would also revert those edits.
        /// </summary>
        public static ProjectDoc CarryOverNonUndoableState(ProjectDoc restored, ProjectDoc current) {
            ArgumentNullException.ThrowIfNull(restored);
            ArgumentNullException.ThrowIfNull(current);
            if (ReferenceEquals(restored, current)) {
                return restored;
            }
            var result = restored;
            if (result.FilePath != current.FilePath || result.Saved != current.Saved ||
                result.ExpPrimary != current.ExpPrimary || result.ExpSecondary != current.ExpSecondary ||
                result.ExpSelectors != current.ExpSelectors) {
                result = result with {
                    FilePath = current.FilePath,
                    Saved = current.Saved,
                    ExpPrimary = current.ExpPrimary,
                    ExpSecondary = current.ExpSecondary,
                    ExpSelectors = current.ExpSelectors,
                };
            }
            return result;
        }

        /// <summary>The shortest note a project can hold, in ticks.</summary>
        public const int MinNoteDuration = 10;

        /// <summary>
        /// Makes a project read from a file, of any format, hold what the rest of the app expects:
        /// unique ids, installed phonemizers, parts long enough for their notes, notes of at least
        /// <see cref="MinNoteDuration"/>, and no data of expressions the project doesn't define.
        /// </summary>
        public static ProjectDoc NormalizeLoaded(ProjectDoc doc) {
            ArgumentNullException.ThrowIfNull(doc);
            doc = EnsureUniqueIds(doc);
            for (int i = 0; i < doc.Tracks.Length; i++) {
                var track = NormalizeLoaded(doc.Tracks[i]);
                if (!ReferenceEquals(track, doc.Tracks[i])) {
                    doc = doc with { Tracks = doc.Tracks.SetItem(i, track) };
                }
            }
            for (int i = 0; i < doc.Parts.Length; i++) {
                if (doc.Parts[i] is VoicePartDoc part) {
                    var normalized = NormalizeLoaded(doc, part);
                    if (!ReferenceEquals(normalized, part)) {
                        doc = doc with { Parts = doc.Parts.SetItem(i, normalized) };
                    }
                }
            }
            return doc;
        }

        private static TrackDoc NormalizeLoaded(TrackDoc track) {
            // A phonemizer that isn't installed falls back to the default.
            string phonemizer = (PhonemizerFactory.Get(track.PhonemizerName!) ?? PhonemizerFactory.Get(typeof(DefaultPhonemizer))).Id;
            // The first stage is optional, so a missing one is simply dropped: the track still sings,
            // only without the extra step.
            string? prePhonemizer = string.IsNullOrEmpty(track.PrePhonemizerName)
                ? null
                : PhonemizerFactory.Get(track.PrePhonemizerName!)?.Id;
            // Older files name singers by a path like "%VOICE%singer".
            string? singerId = string.IsNullOrEmpty(track.SingerId)
                ? track.SingerId
                : SingerManager.Inst.GetSinger(track.SingerId)?.Id ?? track.SingerId;
            return track.PhonemizerName == phonemizer && track.SingerId == singerId
                && track.PrePhonemizerName == prePhonemizer
                ? track
                : track with { PhonemizerName = phonemizer, SingerId = singerId, PrePhonemizerName = prePhonemizer };
        }

        private static VoicePartDoc NormalizeLoaded(ProjectDoc doc, VoicePartDoc part) {
            var known = doc.Expressions.Select(kv => kv.Key).ToHashSet();
            if (doc.GetTrackByNo(part.TrackNo) is { } track) {
                known.UnionWith(track.TrackExpressions.Select(e => e.Abbr));
            }
            ImmutableArray<NoteDoc>.Builder? notes = null;
            for (int i = 0; i < part.Notes.Length; i++) {
                var note = part.Notes[i];
                if (note.Duration >= MinNoteDuration && !note.PhonemeOverrides.Any(o => o.IsEmpty)
                    && note.PhonemeExpressions.All(e => known.Contains(e.Abbr))) {
                    continue;
                }
                notes ??= part.Notes.ToBuilder();
                notes[i] = note with {
                    Duration = Math.Max(MinNoteDuration, note.Duration),
                    PhonemeOverrides = note.PhonemeOverrides.RemoveAll(o => o.IsEmpty),
                    PhonemeExpressions = note.PhonemeExpressions.RemoveAll(e => !known.Contains(e.Abbr)),
                };
            }
            if (notes != null) {
                part = part with { Notes = notes.MoveToImmutable() };
            }
            foreach (var curve in part.Curves.Where(c => !known.Contains(c.Abbr))) {
                Log.Warning($"Removed curve \"{curve.Abbr}\" with unknown expression from part \"{part.Name}\".");
                part = part with { Curves = part.Curves.Remove(curve) };
            }
            int duration = Math.Max(part.Duration, part.GetMinDurTick(doc));
            return part.Duration == duration ? part : part with { Duration = duration };
        }

        /// <summary>
        /// Adds the tracks and parts of other projects after the project's own, along with the expressions
        /// they bring. An expression the project already defines keeps the project's definition.
        /// </summary>
        /// <param name="importTempo">Take the first other project's tempos and time signatures.</param>
        public static ProjectDoc ImportTracks(ProjectDoc doc, IReadOnlyList<ProjectDoc> others, bool importTempo) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(others);
            var expressions = doc.Expressions.ToBuilder();
            var known = doc.Expressions.Select(kv => kv.Key).ToHashSet();
            var tracks = doc.Tracks.ToBuilder();
            var parts = doc.Parts.ToBuilder();
            foreach (var other in others) {
                expressions.AddRange(other.Expressions.Where(kv => known.Add(kv.Key)));
                int trackNo = tracks.Count;
                parts.AddRange(other.Parts.Select(p => p with { TrackNo = p.TrackNo + trackNo }));
                tracks.AddRange(other.Tracks.Select((t, i) => t with { TrackNo = trackNo + i }));
            }
            return doc with {
                Expressions = expressions.ToImmutable(),
                Tracks = tracks.ToImmutable(),
                Parts = parts.ToImmutable(),
                TimeAxis = importTempo && others.Count > 0 ? others[0].TimeAxis : doc.TimeAxis,
            };
        }

        /// <summary>Gives the project and everything in it new ids, as for a new project from a template.</summary>
        public static ProjectDoc RegenerateIds(ProjectDoc doc) {
            ArgumentNullException.ThrowIfNull(doc);
            return doc with {
                Id = Guid.NewGuid(),
                Tracks = doc.Tracks.Select(t => t with { Id = Guid.NewGuid() }).ToImmutableArray(),
                Parts = doc.Parts.Select(p => p is VoicePartDoc vp
                    ? vp with { Id = Guid.NewGuid(), Notes = vp.Notes.Select(n => n with { Id = Guid.NewGuid() }).ToImmutableArray() }
                    : p with { Id = Guid.NewGuid() }).ToImmutableArray(),
            };
        }

        /// <summary>
        /// Gives the project, tracks, parts and notes non-empty ids that are unique within the
        /// project. The first holder of a duplicate id keeps it.
        /// </summary>
        private static ProjectDoc EnsureUniqueIds(ProjectDoc doc) {
            if (doc.Id == Guid.Empty) {
                doc = doc with { Id = Guid.NewGuid() };
            }
            static ImmutableArray<T> Unique<T>(ImmutableArray<T> items, HashSet<Guid> seen, Func<T, Guid> getId, Func<T, Guid, T> withId) {
                ImmutableArray<T>.Builder? builder = null;
                for (int i = 0; i < items.Length; i++) {
                    if (getId(items[i]) != Guid.Empty && seen.Add(getId(items[i]))) {
                        continue;
                    }
                    var id = Guid.NewGuid();
                    seen.Add(id);
                    builder ??= items.ToBuilder();
                    builder[i] = withId(items[i], id);
                }
                return builder == null ? items : builder.MoveToImmutable();
            }
            var tracks = Unique(doc.Tracks, new HashSet<Guid>(), t => t.Id, (t, id) => t with { Id = id });
            var parts = Unique(doc.Parts, new HashSet<Guid>(), p => p.Id, (p, id) => p with { Id = id });
            var seenNotes = new HashSet<Guid>();
            for (int i = 0; i < parts.Length; i++) {
                if (parts[i] is VoicePartDoc part) {
                    var notes = Unique(part.Notes, seenNotes, n => n.Id, (n, id) => n with { Id = id });
                    if (notes != part.Notes) {
                        parts = parts.SetItem(i, part with { Notes = notes });
                    }
                }
            }
            return tracks == doc.Tracks && parts == doc.Parts ? doc : doc with { Tracks = tracks, Parts = parts };
        }

        /// <summary>
        /// Sets each track's <see cref="TrackDoc.Muted"/>, whether it is silent: a soloed track plays,
        /// a muted one doesn't, and while any track is soloed the others don't either.
        /// </summary>
        public static ProjectDoc RecomputeMuted(ProjectDoc doc) {
            ArgumentNullException.ThrowIfNull(doc);
            bool anySolo = false;
            for (int i = 0; i < doc.Tracks.Length; i++) {
                anySolo |= doc.Tracks[i].Solo;
            }
            ImmutableArray<TrackDoc>.Builder? builder = null;
            for (int i = 0; i < doc.Tracks.Length; i++) {
                var t = doc.Tracks[i];
                bool muted = !t.Solo && (t.Mute || anySolo);
                if (t.Muted != muted) {
                    builder ??= doc.Tracks.ToBuilder();
                    builder[i] = t with { Muted = muted };
                }
            }
            return builder == null ? doc : doc with { Tracks = builder.MoveToImmutable() };
        }

        /// <summary>Sets Mute and Solo of the given tracks; tracks not in a map keep theirs.</summary>
        public static ProjectDoc SetTracksMuteSolo(
                ProjectDoc doc, IReadOnlyDictionary<Guid, bool>? mutes, IReadOnlyDictionary<Guid, bool>? solos) {
            ArgumentNullException.ThrowIfNull(doc);
            var result = doc;
            for (int i = 0; i < doc.Tracks.Length; i++) {
                var id = doc.Tracks[i].Id;
                bool hasMute = mutes != null && mutes.ContainsKey(id);
                bool hasSolo = solos != null && solos.ContainsKey(id);
                if (!hasMute && !hasSolo) {
                    continue;
                }
                result = UpdateTrack(result, id, t => {
                    bool mute = hasMute ? mutes![id] : t.Mute;
                    bool solo = hasSolo ? solos![id] : t.Solo;
                    return t.Mute == mute && t.Solo == solo ? t : t with { Mute = mute, Solo = solo };
                });
            }
            return RecomputeMuted(result);
        }

        // --- Parts ---

        public static ProjectDoc AddPart(ProjectDoc doc, PartDoc part) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(part);
            return doc with { Parts = doc.Parts.Add(part) };
        }

        public static ProjectDoc RemovePart(ProjectDoc doc, Guid partId) {
            ArgumentNullException.ThrowIfNull(doc);
            int idx = IndexOfPart(doc.Parts, partId);
            return idx < 0 ? doc : doc with { Parts = doc.Parts.RemoveAt(idx) };
        }

        public static ProjectDoc MovePart(ProjectDoc doc, Guid partId, int position, int trackNo) {
            return UpdatePart(doc, partId, p =>
                p.Position == position && p.TrackNo == trackNo
                    ? p
                    : p with { Position = position, TrackNo = trackNo });
        }

        public static ProjectDoc ResizePart(ProjectDoc doc, Guid partId, int duration) {
            return UpdatePart(doc, partId, p =>
                p.Duration == duration ? p : p with { Duration = duration });
        }

        public static ProjectDoc RenamePart(ProjectDoc doc, Guid partId, string name) {
            return UpdatePart(doc, partId, p =>
                p.Name == name ? p : p with { Name = name });
        }

        public static ProjectDoc ReplacePart(ProjectDoc doc, Guid oldPartId, PartDoc newPart) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(newPart);
            int idx = IndexOfPart(doc.Parts, oldPartId);
            return idx < 0 ? doc : doc with { Parts = doc.Parts.SetItem(idx, newPart) };
        }

        public static ProjectDoc ResizeVoicePart(ProjectDoc doc, Guid partId, int deltaDur, bool fromStart) {
            ArgumentNullException.ThrowIfNull(doc);
            if (deltaDur == 0) {
                return doc;
            }
            return UpdateVoicePart(doc, partId, vp => {
                if (!fromStart) {
                    return vp with { Duration = vp.Duration + deltaDur };
                }
                var notes = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var n = vp.Notes[i];
                    notes.Add(n with { Position = n.Position + deltaDur });
                }
                var curves = ImmutableArray.CreateBuilder<CurveDoc>(vp.Curves.Length);
                for (int i = 0; i < vp.Curves.Length; i++) {
                    var c = vp.Curves[i];
                    var xs = ImmutableArray.CreateBuilder<int>(c.Xs.Length);
                    for (int j = 0; j < c.Xs.Length; j++) {
                        xs.Add(c.Xs[j] + deltaDur);
                    }
                    curves.Add(c with { Xs = xs.MoveToImmutable() });
                }
                return vp with {
                    Position = vp.Position - deltaDur,
                    Duration = vp.Duration + deltaDur,
                    Notes = notes.MoveToImmutable(),
                    Curves = curves.MoveToImmutable(),
                };
            });
        }

        public static ProjectDoc UpdateVoicePart(ProjectDoc doc, Guid partId, Func<VoicePartDoc, VoicePartDoc> transform) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(transform);
            return UpdatePart(doc, partId, p => p is VoicePartDoc vp ? transform(vp) : p);
        }

        public static ProjectDoc UpdateWavePart(ProjectDoc doc, Guid partId, Func<WavePartDoc, WavePartDoc> transform) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(transform);
            return UpdatePart(doc, partId, p => p is WavePartDoc wp ? transform(wp) : p);
        }

        // --- Notes ---

        public static ProjectDoc AddNotes(ProjectDoc doc, Guid partId, IEnumerable<NoteDoc> notes) {
            ArgumentNullException.ThrowIfNull(notes);
            return UpdateVoicePart(doc, partId, vp => {
                var added = notes.ToArray();
                if (added.Length == 0) {
                    return vp;
                }
                var merged = new List<NoteDoc>(vp.Notes.Length + added.Length);
                merged.AddRange(vp.Notes);
                merged.AddRange(added);
                merged.Sort(CompareNotes);
                return vp with { Notes = merged.ToImmutableArray() };
            });
        }

        public static ProjectDoc RemoveNotes(ProjectDoc doc, Guid partId, IReadOnlySet<Guid> noteIds) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(noteIds);
            if (noteIds.Count == 0) {
                return doc;
            }
            return UpdateVoicePart(doc, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool removed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    if (noteIds.Contains(vp.Notes[i].Id)) {
                        removed = true;
                    } else {
                        builder.Add(vp.Notes[i]);
                    }
                }
                return removed ? vp with { Notes = builder.ToImmutable() } : vp;
            });
        }

        public static ProjectDoc MoveNotes(ProjectDoc doc, Guid partId, IReadOnlySet<Guid> noteIds, int deltaPos, int deltaTone) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(noteIds);
            if (noteIds.Count == 0 || (deltaPos == 0 && deltaTone == 0)) {
                return doc;
            }
            return UpdateVoicePart(doc, partId, vp => {
                var list = new List<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var n = vp.Notes[i];
                    if (noteIds.Contains(n.Id)) {
                        list.Add(n with { Position = n.Position + deltaPos, Tone = n.Tone + deltaTone });
                        changed = true;
                    } else {
                        list.Add(n);
                    }
                }
                if (!changed) {
                    return vp;
                }
                if (deltaPos != 0) {
                    list.Sort(CompareNotes);
                }
                return vp with { Notes = list.ToImmutableArray() };
            });
        }

        public static ProjectDoc ResizeNotes(ProjectDoc doc, Guid partId, IReadOnlySet<Guid> noteIds, int deltaDur) {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(noteIds);
            if (noteIds.Count == 0 || deltaDur == 0) {
                return doc;
            }
            return UpdateVoicePart(doc, partId, vp => {
                var list = new List<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var n = vp.Notes[i];
                    if (noteIds.Contains(n.Id)) {
                        list.Add(n with { Duration = n.Duration + deltaDur });
                        changed = true;
                    } else {
                        list.Add(n);
                    }
                }
                if (!changed) {
                    return vp;
                }
                list.Sort(CompareNotes);
                return vp with { Notes = list.ToImmutableArray() };
            });
        }

        public static ProjectDoc UpdateNote(ProjectDoc doc, Guid partId, Guid noteId, Func<NoteDoc, NoteDoc> transform) {
            ArgumentNullException.ThrowIfNull(transform);
            return UpdateVoicePart(doc, partId, vp => {
                int idx = IndexOfNote(vp.Notes, noteId);
                if (idx < 0) {
                    return vp;
                }
                var current = vp.Notes[idx];
                var updated = transform(current);
                if (ReferenceEquals(updated, current)) {
                    return vp;
                }
                if (updated.Position == current.Position && updated.Duration == current.Duration) {
                    return vp with { Notes = vp.Notes.SetItem(idx, updated) };
                }
                var list = new List<NoteDoc>(vp.Notes);
                list[idx] = updated;
                list.Sort(CompareNotes);
                return vp with { Notes = list.ToImmutableArray() };
            });
        }

        public static ProjectDoc UpdateNotes(ProjectDoc doc, Guid partId, IReadOnlySet<Guid> noteIds, Func<NoteDoc, NoteDoc> transform) {
            ArgumentNullException.ThrowIfNull(noteIds);
            ArgumentNullException.ThrowIfNull(transform);
            if (noteIds.Count == 0) {
                return doc;
            }
            return UpdateVoicePart(doc, partId, vp => {
                bool changed = false;
                bool needsSort = false;
                List<NoteDoc>? list = null;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var current = vp.Notes[i];
                    if (!noteIds.Contains(current.Id)) {
                        continue;
                    }
                    var updated = transform(current);
                    if (ReferenceEquals(updated, current)) {
                        continue;
                    }
                    if (!changed) {
                        list = new List<NoteDoc>(vp.Notes);
                        changed = true;
                    }
                    if (updated.Position != current.Position || updated.Duration != current.Duration) {
                        needsSort = true;
                    }
                    list![i] = updated;
                }
                if (!changed) {
                    return vp;
                }
                if (needsSort) {
                    list!.Sort(CompareNotes);
                }
                return vp with { Notes = list!.ToImmutableArray() };
            });
        }

        public static ProjectDoc UpdateNotePhonemeOverride(
            ProjectDoc doc,
            Guid partId,
            Guid noteId,
            int phonemeIndex,
            Func<PhonemeOverrideDoc, PhonemeOverrideDoc> transform) {
            ArgumentNullException.ThrowIfNull(transform);
            return UpdateNote(doc, partId, noteId, note => {
                int idx = -1;
                for (int i = 0; i < note.PhonemeOverrides.Length; i++) {
                    if (note.PhonemeOverrides[i].Index == phonemeIndex) {
                        idx = i;
                        break;
                    }
                }
                var current = idx >= 0
                    ? note.PhonemeOverrides[idx]
                    : new PhonemeOverrideDoc(phonemeIndex, null, null, null, null, null, null);
                var updated = transform(current);
                if (idx >= 0) {
                    return updated == current
                        ? note
                        : note with { PhonemeOverrides = note.PhonemeOverrides.SetItem(idx, updated) };
                }
                return updated == current
                    ? note
                    : note with { PhonemeOverrides = note.PhonemeOverrides.Add(updated) };
            });
        }

        // --- Curves ---

        // --- Helpers ---

        private static ProjectDoc UpdatePart(ProjectDoc doc, Guid partId, Func<PartDoc, PartDoc> transform) {
            ArgumentNullException.ThrowIfNull(doc);
            int idx = IndexOfPart(doc.Parts, partId);
            if (idx < 0) {
                return doc;
            }
            var current = doc.Parts[idx];
            var updated = transform(current);
            if (ReferenceEquals(updated, current)) {
                return doc;
            }
            return doc with { Parts = doc.Parts.SetItem(idx, updated) };
        }

        private static int IndexOfTrack(ImmutableArray<TrackDoc> tracks, Guid id) {
            for (int i = 0; i < tracks.Length; i++) {
                if (tracks[i].Id == id) {
                    return i;
                }
            }
            return -1;
        }

        private static int IndexOfPart(ImmutableArray<PartDoc> parts, Guid id) {
            for (int i = 0; i < parts.Length; i++) {
                if (parts[i].Id == id) {
                    return i;
                }
            }
            return -1;
        }

        private static int IndexOfNote(ImmutableArray<NoteDoc> notes, Guid id) {
            for (int i = 0; i < notes.Length; i++) {
                if (notes[i].Id == id) {
                    return i;
                }
            }
            return -1;
        }

        internal static int CompareNotes(NoteDoc a, NoteDoc b) {
            int cmp = a.Position.CompareTo(b.Position);
            if (cmp != 0) {
                return cmp;
            }
            cmp = a.Duration.CompareTo(b.Duration);
            if (cmp != 0) {
                return cmp;
            }
            return a.Id.CompareTo(b.Id);
        }
    }
}

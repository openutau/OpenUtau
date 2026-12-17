using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using Serilog;
using SharpCompress;
using YamlDotNet.Serialization;

namespace OpenUtau.Core.Ustx {
    public abstract class UPart {
        private Guid id = Guid.NewGuid();
        /// <summary>Stable UUID for this part, saved in the .ustx file.</summary>
        [YamlMember(Order = -1)]
        public Guid Id {
            get => id;
            set => id = value == Guid.Empty ? Guid.NewGuid() : value;
        }
        public string name = "New Part";
        public string comment = string.Empty;
        public int trackNo;
        public int position = 0;

        [YamlIgnore] public virtual string DisplayName { get; }
        [YamlIgnore] public virtual int Duration { set; get; }
        [YamlIgnore] public int End { get { return position + Duration; } }

        public UPart() { }

        public abstract int GetMinDurTick(UProject project);
        public abstract int GetMaxPosiTick(UProject project);

        public virtual void BeforeSave(UProject project, UTrack track) { }
        public virtual void AfterLoad(UProject project, UTrack track) { }

        public virtual void Validate(ValidateOptions options, UProject project, UTrack track) { }

        public abstract UPart Clone();
    }

    public class UVoicePart : UPart {
        public int duration;

        [YamlMember(Order = 100)]
        public SortedSet<UNote> notes = new SortedSet<UNote>();
        [YamlMember(Order = 101)]
        public List<UCurve> curves = new List<UCurve>();
        [YamlMember(Order = 102)]
        public List<UMaskedCurve> maskedCurves = new List<UMaskedCurve>();

        [YamlIgnore] public List<UPhoneme> phonemes = new List<UPhoneme>();
        [YamlIgnore] public int phonemesRevision = 0;
        [YamlIgnore] public List<RenderPhrase> renderPhrases = new List<RenderPhrase>();

        [YamlIgnore] private PhonemizerResponse phonemizerResponse;
        [YamlIgnore] private long notesTimestamp;
        [YamlIgnore] private long phonemesTimestamp;

        [YamlIgnore] public bool PhonemesUpToDate => notesTimestamp == phonemesTimestamp;

        public override string DisplayName => name;
        public override int Duration { get => duration; set => duration = value; }

        public override int GetMinDurTick(UProject project) {
            int endTicks = position + (notes.LastOrDefault()?.End ?? 1);
            project.timeAxis.TickPosToBarBeat(endTicks, out int bar, out int beat, out int remainingTicks);
            return project.timeAxis.BarBeatToTickPos(bar, beat + 1) - position;
        }
        /// <summary>
        /// Limits a line of curve values from (x0, y0) to (x1, y1) to the ticks of the part, from its
        /// start to its end, cutting the line where it crosses them. False when the line lies wholly
        /// outside the part, where values would have no effect.
        /// </summary>
        public bool ClipToPart(ref int x0, ref double y0, ref int x1, ref double y1) {
            int start = 0;
            int end = Duration;
            if (Math.Max(x0, x1) < start || Math.Min(x0, x1) > end) {
                return false;
            }
            (int ax, double ay, int bx, double by) = (x0, y0, x1, y1);
            double At(int x) => ax == bx ? ay : ay + (by - ay) * (x - ax) / (bx - ax);
            if (x0 < start) {
                (x0, y0) = (start, At(start));
            } else if (x0 > end) {
                (x0, y0) = (end, At(end));
            }
            if (x1 < start) {
                (x1, y1) = (start, At(start));
            } else if (x1 > end) {
                (x1, y1) = (end, At(end));
            }
            return true;
        }

        /// <summary>Whether a tick of the part lies within it.</summary>
        public bool ContainsTick(int x) => 0 <= x && x <= Duration;

        public int GetMinDurTickForNoteEdit(UProject project, int noteEnd) {
            project.timeAxis.TickPosToBarBeat(position + noteEnd - 1, out int bar, out int beat, out int remainingTicks);
            return project.timeAxis.BarBeatToTickPos(bar + 2, 0) - position;
        }
        
        public override int GetMaxPosiTick(UProject project) {
            int maxStartTick = position + (notes.FirstOrDefault()?.position ?? Duration);
            project.timeAxis.TickPosToBarBeat(maxStartTick, out int bar, out int beat, out int remainingTicks);
            return project.timeAxis.BarBeatToTickPos(bar, beat - 1);
        }

        public override void BeforeSave(UProject project, UTrack track) {
            foreach (var note in notes) {
                note.BeforeSave(project, track, this);
            }
        }

        public override void AfterLoad(UProject project, UTrack track) {
            foreach (var note in notes) {
                note.AfterLoad(project, track, this);
            }
            Duration = Math.Max(Duration, GetMinDurTick(project));
            foreach (var curve in curves) {
                // Curves may belong to track expressions, so resolve through the track.
                // Keep the existing descriptor when not found, so that undoing an expression
                // configuration change does not lose curves.
                if (track.TryGetExpDescriptor(project, curve.abbr, out var descriptor)) {
                    curve.descriptor = descriptor;
                }
            }
            // Same as UNote.AfterLoad: drop data whose expression no longer exists.
            foreach (var curve in curves.Where(curve => curve.descriptor == null)) {
                Log.Warning($"Removed curve \"{curve.abbr}\" with unknown expression from part \"{name}\".");
            }
            curves.RemoveAll(curve => curve.descriptor == null);
        }

        [YamlIgnore] internal long phraseGeneration;
        [YamlIgnore] internal long phraseAppliedGeneration;
        [YamlIgnore] internal readonly Pipeline.PhraseBuildGate phraseGate = new Pipeline.PhraseBuildGate();

        /// <summary>
        /// Drops the phonemizers made for notes' phonemizer overrides, so the next validate makes new ones.
        /// </summary>
        internal void ResetOverridePhonemizers() {
            Execution.AppSession.Current.WorkGraph.ResetOverridePhonemizers(Id);
        }

        public override void Validate(ValidateOptions options, UProject project, UTrack track) {
            UNote lastNote = null;
            foreach (UNote note in notes) {
                note.Prev = lastNote;
                note.Next = null;
                if (lastNote != null) {
                    lastNote.Next = note;
                }
                lastNote = note;
            }
            foreach (UNote note in notes) {
                note.ExtendedDuration = note.duration;
                if (note.Prev != null && note.Prev.End == note.position && note.lyric.StartsWith("+")) {
                    note.Extends = note.Prev.Extends ?? note.Prev;
                    note.Extends.ExtendedDuration = note.End - note.Extends.position;
                } else {
                    note.Extends = null;
                }
            }
            foreach (UNote note in notes) {
                note.Validate(options, project, track, this);
            }
            if (!options.SkipPhonemizer) {
                var noteIndexes = new List<int>();
                var groups = new List<Phonemizer.Note[]>();
                var notePhonemizerOverrides = new List<string?>();

                int noteIndex = 0;
                foreach (var note in notes) {
                    if (note.OverlapError || note.Extends != null) {
                        noteIndex++;
                        continue;
                    }
                    var group = new List<UNote>() { note };
                    var next = note.Next;
                    while (next != null && next.Extends == note) {
                        group.Add(next);
                        next = next.Next;
                    }
                    groups.Add(group.Select(e => e.ToPhonemizerNote(track, this)).ToArray());
                    noteIndexes.Add(noteIndex);
                    notePhonemizerOverrides.Add(string.IsNullOrEmpty(note.PhonemizerOverride) ? null : note.PhonemizerOverride);
                    noteIndex++;
                }

                var request = new PhonemizerRequest() {
                    singer = track.Singer,
                    part = this,
                    timestamp = DateTime.Now.ToFileTimeUtc(),
                    noteIndexes = noteIndexes.ToArray(),
                    notes = groups.ToArray(),
                    trackPhonemizer = track.Phonemizer,
                    notePhonemizerOverrides = notePhonemizerOverrides.ToArray(),
                    timeAxis = project.timeAxis.Clone(),
                };
                notesTimestamp = request.timestamp;
                Execution.AppSession.Current.WorkGraph.SchedulePhonemize(request, ApplyPhonemizerResponse);
            }
            lock (this) {
                if (phonemizerResponse != null) {
                    var resp = phonemizerResponse;
                    if (resp.timestamp == notesTimestamp) {
                        phonemes.Clear();
                        foreach (var note in notes) {
                            note.phonemizerExpressions.Clear();
                        }

                        // Duplicate indexes only matter per note; a set keeps this linear
                        // instead of rescanning every phoneme added so far.
                        var seenIndexes = new HashSet<(UNote, int)>();
                        for (int i = 0; i < resp.phonemes.Length; ++i) {
                            var indexes = new List<int>();
                            var note = notes.ElementAtOrDefault(resp.noteIndexes[i]);
                            for (int j = 0; j < resp.phonemes[i].Length; ++j) {
                                var phoneme = new UPhoneme() {
                                    rawPosition = resp.phonemes[i][j].position - position,
                                    rawPhoneme = resp.phonemes[i][j].phoneme,
                                    index = resp.phonemes[i][j].index ?? j,
                                    Parent = note,
                                    ErrorException = resp.phonemes[i][j].error
                                };
                                // Check for duplicate indexes
                                if (!seenIndexes.Add((phoneme.Parent, phoneme.index))) {
                                    try {
                                        throw new ArgumentException("Duplicate phoneme index.");
                                    } catch (Exception e) {
                                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                                        continue;
                                    }
                                }
                                phonemes.Add(phoneme);
                                indexes.Add(phoneme.index);
                                if (resp.phonemes[i][j].expressions != null && resp.phonemes[i][j].expressions.Any()) {
                                    resp.phonemes[i][j].expressions.ForEach(exp => {
                                        if (track.TryGetExpDescriptor(project, exp.abbr, out var descriptor)) {
                                            if (descriptor.type != UExpressionType.Curve && descriptor.min <= exp.value && exp.value <= descriptor.max) {
                                                note.phonemizerExpressions.Add(new UExpression(descriptor) {
                                                    index = phoneme.index,
                                                    value = exp.value
                                                });
                                            }
                                        }
                                    });
                                }
                            }
                            indexes.Sort();
                            note.phonemeIndexes = indexes.ToArray();
                        }
                        phonemesTimestamp = resp.timestamp;
                    }
                    phonemizerResponse = null;
                }
            }
            if (!options.SkipPhoneme) {
                UPhoneme lastPhoneme = null;
                foreach (var phoneme in phonemes) {
                    phoneme.Prev = lastPhoneme;
                    phoneme.Next = null;
                    if (lastPhoneme != null) {
                        lastPhoneme.Next = phoneme;
                    }
                    lastPhoneme = phoneme;
                }
                foreach (var note in notes) {
                    for (int i = note.phonemeOverrides.Count - 1; i >= 0; --i) {
                        if (note.phonemeOverrides[i].IsEmpty) {
                            note.phonemeOverrides.RemoveAt(i);
                        }
                    }
                }
                foreach (var phoneme in phonemes) {
                    phoneme.position = phoneme.rawPosition;
                    phoneme.phoneme = phoneme.rawPhoneme;
                    phoneme.preutterDelta = null;
                    phoneme.overlapDelta = null;
                    phoneme.attackTimeDelta = null;
                    phoneme.releaseTimeDelta = null;
                    var note = phoneme.Parent;
                    if (note == null) {
                        continue;
                    }
                    var o = note.phonemeOverrides.FirstOrDefault(o => o.index == phoneme.index);
                    if (o != null) {
                        phoneme.position += o.offset ?? 0;
                        phoneme.phoneme = !string.IsNullOrWhiteSpace(o.phoneme) ? o.phoneme : phoneme.rawPhoneme;
                        phoneme.preutterDelta = o.preutterDelta;
                        phoneme.overlapDelta = o.overlapDelta;
                        phoneme.attackTimeDelta = o.attackTimeDelta;
                        phoneme.releaseTimeDelta = o.releaseTimeDelta;
                    }
                }
                // A phonemizer is expected to return positions in order. Report it when that did
                // not happen, instead of letting the safety treatment below repair it silently.
                // rawPosition is the phonemizer output before user phoneme overrides are applied,
                // so this only fires for the phonemizer itself, not for edited offsets.
                for (int i = 0; i < phonemes.Count - 1; ++i) {
                    if (phonemes[i].rawPosition > phonemes[i + 1].rawPosition) {
                        Log.Warning("Out-of-order phonemes in part {Part}: {Phoneme} at {Position} comes after {Next} at {NextPosition}.",
                            name, phonemes[i].rawPhoneme, phonemes[i].rawPosition,
                            phonemes[i + 1].rawPhoneme, phonemes[i + 1].rawPosition);
                        break;
                    }
                }
                // Safety treatment after phonemizer output and phoneme overrides.
                for (int i = phonemes.Count - 2; i >= 0; --i) {
                    phonemes[i].position = Math.Min(phonemes[i].position, phonemes[i + 1].position - 10);
                }
                foreach (var phoneme in phonemes) {
                    var note = phoneme.Parent;
                    if (note == null) {
                        continue;
                    }
                    phoneme.Validate(options, project, track, this, note);
                }
            }
        // Snapshot on the UI thread; the heavy phrase build runs off-thread
        // and fills renderPhrases when it lands.
            if (!PhonemesUpToDate) {
                ClearLivePhrases();
                return;
            }
            long generation = phraseGeneration = Execution.AppSession.Current.NextPhraseGeneration();
            var source = Pipeline.PhraseSource.FromPart(project, track, this, generation);
            if (source == null) {
                ClearLivePhrases();
                return;
            }
            Pipeline.DocumentSnapshotStore.Inst.SetPart(this, source);
            phraseGate.MarkPending(generation);
            if (Execution.AppSession.Current.WorkGraph.SchedulePhraseBuild(source, ApplyPhraseBuildOnUi)) {
                return;
            }
            // No background DocWorker (headless unit tests): build inline.
            try {
                ApplyPhraseSourceResult(source, source.BuildPhrases());
            } catch (Exception e) {
                Log.Error(e, "Failed to build phrase source {part}", Id);
                ApplyPhraseSourceResult(source, null);
            }
        }

        private void ClearLivePhrases() {
            long gen = Execution.AppSession.Current.NextPhraseGeneration();
            lock (this) {
                phraseGeneration = gen;
                phraseAppliedGeneration = gen;
                renderPhrases.Clear();
                Execution.AppSession.Current.WorkGraph.ClearRenderPhrases(Id);
            }
            phraseGate.MarkCompleted(gen);
        }

        private void ApplyPhraseBuildOnUi(Pipeline.PhraseSource source, RenderPhrase[]? phrases) {
            if (DocManager.Inst.Project?.parts.Contains(this) != true) {
                phraseGate.MarkCompleted(source.Generation);
                return;
            }
            ApplyPhraseSourceResult(source, phrases);
        }

        internal void ApplyPhraseSourceResult(Pipeline.PhraseSource source, RenderPhrase[]? phrases) {
            bool applied;
            lock (this) {
                applied = source.Generation > phraseAppliedGeneration;
                if (applied) {
                    phraseAppliedGeneration = source.Generation;
                    renderPhrases.Clear();
                    if (phrases != null) {
                        renderPhrases.AddRange(phrases);
                        Execution.AppSession.Current.WorkGraph.PublishRenderPhrases(
                            Id, System.Collections.Immutable.ImmutableArray.Create(phrases));
                    } else {
                        Execution.AppSession.Current.WorkGraph.ClearRenderPhrases(Id, cancelPending: false);
                    }
                }
            }
            if (!applied) {
                return;
            }
            phraseGate.MarkCompleted(source.Generation);
            if (DocManager.Inst.MainScheduler != null) {
                RenderView.Inst.InvalidateAll();
            }
        }

        /// <summary>
        /// Bounded wait for the latest phrase-source build to land. Must not
        /// be called while holding the project lock.
        /// </summary>
        internal bool WaitPhraseSource(TimeSpan timeout) {
            return phraseGate.WaitFor(phraseGeneration, timeout);
        }

        internal void SetPhonemizerResponse(PhonemizerResponse response) {
            lock (this) {
                phonemizerResponse = response;
            }
        }

        private static void ApplyPhonemizerResponse(PhonemizerResponse response) {
            if (DocManager.Inst.Project.parts.Contains(response.part)) {
                response.part.SetPhonemizerResponse(response);
            }
            DocManager.Inst.Project.Validate(new ValidateOptions {
                SkipTiming = true,
                Part = response.part,
                SkipPhonemizer = true,
            });
            DocManager.Inst.ExecuteCmd(new PhonemizedNotification(response.part));
        }

        internal RenderPartRequest GetRenderRequest() {
            lock (this) {
                return new RenderPartRequest() {
                    part = this,
                    trackNo = trackNo,
                    phrases = renderPhrases.ToArray(),
                };
            }
        }

        public override UPart Clone() {
            return new UVoicePart() {
                name = name,
                comment = comment,
                trackNo = trackNo,
                position = position,
                notes = new SortedSet<UNote>(notes.Select(note => note.Clone())),
                curves = curves.Select(c => c.Clone()).ToList(),
                maskedCurves = maskedCurves.Select(c => c.Clone()).ToList(),
                Duration = Duration,
            };
        }
    }

    public class UWavePart : UPart {
        string _filePath;

        [YamlIgnore]
        public string FilePath {
            set {
                _filePath = value;
                name = Path.GetFileName(value);
            }
            get { return _filePath; }
        }

        [YamlMember(Order = 100)] public string relativePath;
        [YamlMember(Order = 101)] public double fileDurationMs;
        [YamlMember(Order = 102)] public int skip;
        [YamlMember(Order = 103)] public int trim;
        [YamlMember(Order = 104)] public int fadein;
        [YamlMember(Order = 105)] public int fadeout;

        [YamlIgnore]
        public override string DisplayName => Missing ? $"[Missing] {name}" : name;
        [YamlIgnore]
        public override int Duration {
            get => duration;
            set { }
        }
        [YamlIgnore] bool Missing { get; set; }
        [YamlIgnore] public float[] Samples { get; private set; }
        [YamlIgnore] public Task<Format.WavePeaks> Peaks { get; set; }

        [YamlIgnore] public int channels;
        [YamlIgnore] public int sampleRate;

        private int duration;

        public double GetSkipMs(UProject project) {
            return project.timeAxis.MsBetweenTickPos(position - skip, position);
        }

        public double GetTrimMs(UProject project) {
            return project.timeAxis.MsBetweenTickPos(End, End + trim);
        }

        public override int GetMinDurTick(UProject project) {
            return project.resolution;
        }

        public override int GetMaxPosiTick(UProject project) {
            return End - project.resolution;
        }

        public override UPart Clone() {
            var part = new UWavePart() {
                _filePath = _filePath,
                relativePath = relativePath,
                skip = skip,
                trim = trim,
            };
            part.Load(DocManager.Inst.Project);
            return part;
        }

        /// <summary>
        /// Builds a part on the same timeline but backed by in-memory samples instead of the
        /// file on disk. Audio to notes uses it to run a stem separator first and hand the
        /// vocals-only audio to the recognizer without touching the project's audio.
        /// The audio length comes from the samples, not from the source part: a separator may
        /// return a different length or sample rate than the file it was given.
        /// </summary>
        public static UWavePart FromSamples(UWavePart source, UProject project, float[] samples, int channels, int sampleRate) {
            var part = new UWavePart() {
                position = source.position,
                _filePath = source._filePath,
                relativePath = source.relativePath,
                skip = source.skip,
                trim = source.trim,
                fadein = source.fadein,
                fadeout = source.fadeout,
                channels = Math.Max(1, channels),
                sampleRate = sampleRate > 0 ? sampleRate : 44100,
                Samples = samples,
                Peaks = Task.FromResult<Format.WavePeaks>(null),
            };
            if (part.sampleRate > 0) {
                part.fileDurationMs = samples.Length / (double)part.channels / part.sampleRate * 1000;
            }
            part.UpdateDuration(project);
            return part;
        }

        private readonly object loadLockObj = new object();
        public void Load(UProject project) {
            try {
                using (var waveStream = Format.Wave.OpenFile(FilePath)) {
                    fileDurationMs = waveStream.TotalTime.TotalMilliseconds;
                    channels = waveStream.WaveFormat.Channels;
                }
            } catch (Exception e) {
                Log.Error(e, $"Failed to load wave part {FilePath}");
                Missing = true;
                if (fileDurationMs == 0) {
                    fileDurationMs = 10000;
                }
            }
            lock (loadLockObj) {
                if (Samples != null || Missing) {
                    Peaks = Task.FromResult<Format.WavePeaks>(null);
                    return;
                }
            }
            UpdateDuration(project);
            var key = new WorkGraph.WavePartKey(FilePath ?? string.Empty, skip, trim, fadein, fadeout, fileDurationMs);
            Peaks = Execution.AppSession.Current.Lanes.Io.RunAsync(() => {
                var (data, samples) = WorkGraph.WaveLoadWorkUnit.Load(Id, FilePath, key);
                if (!data.Missing && samples != null) {
                    lock (loadLockObj) {
                        sampleRate = data.SampleRate;
                        Samples = samples;
                    }
                }
                Execution.AppSession.Current.WorkGraph.PublishWaveData(data);
                return data.Peaks;
            }).AsTask();
        }

        public override void Validate(ValidateOptions options, UProject project, UTrack track) {
            UpdateDuration(project);
        }

        private void UpdateDuration(UProject project) {
            double fileStartMs = project.timeAxis.TickPosToMsPos(position - skip);
            int fileEnd = project.timeAxis.MsPosToTickPos(fileStartMs + fileDurationMs);
            duration = fileEnd - trim - position;
        }

        public override void BeforeSave(UProject project, UTrack track) {
            relativePath = Path.GetRelativePath(Path.GetDirectoryName(project.FilePath), FilePath);
        }

        public override void AfterLoad(UProject project, UTrack track) {
            try {
                FilePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project.FilePath), relativePath ?? ""));
            } catch {
                if (string.IsNullOrWhiteSpace(FilePath)) {
                    throw;
                }
            }
            Load(project);
        }

        /// <summary>
        /// The wave part's placement and trimmed pcm (fades applied to a copy; the
        /// document's <see cref="Samples"/> is never mutated). Used by the slot-based
        /// transport (playback and export).
        /// </summary>
        public (double offsetMs, double estimatedLengthMs, int channels, float[] pcm) GetTrimmedSamples(UProject project) {
            double offsetMs = project.timeAxis.TickPosToMsPos(position);
            double estimatedLengthMs = project.timeAxis.TickPosToMsPos(End) - offsetMs;
            int skipCount = (int)(GetSkipMs(project) * sampleRate / 1000) * channels;
            int trimCount = (int)(GetTrimMs(project) * sampleRate / 1000) * channels;
            int remainingCount = Samples.Length - skipCount - trimCount;
            if (remainingCount <= 0) {
                return (offsetMs, estimatedLengthMs, channels, new float[0]);
            }
            float[] trimmedSamples = new float[remainingCount];
            Array.Copy(Samples, skipCount, trimmedSamples, 0, remainingCount);

            int fadeinFrames = (int)(project.timeAxis.MsBetweenTickPos(position, position + fadein) * sampleRate / 1000);
            for (int i = 0; i < fadeinFrames && i * channels < remainingCount; i++) {
                float gain = (float)i / fadeinFrames;
                for (int j = 0; j < channels; j++) {
                    trimmedSamples[i * channels + j] *= gain;
                }
            }
            int fadeoutFrames = (int)(project.timeAxis.MsBetweenTickPos(End - fadeout, End) * sampleRate / 1000);
            for (int i = 0; i < fadeoutFrames && i * channels < remainingCount; i++) {
                float gain = (float)i / fadeoutFrames;
                for (int j = 0; j < channels; j++) {
                    int targetIdx = remainingCount - 1 - (i * channels + (channels - 1 - j));
                    if (targetIdx >= 0) {
                        trimmedSamples[targetIdx] *= gain;
                    }
                }
            }
            return (offsetMs, estimatedLengthMs, channels, trimmedSamples);
        }

    }
}

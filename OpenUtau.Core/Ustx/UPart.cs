using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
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
        public bool ClipToPart(ref int x0, ref double y0, ref int x1, ref double y1) =>
            Doc.PartDoc.ClipToSpan(Duration, ref x0, ref y0, ref x1, ref y1);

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

        /// <summary>
        /// Links the notes (Prev, Next, Extends), validates them, and validates the phonemes the part
        /// already holds. Only this mutable copy changes: phonemizing and phrase building are the
        /// work graph's, from the document (<c>DocValidationPipeline</c>).
        /// </summary>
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
            part.Load(DocManager.Inst.ProjectDoc);
            return part;
        }

        private readonly object loadLockObj = new object();
        public void Load(UProject project) {
            Load(project.timeAxis, project.resolution);
        }

        public void Load(Doc.ProjectDoc doc) {
            Load(doc.TimeAxis.CloneTimeAxis(), doc.Resolution);
        }

        private void Load(TimeAxis timeAxis, int resolution) {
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
            UpdateDuration(timeAxis, resolution);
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
            UpdateDuration(project.timeAxis, project.resolution);
        }

        private void UpdateDuration(TimeAxis timeAxis, int resolution) {
            double fileStartMs = timeAxis.TickPosToMsPos(position - skip);
            int fileEnd = timeAxis.MsPosToTickPos(fileStartMs + fileDurationMs);
            int ticks = fileEnd - trim - position;
            duration = ticks > 0 ? ticks : resolution;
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

    }
}

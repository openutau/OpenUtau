using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Format;
using OpenUtau.Core.DiffSinger;

namespace OpenUtau.Core.Editing {
    public class AddTailNote : BatchEdit {
        public string Name => name;

        private string lyric;
        private string name;

        public AddTailNote(string lyric, string name) {
            this.lyric = lyric;
            this.name = name;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            List<UNote> toAdd = new List<UNote>();
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            foreach (var note in notes) {
                if (note.lyric != lyric && (note.Next == null || note.Next.position > note.End + 120)) {
                    var addNote = project.CreateNote(note.tone, note.End, 120);
                    foreach (var exp in note.phonemeExpressions.OrderBy(exp => exp.index)) {
                        addNote.SetExpression(project, project.tracks[part.trackNo], exp.abbr, new float?[] { exp.value });
                    }
                    toAdd.Add(addNote);
                }
            }
            if (toAdd.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in toAdd) {
                note.lyric = lyric;
                docManager.ExecuteCmd(new AddNoteCommand(part, note));
            }
            docManager.EndUndoGroup();
        }
    }

    public class RemoveTailNote : BatchEdit {
        public string Name => name;

        private string lyric;
        private string name;

        public RemoveTailNote(string lyric, string name) {
            this.lyric = lyric;
            this.name = name;
        }

        bool NeedToBeRemoved(UNote note) {
            return note.lyric == lyric
                && (note.Next == null || note.Next.position > note.End);
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            List<UNote> toRemove = notes.Where(NeedToBeRemoved).ToList();
            if (toRemove.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in toRemove) {
                note.lyric = lyric;
                docManager.ExecuteCmd(new RemoveNoteCommand(part, note));
            }
            docManager.EndUndoGroup();
        }
    }

    public class AddBreathNote : BatchEdit {
        public string Name => name;

        private string lyric;
        private string name;

        public AddBreathNote(string lyric) {
            this.lyric = lyric;
            this.name = "pianoroll.menu.notes.addbreath";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            List<UNote> toAdd = new List<UNote>();
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            foreach (var note in notes) {
                if (note.lyric != lyric) {
                    int duration;
                    if (note.Prev == null) {
                        duration = 480;
                    } else if (note.Prev.lyric == lyric || note.position - 120 <= note.Prev.End) {
                        continue;
                    } else if (note.Prev.End < note.position - 960) {
                        duration = 480;
                    } else {
                        duration = note.position - note.Prev.End;
                    }
                    var addNote = project.CreateNote(note.tone, note.position - duration, duration);
                    foreach (var exp in note.phonemeExpressions.Where(exp => exp.index == 0)) {
                        addNote.SetExpression(project, project.tracks[part.trackNo], exp.abbr, new float?[] { exp.value });
                    }
                    toAdd.Add(addNote);
                }
            }
            if (toAdd.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in toAdd) {
                note.lyric = lyric;
                docManager.ExecuteCmd(new AddNoteCommand(part, note));
            }
            docManager.EndUndoGroup();
        }
    }

    public class Transpose : BatchEdit {
        public string Name => name;

        private int deltaNoteNum;
        private string name;

        public Transpose(int deltaNoteNum, string name) {
            this.deltaNoteNum = deltaNoteNum;
            this.name = name;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in notes) {
                docManager.ExecuteCmd(new MoveNoteCommand(part, note, 0, deltaNoteNum));
            }
            docManager.EndUndoGroup();
        }
    }

    public class QuantizeNotes : BatchEdit {
        public virtual string Name => name;

        private int quantize;
        private string name;

        public QuantizeNotes(int quantize) {
            this.quantize = quantize;
            name = $"pianoroll.menu.notes.quantize";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in notes) {
                int pos = note.position;
                int end = note.End;
                int newPos = (int)Math.Round(1.0 * pos / quantize) * quantize;
                int newEnd = (int)Math.Round(1.0 * end / quantize) * quantize;
                if (newPos != pos) {
                    docManager.ExecuteCmd(new MoveNoteCommand(part, note, newPos - pos, 0));
                    docManager.ExecuteCmd(new ResizeNoteCommand(part, note, newEnd - newPos - note.duration));
                } else if (newEnd != end) {
                    docManager.ExecuteCmd(new ResizeNoteCommand(part, note, newEnd - newPos - note.duration));
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class AutoLegato : BatchEdit {
        public virtual string Name => name;

        private string name;

        public AutoLegato() {
            name = $"pianoroll.menu.notes.autolegato";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            notes.Sort((a, b) => a.position.CompareTo(b.position));
            docManager.StartUndoGroup("command.batch.note", true);
            for (int i = 0; i < notes.Count - 1; i++) {
                docManager.ExecuteCmd(new ResizeNoteCommand(part, notes[i], notes[i + 1].position - notes[i].position - notes[i].duration));
            }
            docManager.EndUndoGroup();
        }
    }

    public class FixOverlap : BatchEdit {
        /// <summary>
        /// Fix overlapping notes.
        /// If multiple notes start at the same time, only the one with the highest tone will be kept
        /// If one notes's end is overlapped by another note, the end will be moved to the start of the next note
        /// </summary>
        public virtual string Name => name;

        private string name;

        public FixOverlap() {
            name = $"pianoroll.menu.notes.fixoverlap";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note");
            var currentNote = notes[0];
            foreach (var note in notes.Skip(1)) {
                if (note.position == currentNote.position) {
                    if (note.tone > currentNote.tone) {
                        docManager.ExecuteCmd(new RemoveNoteCommand(part, currentNote));
                        currentNote = note;
                    } else {
                        docManager.ExecuteCmd(new RemoveNoteCommand(part, note));
                    }
                } else if (note.position < currentNote.End) {
                    docManager.ExecuteCmd(new ResizeNoteCommand(part, currentNote, note.position - currentNote.End));
                    currentNote = note;
                } else {
                    currentNote = note;
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class CommonnoteCopy : BatchEdit {
        public virtual string Name => name;

        private string name;

        public CommonnoteCopy() {
            name = $"pianoroll.menu.notes.commonnotecopy";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            Commonnote.CopyToClipboard(notes, project);
        }
    }

    public class CommonnotePaste : BatchEdit {
        public virtual string Name => name;

        private string name;

        public CommonnotePaste() {
            name = $"pianoroll.menu.notes.commonnotepaste";
        }
        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = Commonnote.LoadFromClipboard(project);
            if (notes == null) {
                return;
            }
            int left = DocManager.Inst.playPosTick;
            int minPosition = notes.Select(note => note.position).Min();
            if (left < part.position) {
                return;
            }
            int offset = left - minPosition - part.position;
            notes.ForEach(note => note.position += offset);
            DocManager.Inst.StartUndoGroup("command.batch.note");
            DocManager.Inst.ExecuteCmd(new AddNoteCommand(part, notes));
            int minDurTick = part.GetMinDurTick(project);
            if (part.Duration < minDurTick) {
                DocManager.Inst.ExecuteCmd(new ResizeVoicePartCommand(project, part, minDurTick - part.Duration, false));
            }
            DocManager.Inst.EndUndoGroup();
        }
    }

    public class HanziToPinyin : BatchEdit {
        public virtual string Name => name;

        private string name;

        public HanziToPinyin() {
            name = "pianoroll.menu.notes.hanzitopinyin";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var pinyinResult = BaseChinesePhonemizer.Romanize(selectedNotes.Select(note => note.lyric));
            docManager.StartUndoGroup("command.batch.lyric", true);
            foreach (var t in Enumerable.Zip(selectedNotes, pinyinResult,
                (note, pinyin) => Tuple.Create(note, pinyin))) {
                docManager.ExecuteCmd(new ChangeNoteLyricCommand(part, t.Item1, t.Item2));
            }
            docManager.EndUndoGroup();
        }
    }

    public class LengthenCrossfade : BatchEdit {
        public virtual string Name => name;
        private string name;
        private double ratio;

        public LengthenCrossfade(double ratio) {
            name = "pianoroll.menu.notes.lengthencrossfade";
            this.ratio = ratio;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            var track = project.tracks[part.trackNo];
            foreach (var note in notes) {
                foreach (UPhoneme phoneme in part.phonemes) {
                    if (phoneme.Parent == note && phoneme.Prev != null && phoneme.PositionMs == phoneme.Prev.EndMs) {
                        var max = Math.Min(phoneme.maxOtoPreutter, phoneme.Prev.DurationMs - 5);
                        docManager.ExecuteCmd(new PhonemePreutterCommand(part, note, phoneme.index, phoneme, (float)(max - phoneme.autoPreutter)));
                        if (phoneme.autoOverlap > 0) {
                            var overlap = max * ratio;
                            if (overlap > phoneme.autoOverlap) {
                                docManager.ExecuteCmd(new PhonemeOverlapCommand(part, note, phoneme.index, phoneme, (float)(overlap - phoneme.autoOverlap)));
                            }
                        }
                    }
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class RandomizeTiming : BatchEdit {
        public virtual string Name => name;
        private string name;

        public RandomizeTiming() {
            name = "pianoroll.menu.notes.randomizetiming";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            const int maxTick = 20;
            int delta;
            Random random = new Random();
            foreach (var note in notes) {
                if (random.Next(2) == 0) { // +
                    var max = Math.Min(maxTick, (int)Math.Round(note.duration / 4f));
                    delta = random.Next(max / 4, max + 1);
                } else { // -
                    var max = maxTick;
                    if (note.Prev != null && note.Prev.End == note.position) {
                        max = Math.Min(maxTick, (int)Math.Round(note.Prev.duration / 4f));
                    }
                    delta = - random.Next(max / 4, max + 1);
                }
                
                if (note.Prev != null && note.Prev.End == note.position) {
                    docManager.ExecuteCmd(new ResizeNoteCommand(part, note.Prev, delta));
                }
                docManager.ExecuteCmd(new MoveNoteCommand(part, note, delta, 0));
                docManager.ExecuteCmd(new ResizeNoteCommand(part, note, -delta));
            }
            docManager.EndUndoGroup();
        }
    }

    public class RandomizePhonemeOffset : BatchEdit {
        public virtual string Name => name;
        private string name;

        public RandomizePhonemeOffset() {
            name = "pianoroll.menu.notes.randomizeoffset";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            const int maxTick = 20 ;
            Random random = new Random();
            foreach (var note in notes) {
                for (int i = 0; i < part.phonemes.Count; i++) {
                    UPhoneme phoneme = part.phonemes[i];
                    if (phoneme.Parent == note) {
                        if (random.Next(2) == 0) { // +
                            var tempo = project.timeAxis.GetBpmAtTick(phoneme.position);
                            var max = Math.Min(maxTick, (int)Math.Round(MusicMath.TempoTickToMs(tempo, phoneme.Duration) / 4));
                            docManager.ExecuteCmd(new PhonemeOffsetCommand(part, note, phoneme.index, random.Next(max / 4, max + 1)));
                        } else { // -
                            var max = maxTick;
                            if (phoneme.Prev != null && phoneme.Prev.End == phoneme.position) {
                                var tempo = project.timeAxis.GetBpmAtTick(part.phonemes[i - 1].position);
                                max = Math.Min(maxTick, (int)Math.Round(MusicMath.TempoTickToMs(tempo, part.phonemes[i - 1].Duration) / 4));
                            }
                            var delta = random.Next(max / 4, max + 1);
                            docManager.ExecuteCmd(new PhonemeOffsetCommand(part, note, phoneme.index, -delta));
                        }
                    }
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class RandomizeTuning : BatchEdit {
        public virtual string Name => name;
        private string name;
        private int max;

        public RandomizeTuning(int max) {
            name = "pianoroll.menu.notes.randomizetuning";
            this.max = max;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            Random random = new Random();
            foreach (var note in notes) {
                if (random.Next(2) == 0) { // +
                    docManager.ExecuteCmd(new ChangeNoteTuningCommand(part, note, random.Next(max / 4, max + 1)));
                } else { // -
                    var delta = random.Next(max / 4, max + 1);
                    docManager.ExecuteCmd(new ChangeNoteTuningCommand(part, note, -delta));
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class LoadRenderedPitch : BatchEdit {
        public virtual string Name => name;

        public bool IsAsync => true;

        private string name;

        public LoadRenderedPitch() {
            name = "pianoroll.menu.notes.loadrenderedpitch";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            RunAsync(
                project, part, selectedNotes, docManager,
                (current, total) => { }, CancellationToken.None);
        }

        public void RunAsync(
            UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
            // The pre-render pass holds the same ONNX locks for whole audio phrases, which
            // would cost one audio render per phrase of this edit.
            using var preRenderHold = PlaybackManager.Inst.HoldPreRender();
            RunInternal(
                project, part, selectedNotes, docManager,
                setProgressCallback, cancellationToken);
        }

        /// <summary>Live pitch only; must not replace <see cref="RunAsync"/> (BatchEdit interface).</summary>
        internal void RunLive(
            UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            CancellationToken cancellationToken, double pitchSteps, bool fastRealtime) {
            RunInternal(
                project, part, selectedNotes, docManager,
                (_, _) => { }, cancellationToken,
                recordUndo: false,
                showUnsupportedError: false,
                pitchSteps: pitchSteps,
                fastRealtime: fastRealtime);
        }

        void RunInternal(
            UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken,
            bool recordUndo = true, bool showUnsupportedError = true, double? pitchSteps = null,
            bool fastRealtime = false) {
            var renderer = project.tracks[part.trackNo].RendererSettings.Renderer;
            if (renderer == null || !renderer.SupportsRenderPitch) {
                if (showUnsupportedError) {
                    var e = new MessageCustomizableException(
                        "Current renderer doesn't support generating pitch curve", 
                        $"<translate:errors.editing.autopitch.unsupported>",
                        new Exception());
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                }
                return;
            }
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            var positions = notes.Select(n => n.position + part.position).ToHashSet();
            var phrases = Execution.AppSession.Current.WorkGraph
                .GetRenderPhrases(part)
                .Where(phrase => phrase.notes.Any(n => positions.Contains(phrase.position + n.position)))
                .ToArray();
            float minPitD = -1200;
            UExpressionDescriptor? pitdDescriptor = null;
            if (project.expressions.TryGetValue(Format.Ustx.PITD, out var descriptor)) {
                minPitD = descriptor.min;
                pitdDescriptor = descriptor;
            }

            int finished = 0;
            setProgressCallback(0, phrases.Length);
            // Points, not commands: one command per point meant a publish, a snapshot
            // invalidation and a validate merge each, tens of thousands of times.
            var points = new List<(int x, int y, int lastX, int lastY)>();
            // The model's own pitch goes into the rendered pitch masked curve too, for expression graphs to read.
            var cleared = new List<(int from, int to)>();
            var rendered = new List<(int x, float y)>();
            // A track whose graph prefers the pitch override keeps PITD as the user's own.
            bool prefersOverride = ExpressionGraph.ExpressionGraphProgram
                .PrefersPitchOverride(project, project.tracks[part.trackNo]);
            for (int ph_i = phrases.Count() - 1; ph_i >= 0; ph_i--) {
                var phrase = phrases[ph_i];
                Render.RenderPitchResult result;
                if (pitchSteps.HasValue && renderer is DiffSingerRenderer diffSingerRenderer) {
                    result = diffSingerRenderer.LoadRenderedPitchLive(
                        phrase, positions, pitchSteps.Value, fastRealtime);
                } else {
                    result = renderer.LoadRenderedPitch(phrase, positions);
                }
                if (result == null) {
                    continue;
                }
                int clearedBefore = cleared.Count;
                int phraseStart = phrase.position - part.position;
                CollectRenderedPitch(result, phraseStart, phrase.duration, cleared, rendered);
                // The result's padding (1 s for Voicevox) overlaps the neighbouring phrases; only clear the
                // phrase's own span, so their rendered pitch is not erased.
                ClampRanges(cleared, clearedBefore, phraseStart - phrase.leading, phraseStart + phrase.duration);
                // TODO: Optimize interpolation.
                if (cancellationToken.IsCancellationRequested) break;
                if (prefersOverride) {
                    finished += 1;
                    setProgressCallback(finished, phrases.Length);
                    continue;
                }
                // Take the first negative tick before start and the first tick after end for each segment;
                // Reverse traversal, so that when the score slices are too close, priority is given to covering the consonant pitch of the next segment, reducing the impact on vowels.
                foreach (var (start, end) in DiffSingerRetake.GetRetakeFrameRanges(
                    result.retakeMask, result.tones.Length)) {
                    int? lastX = null;
                    int? lastY = null;
                    for (int i = start; i < end; i++) {
                        if (result.tones[i] < 0) {
                            continue;
                        }
                        // Padding and inter-phoneme gap frames are silence: the
                        // pitch model's output there is an artifact, and writing
                        // it back produces a spike at the phrase/gap boundary.
                        if (result.voiced != null && i < result.voiced.Length && !result.voiced[i]) {
                            continue;
                        }
                        int x = phrase.position - part.position + (int)result.ticks[i];
                        if (result.ticks[i] < 0) {
                            if (i + 1 < result.ticks.Length && result.ticks[i + 1] > 0) { } else
                                continue;
                        }
                        if (x >= phrase.position + phrase.duration) {
                            i = end - 1;
                        }
                        int pitchIndex = Math.Clamp((x - (phrase.position - part.position - phrase.leading)) / 5, 0, phrase.pitches.Length - 1);
                        float basePitch = phrase.pitchesBeforeDeviation[pitchIndex];
                        int y = (int)(result.tones[i] * 100 - basePitch);
                        lastX ??= x;
                        lastY ??= y;
                        if (y > minPitD) {
                            points.Add((x, y, lastX.Value, lastY.Value));
                        }
                        lastX = x;
                        lastY = y;
                    }
                }
                finished += 1;
                setProgressCallback(finished, phrases.Length);
            }

            if (points.Count == 0 && cleared.Count == 0) {
                return;
            }
            var validateOptions = new ValidateOptions {
                SkipTiming = true,
                Part = part,
                SkipPhonemizer = true,
                SkipPhoneme = true,
            };
            Execution.AppSession.Current.Lanes.Ui.TryPost(() => {
                var all = new List<UCommand>();
                if (points.Count > 0 && pitdDescriptor != null) {
                    // Same curve as one command per point, but one undo step and one publish.
                    // part.curves is only touched here, on the UI thread.
                    var curve = part.curves.FirstOrDefault(c => c.abbr == Format.Ustx.PITD);
                    var oldXs = curve?.xs.ToArray();
                    var oldYs = curve?.ys.ToArray();
                    var edited = curve?.Clone() ?? new UCurve(pitdDescriptor);
                    foreach (var (x, y, lastX, lastY) in points) {
                        edited.Set(x,
                            (int)Math.Clamp(y, pitdDescriptor.min, pitdDescriptor.max),
                            lastX,
                            (int)Math.Clamp(lastY, pitdDescriptor.min, pitdDescriptor.max));
                    }
                    all.Add(new MergedSetCurveCommand(project, part, Format.Ustx.PITD,
                        oldXs, oldYs, edited.xs.ToArray(), edited.ys.ToArray()));
                }
                if (cleared.Count > 0 && project.expressions.ContainsKey(Format.Ustx.RPIT)) {
                    var curve = part.maskedCurves.FirstOrDefault(c => c.abbr == Format.Ustx.RPIT)?.Clone()
                        ?? new UMaskedCurve(Format.Ustx.RPIT);
                    // Every retaken range first, so neighbouring phrases don't clear each other's values.
                    foreach (var (from, to) in cleared) {
                        curve.Clear(from, to);
                    }
                    curve.SetValues(rendered);
                    all.Add(new ReplaceMaskedCurveCommand(part, Format.Ustx.RPIT, curve));
                }
                if (recordUndo) {
                    docManager.StartUndoGroup("command.batch.note", true);
                    all.ForEach(docManager.ExecuteCmd);
                    docManager.EndUndoGroup();
                } else {
                    docManager.ApplyTransient(all, validateOptions, preRender: !fastRealtime);
                }
            });
        }

        /// <summary>
        /// Limits the ranges from <paramref name="startIndex"/> on to [<paramref name="min"/>, <paramref name="max"/>],
        /// dropping those left empty. A phrase's result also covers its silent padding, which overlaps the
        /// neighbouring phrases; clearing the pitch stored there would erase pitch the phrase does not own.
        /// </summary>
        internal static void ClampRanges(List<(int from, int to)> ranges, int startIndex, int min, int max) {
            for (int i = ranges.Count - 1; i >= startIndex; i--) {
                var (from, to) = ranges[i];
                from = Math.Max(from, min);
                to = Math.Min(to, max);
                if (from >= to) {
                    ranges.RemoveAt(i);
                } else {
                    ranges[i] = (from, to);
                }
            }
        }

        /// <summary>
        /// A result's pitch resampled onto the masked curve grid, in absolute cents: the part-relative tick ranges it
        /// retakes, and values on the grid between voiced frames, linear from frame to frame. Padding, unvoiced
        /// frames and rests leave gaps.
        /// </summary>
        /// <param name="offset">The part-relative tick of the result's tick 0, i.e. of the phrase.</param>
        /// <param name="limit">The last tick of the phrase, relative to it; frames after it are padding.</param>
        internal static void CollectRenderedPitch(Render.RenderPitchResult result, int offset, int limit,
                List<(int from, int to)> cleared, List<(int x, float y)> values) {
            bool Voiced(int i) => result.tones[i] >= 0 && result.ticks[i] <= limit
                && (result.voiced == null || i >= result.voiced.Length || result.voiced[i]);
            foreach (var (start, end) in DiffSingerRetake.GetRetakeFrameRanges(result.retakeMask, result.tones.Length)) {
                cleared.Add((offset + (int)Math.Floor(result.ticks[start]), offset + (int)Math.Ceiling(result.ticks[end - 1])));
                int i = start;
                while (i < end) {
                    if (!Voiced(i)) {
                        i++;
                        continue;
                    }
                    int last = i;
                    while (last + 1 < end && Voiced(last + 1)) {
                        last++;
                    }
                    // Grid ticks from the first voiced frame to the last, linear between the frames around each.
                    int k = i;
                    int first = (int)Math.Ceiling((offset + result.ticks[i]) / UMaskedCurve.interval) * UMaskedCurve.interval;
                    for (int x = first; x <= offset + result.ticks[last]; x += UMaskedCurve.interval) {
                        double tick = x - offset;
                        while (k < last && result.ticks[k + 1] <= tick) {
                            k++;
                        }
                        float y = k == last || result.ticks[k + 1] == result.ticks[k]
                            ? result.tones[k]
                            : (float)(result.tones[k] + (tick - result.ticks[k]) / (result.ticks[k + 1] - result.ticks[k])
                                * (result.tones[k + 1] - result.tones[k]));
                        values.Add((x, y * 100));
                    }
                    i = last + 1;
                }
            }
        }
    }

    public class BakePitch : BatchEdit {
        public virtual string Name => name;
        private string name;
        public BakePitch() {
            name = "pianoroll.menu.notes.bakepitch";
        }

        struct Point {
            public int X;
            public double Y;
            public PitchPointShape shape;
            public Point(int X, double Y, PitchPointShape shape = PitchPointShape.l) {
                this.X = X;
                this.Y = Y;
                this.shape = shape;
            }

            public Point ChangeShape(PitchPointShape shape) {
                return new Point(X, Y, shape);
            }
        }

        double deltaY(Point pt, Point lineStart, Point lineEnd, PitchPointShape shape) {
            return pt.Y - MusicMath.InterpolateShape(lineStart.X, lineEnd.X, lineStart.Y, lineEnd.Y, pt.X, shape);
        }

        PitchPointShape DetermineShape(Point start, Point middle, Point end) {
            if (start.Y == end.Y) {
                return PitchPointShape.l;
            }
            var k = (middle.Y - start.Y) / (end.Y - start.Y);
            if (k > 0.67) {
                return PitchPointShape.o;
            }
            if (k < 0.33) {
                return PitchPointShape.i;
            }
            return PitchPointShape.l;
        }

        //reference: https://github.com/sdercolin/utaformatix3/blob/0f026f7024386ca8362972043c3471c6f2ac9859/src/main/kotlin/process/RdpSimplification.kt#L43
        /*
        * The Ramer–Douglas–Peucker algorithm is a line simplification algorithm
        * for reducing the number of points used to define its shape.
        *
        * Wikipedia: https://en.wikipedia.org/wiki/Ramer%E2%80%93Douglas%E2%80%93Peucker_algorithm
        * Implementation reference: https://rosettacode.org/wiki/Ramer-Douglas-Peucker_line_simplification
        * */
        //perpendicularDistance is replaced with deltaY, because the units of X and Y are different. 
        //result doesn't contain the last point to enhance performance in recursion
        List<Point> simplifyShape(List<Point> pointList, Double epsilon) {
            if (pointList.Count <= 2) {
                return pointList;
            }

            // Determine line shape
            var middlePoint = pointList[pointList.Count / 2];
            var startPoint = pointList[0];
            var endPoint = pointList[^1];
            var shape = DetermineShape(startPoint, middlePoint, endPoint);

            // Find the point with the maximum distance from line between start and end
            var dmax = 0.0;
            var index = 0;
            var end = pointList.Count - 1;
            for (var i = 1; i < end; i++) {
                var d = Math.Abs(deltaY(pointList[i], pointList[0], pointList[end], shape));
                if (d > dmax) {
                    index = i;
                    dmax = d;
                }
            }
            // If max distance is greater than epsilon, recursively simplify
            List<Point> results = new List<Point>();
            if (dmax > epsilon) {
                // Recursive call
                var recResults1 = simplifyShape(pointList.GetRange(0, index + 1), epsilon);
                var recResults2 = simplifyShape(pointList.GetRange(index, pointList.Count - index), epsilon);

                // Build the result list
                results.AddRange(recResults1);
                results.AddRange(recResults2);
                if (results.Count < 2) {
                    throw new Exception("Problem assembling output");
                }
            } else {
                //Just return the start point
                results.Add(pointList[0].ChangeShape(shape));
            }
            return results;
        }

        public static int LastIndexOfMin<T>(IList<T> self, Func<T, double> selector, int startIndex, int endIndex) {
            if (self == null) {
                throw new ArgumentNullException("self");
            }

            if (self.Count == 0) {
                throw new ArgumentException("List is empty.", "self");
            }

            var min = selector(self[endIndex - 1]);
            int minIndex = endIndex - 1;

            for (int i = endIndex - 1; i >= startIndex; --i) {
                var value = selector(self[i]);
                if (value < min) {
                    min = value;
                    minIndex = i;
                }
            }

            return minIndex;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            TimeAxis timeAxis = project.timeAxis;
            const int pitchInterval = 5;
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            var positions = notes.Select(n => n.position + part.position).ToHashSet();
            var phrases = Execution.AppSession.Current.WorkGraph
                .GetRenderPhrases(part)
                .Where(phrase => phrase.notes.Any(n => positions.Contains(phrase.position + n.position)));
            float minPitD = -1200;
            if (project.expressions.TryGetValue(Format.Ustx.PITD, out var descriptor)) {
                minPitD = descriptor.min;
            }
            //Dictionary from note start tick to pitch point
            //value is a tuple of (starttick, endtick, pitch points)
            //Here starttick and endtick are project absolute tick, and pitch points are ms relative to the starttick
            var pitchPointsPerNote = new Dictionary<int, Tuple<int, int, List<PitchPoint>>>();
            foreach (var phrase in phrases) {
                var pitchStart = -phrase.leading;
                //var ticks = Enumerable.Range(0, phrase.duration).Select(i => i * 5).ToArray();
                var pitches = phrase.pitches;
                var points = Enumerable.Zip(
                    Enumerable.Range(0, pitches.Length),
                    pitches,
                    (i, pitch) => new Point(pitchStart + i * pitchInterval, pitch)
                ).ToList();

                //Reduce pitch point
                var mustIncludeIndices = phrase.notes
                    .SelectMany(n => new[] {
                        n.position,
                        n.duration>160 ? n.end-80 : n.position+n.duration/2 })
                    .Select(t => (t - pitchStart) / pitchInterval)
                    .Prepend(0)
                    .Append(points.Count - 1)
                    .ToList();
                //pairwise(mustIncludePointIndices) 
                points = mustIncludeIndices.Zip(mustIncludeIndices.Skip(1),
                        (a, b) => simplifyShape(points.GetRange(a, b - a), 10))
                    .SelectMany(x => x).Append(points[^1]).ToList();

                //determine where to distribute pitch point
                int idx = 0;
                //note_boundary[i] is the index of the first pitch point after the end of note i
                var note_boundaries = new int[phrase.notes.Length + 1];
                note_boundaries[0] = 2;
                foreach (int i in Enumerable.Range(0, phrase.notes.Length)) {
                    var note = phrase.notes[i];
                    while (idx < points.Count
                        && points[idx].X < note.end) {
                        idx++;
                    }
                    note_boundaries[i + 1] = idx;
                }
                //if there is zero point in the note, adjusted_boundaries is the index of the last zero point
                //otherwise, it is the index of the pitch point with minimal y-distance to the note
                var adjusted_boundaries = new int[phrase.notes.Length + 1];
                adjusted_boundaries[0] = 2;
                foreach (int i in Enumerable.Range(0, phrase.notes.Length - 1)) {
                    var note = phrase.notes[i];
                    var notePitch = note.tone * 100;
                    //var zero_point = points.FindIndex(note_boundaries[i], note_boundaries[i + 1] - note_boundaries[i], p => p.Y == 0);
                    var zero_point = Enumerable.Range(0, note_boundaries[i + 1] - note_boundaries[i])
                        .Select(j => note_boundaries[i + 1] - 1 - j)
                        .Where(j => (points[j].Y - notePitch) * (points[j - 1].Y - notePitch) <= 0)
                        .DefaultIfEmpty(-1)
                        .First();
                    if (zero_point != -1) {
                        adjusted_boundaries[i + 1] = zero_point + 1;
                    } else {
                        adjusted_boundaries[i + 1] = LastIndexOfMin(points, p => Math.Abs(p.Y - notePitch), note_boundaries[i], note_boundaries[i + 1]) + 2;
                    }
                }
                adjusted_boundaries[^1] = note_boundaries[^1];
                //distribute pitch point to each note
                foreach (int i in Enumerable.Range(0, phrase.notes.Length)) {
                    var note = phrase.notes[i];
                    var pitch = points.GetRange(adjusted_boundaries[i] - 2, adjusted_boundaries[i + 1] - (adjusted_boundaries[i] - 2))
                        .Select(p => new PitchPoint(
                            (float)timeAxis.MsBetweenTickPos(note.position + part.position, p.X + part.position),
                            (float)(p.Y - note.tone * 100) / 10,
                            p.shape))
                        .ToList();
                    pitchPointsPerNote[note.position + phrase.position - part.position]
                        = Tuple.Create(
                            points[adjusted_boundaries[i] - 2].X + phrase.position,
                            points[adjusted_boundaries[i + 1] - 1].X + phrase.position,
                            pitch);
                }
            }
            docManager.StartUndoGroup("command.batch.note", true);
            //Apply pitch points to notes
            foreach (var note in notes) {
                if (pitchPointsPerNote.TryGetValue(note.position, out var tickRangeAndPitch)) {
                    var pitch = tickRangeAndPitch.Item3;
                    docManager.ExecuteCmd(new ResetPitchPointsCommand(part, note));
                    int index = 0;
                    foreach (var point in pitch) {
                        docManager.ExecuteCmd(new AddPitchPointCommand(part, note, point, index));
                        index++;
                    }
                    docManager.ExecuteCmd(new DeletePitchPointCommand(part, note, index));
                    docManager.ExecuteCmd(new DeletePitchPointCommand(part, note, index));
                    var lastPitch = note.pitch.data[^1];
                    docManager.ExecuteCmd(new MovePitchPointCommand(part, lastPitch, 0, -lastPitch.Y));

                }
            }
            //Erase PITD curve that has been converted to pitch points
            foreach (var note in notes) {
                if (pitchPointsPerNote.TryGetValue(note.position, out var tickRangeAndPitch)) {
                    var start = tickRangeAndPitch.Item1 - part.position;
                    var end = tickRangeAndPitch.Item2 - part.position;
                    docManager.ExecuteCmd(new PasteCurveCommand(project, part, Format.Ustx.PITD,
                        start, 0,
                        end, 0));
                }
            }
            //Clear vibratos for selected notes
            foreach (var note in notes) {
                if (note.vibrato.length > 0) {
                    docManager.ExecuteCmd(new VibratoLengthCommand(part, note, 0));
                }
            }
            //Clear MOD+ expressions for selected notes
            docManager.ExecuteCmd(new SetNotesSameExpressionCommand(DocManager.Inst.Project, project.tracks[part.trackNo], part, notes, "mod+", null));
            docManager.EndUndoGroup();
        }
    }

    public class BakePointsToPITD : BatchEdit {
        public virtual string Name => name;
        private string name;
        public BakePointsToPITD() {
            name = "pianoroll.menu.notes.bakpointstopitd";
        }

        public struct SavedVibrato {
            public float length, period, depth, @in, @out, shift, drift, volLink;
        }

        public class TransferPitchToPitdCommand : PartCommand {
            Dictionary<UNote, List<PitchPoint>> oldPitches = new();
            Dictionary<UNote, List<PitchPoint>> newPitches = new();
            Dictionary<UNote, SavedVibrato> oldVibratos = new();
            
            UCurve pitdCurve;
            List<int> oldCurveXs;
            List<int> oldCurveYs;
            List<int> newCurveXs;
            List<int> newCurveYs;

            UCurve dynCurve;
            List<int> oldDynXs;
            List<int> oldDynYs;
            List<int> newDynXs;
            List<int> newDynYs;

            public TransferPitchToPitdCommand(UProject project, UVoicePart part, UCurve pitdCurve, UCurve dynCurve) : base(project, part) {
                this.pitdCurve = pitdCurve;
                this.oldCurveXs = new List<int>(pitdCurve.xs);
                this.oldCurveYs = new List<int>(pitdCurve.ys);

                this.dynCurve = dynCurve;
                if (dynCurve != null) {
                    this.oldDynXs = new List<int>(dynCurve.xs);
                    this.oldDynYs = new List<int>(dynCurve.ys);
                }
            }
            public void AddNoteState(UNote note) {
                oldPitches[note] = note.pitch.data.Select(p => new PitchPoint(p.X, p.Y, p.shape)).ToList();
                
                newPitches[note] = new List<PitchPoint> {
                    new PitchPoint(-25f, 0f, PitchPointShape.io),
                    new PitchPoint(0f, 0f, PitchPointShape.io)
                };

                var v = note.vibrato;
                oldVibratos[note] = new SavedVibrato { 
                    length = v.length, period = v.period, depth = v.depth, 
                    @in = v.@in, @out = v.@out, shift = v.shift, drift = v.drift, volLink = v.volLink
                };
            }
            public void SetNewCurveData(List<int> pXs, List<int> pYs, List<int> dXs, List<int> dYs) {
                newCurveXs = pXs;
                newCurveYs = pYs;
                newDynXs = dXs;
                newDynYs = dYs;
            }
            public override void Execute() {
                foreach (var kvp in newPitches) {
                    kvp.Key.pitch.data.Clear();
                    kvp.Key.pitch.data.AddRange(kvp.Value);
                    kvp.Key.vibrato.length = 0; 
                    kvp.Key.vibrato.depth = 0;
                    kvp.Key.vibrato.volLink = 0;
                }
                
                pitdCurve.xs.Clear();
                pitdCurve.ys.Clear();
                pitdCurve.xs.AddRange(newCurveXs);
                pitdCurve.ys.AddRange(newCurveYs);

                if (dynCurve != null && newDynXs != null) {
                    dynCurve.xs.Clear();
                    dynCurve.ys.Clear();
                    dynCurve.xs.AddRange(newDynXs);
                    dynCurve.ys.AddRange(newDynYs);
                }
            }
            public override void Unexecute() {
                foreach (var kvp in oldPitches) {
                    kvp.Key.pitch.data.Clear();
                    kvp.Key.pitch.data.AddRange(kvp.Value);
                }
                foreach (var kvp in oldVibratos) {
                    var target = kvp.Key.vibrato;
                    var src = kvp.Value;
                    target.length = src.length;
                    target.period = src.period;
                    target.depth = src.depth;
                    target.@in = src.@in;
                    target.@out = src.@out;
                    target.shift = src.shift;
                    target.drift = src.drift;
                    target.volLink = src.volLink;
                }

                pitdCurve.xs.Clear();
                pitdCurve.ys.Clear();
                pitdCurve.xs.AddRange(oldCurveXs);
                pitdCurve.ys.AddRange(oldCurveYs);

                if (dynCurve != null && oldDynXs != null) {
                    dynCurve.xs.Clear();
                    dynCurve.ys.Clear();
                    dynCurve.xs.AddRange(oldDynXs);
                    dynCurve.ys.AddRange(oldDynYs);
                }
            }
            public override string ToString() => "pianoroll.menu.notes.bakpointstopitd";
        }

        private double GetShapeWeight(double t, PitchPointShape shape) {
            switch (shape) {
                case PitchPointShape.i: return 1.0 - Math.Cos(t * Math.PI / 2.0); 
                case PitchPointShape.o: return Math.Sin(t * Math.PI / 2.0);       
                case PitchPointShape.io: return 0.5 * (1.0 - Math.Cos(t * Math.PI)); 
                case PitchPointShape.l: default: return t;                        
            }
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) return;

            var pitdCurve = part.curves.FirstOrDefault(c => c.abbr == "pitd");
            if (pitdCurve == null) {
                if (project.expressions.TryGetValue("pitd", out var pitdDesc)) {
                    pitdCurve = new UCurve(pitdDesc);
                    part.curves.Add(pitdCurve);
                } else {
                    return;
                }
            }

            var dynCurve = part.curves.FirstOrDefault(c => c.abbr == "dyn");
            if (dynCurve == null) {
                if (project.expressions.TryGetValue("dyn", out var dynDesc)) {
                    dynCurve = new UCurve(dynDesc);
                    part.curves.Add(dynCurve);
                }
            }

            var command = new TransferPitchToPitdCommand(project, part, pitdCurve, dynCurve);
            
            List<int> tempXs = new List<int>(pitdCurve.xs);
            List<int> tempYs = new List<int>(pitdCurve.ys);
            List<int> tempDynXs = dynCurve != null ? new List<int>(dynCurve.xs) : null;
            List<int> tempDynYs = dynCurve != null ? new List<int>(dynCurve.ys) : null;

            int sampleInterval = 1;

            foreach (var note in notes) {
                command.AddNoteState(note); 

                double noteStartMs = project.timeAxis.TickPosToMsPos(note.position);
                double noteEndMs = project.timeAxis.TickPosToMsPos(note.position + note.duration);
                double noteMs = noteEndMs - noteStartMs;

                float minMs = -40f; 
                float maxMs = (float)noteMs + 40f;

                if (note.pitch.data.Count > 0) {
                    minMs = Math.Min(minMs, note.pitch.data.Min(p => p.X));
                    maxMs = Math.Max(maxMs, note.pitch.data.Max(p => p.X));
                }

                int startTick = project.timeAxis.MsPosToTickPos(noteStartMs + minMs);
                int endTick = project.timeAxis.MsPosToTickPos(noteStartMs + maxMs);

                double vLengthMs = noteMs * (note.vibrato.length / 100.0);
                double vStartMs = noteMs - vLengthMs;
                bool hasVolLink = dynCurve != null && note.vibrato.length > 0 && note.vibrato.volLink != 0;

                for (int i = tempXs.Count - 1; i >= 0; i--) {
                    if (tempXs[i] >= startTick && tempXs[i] <= endTick) {
                        tempXs.RemoveAt(i);
                        tempYs.RemoveAt(i);
                    }
                }

                if (hasVolLink) {
                    for (int i = tempDynXs.Count - 1; i >= 0; i--) {
                        if (tempDynXs[i] >= startTick && tempDynXs[i] <= endTick) {
                            tempDynXs.RemoveAt(i);
                            tempDynYs.RemoveAt(i);
                        }
                    }
                }

                for (int t = startTick; t <= endTick; t += sampleInterval) {
                    double currentMs = project.timeAxis.TickPosToMsPos(t) - noteStartMs;
                    
                    float currentY = 0;
                    if (note.pitch.data.Count > 1) {
                        var sortedPitches = note.pitch.data.OrderBy(p => p.X).ToList();
                        if (currentMs <= sortedPitches.First().X) {
                            currentY = sortedPitches.First().Y;
                        } else if (currentMs >= sortedPitches.Last().X) {
                            currentY = sortedPitches.Last().Y;
                        } else {
                            for (int i = 0; i < sortedPitches.Count - 1; i++) {
                                var p1 = sortedPitches[i];
                                var p2 = sortedPitches[i + 1];
                                if (currentMs >= p1.X && currentMs <= p2.X) {
                                    double ratio = (currentMs - p1.X) / (p2.X - p1.X);
                                    currentY = (float)(p1.Y + (p2.Y - p1.Y) * GetShapeWeight(ratio, p1.shape));
                                    break;
                                }
                            }
                        }
                    }

                    float pitchCents = currentY * 10f;
                    if (currentMs < 0) {
                        var prevNote = part.notes.LastOrDefault(n => n.position < note.position);
                        if (prevNote != null) {
                            float diffCents = (note.tone - prevNote.tone) * 100f;
                            if (currentMs <= -25) {
                                pitchCents += diffCents;
                            } else {
                                double ratio = (currentMs - (-25)) / 25.0;
                                double weight = 0.5 * (1.0 - Math.Cos(ratio * Math.PI));
                                pitchCents += diffCents * (float)(1.0 - weight);
                            }
                        }
                    }

                    float vibratoCents = 0;
                    float dynVibrato = 0;
                    if (note.vibrato.length > 0 && note.vibrato.period > 0 && currentMs >= vStartMs && currentMs <= noteMs) {
                        double vt = currentMs - vStartMs;
                        double env = 1.0;
                        double inMs = vLengthMs * (note.vibrato.@in / 100.0);
                        double outMs = vLengthMs * (note.vibrato.@out / 100.0);

                        if (inMs > 0 && vt < inMs) env = vt / inMs;
                        else if (outMs > 0 && vt > vLengthMs - outMs) env = (vLengthMs - vt) / outMs;

                        double phaseOffset = 2 * Math.PI * (note.vibrato.shift / 100.0);
                        double pureSine = env * Math.Sin(2 * Math.PI * (vt / note.vibrato.period) + phaseOffset);
                        vibratoCents = (float)(note.vibrato.depth * pureSine + env * note.vibrato.depth * (note.vibrato.drift / 100.0));
                        if (hasVolLink) dynVibrato = (float)(note.vibrato.volLink * pureSine * 0.6);
                    }

                    tempXs.Add(t);
                    tempYs.Add((int)Math.Round(pitchCents + vibratoCents));
                    if (hasVolLink) {
                        tempDynXs.Add(t);
                        tempDynYs.Add((int)Math.Round(dynCurve.Sample(t) + dynVibrato));
                    }
                }
            }

            var sortedPitd = tempXs.Zip(tempYs, (x, y) => new { x, y }).OrderBy(item => item.x).DistinctBy(i => i.x).ToList();
            List<int> finalDynXs = null;
            List<int> finalDynYs = null;
            if (tempDynXs != null) {
                var sortedDyn = tempDynXs.Zip(tempDynYs, (x, y) => new { x, y }).OrderBy(item => item.x).DistinctBy(i => i.x).ToList();
                finalDynXs = sortedDyn.Select(i => i.x).ToList();
                finalDynYs = sortedDyn.Select(i => i.y).ToList();
            }

            command.SetNewCurveData(sortedPitd.Select(i => i.x).ToList(), sortedPitd.Select(i => i.y).ToList(), finalDynXs, finalDynYs);

            docManager.StartUndoGroup("command.batch.transfer_pitch_to_pitd", true);
            docManager.ExecuteCmd(command);
            docManager.EndUndoGroup();
        }
    }

    public class SimplifyPitchPoints : BatchEdit {
        public virtual string Name => name;
        private string name;
        public SimplifyPitchPoints() {
            name = "pianoroll.menu.notes.simplifypitchpoints";
        }

        private List<PitchPoint> SimplifyDP(List<PitchPoint> points, float epsilon) {
            if (points.Count <= 2) return points;

            double maxError = 0;
            int maxIndex = 0;

            float x1 = points.First().X;
            float y1 = points.First().Y;
            float x2 = points.Last().X;
            float y2 = points.Last().Y;

            for (int i = 1; i < points.Count - 1; i++) {
                float x0 = points[i].X;
                float y0 = points[i].Y;

                float yInt;
                if (x2 == x1) {
                    yInt = y1;
                } else {
                    yInt = y1 + (x0 - x1) * (y2 - y1) / (x2 - x1);
                }

                double error = Math.Abs(y0 - yInt);
                if (error > maxError) {
                    maxError = error;
                    maxIndex = i;
                }
            }

            if (maxError > epsilon) {
                var left = SimplifyDP(points.GetRange(0, maxIndex + 1), epsilon);
                var right = SimplifyDP(points.GetRange(maxIndex, points.Count - maxIndex), epsilon);

                left.RemoveAt(left.Count - 1);
                left.AddRange(right);
                return left;
            } else {
                return new List<PitchPoint> { points.First(), points.Last() };
            }
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) return;

            float toleranceEpsilon = 2f; 
            
            var pendingChanges = new Dictionary<UNote, List<PitchPoint>>();

            foreach (var note in notes) {
                if (note.pitch.data.Count > 2) {
                    var newPoints = SimplifyDP(note.pitch.data, toleranceEpsilon);
                    
                    if (newPoints.Count < note.pitch.data.Count) {
                        pendingChanges[note] = newPoints;
                    }
                }
            }

            if (pendingChanges.Count > 0) {
                docManager.StartUndoGroup("command.batch.simplify_pitch", true);

                foreach (var kvp in pendingChanges) {
                    var note = kvp.Key;
                    var newPoints = kvp.Value;

                    docManager.ExecuteCmd(new ResetPitchPointsCommand(part, note));
                    
                    int index = 0;
                    foreach (var point in newPoints) {
                        var clonedPoint = new PitchPoint(point.X, point.Y, PitchPointShape.io);
                        docManager.ExecuteCmd(new AddPitchPointCommand(part, note, clonedPoint, index));
                        index++;
                    }
                    
                    docManager.ExecuteCmd(new DeletePitchPointCommand(part, note, index));
                    docManager.ExecuteCmd(new DeletePitchPointCommand(part, note, index));
                }

                docManager.EndUndoGroup();
            }
        }
    }

    public class RefreshRealCurves : BatchEdit {
        public virtual string Name => name;

        public bool IsAsync => true;

        private string name;

        public RefreshRealCurves() {
            name = "pianoroll.menu.notes.refreshrealcurves";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            RunAsync(
                project, part, selectedNotes, docManager,
                (current, total) => { }, CancellationToken.None);
        }

        public void RunAsync(
            UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
            var renderer = project.tracks[part.trackNo].RendererSettings.Renderer;
            if (renderer == null || !renderer.SupportsRealCurve) {
                docManager.ExecuteCmd(new ErrorMessageNotification("Not supported"));
                return;
            }

            // Same reason as LoadRenderedPitch: the variance runs need the locks the
            // pre-render pass holds for whole audio phrases.
            using var preRenderHold = PlaybackManager.Inst.HoldPreRender();
            var partPhrases = Execution.AppSession.Current.WorkGraph.GetRenderPhrases(part);
            int finished = 0;
            setProgressCallback(0, partPhrases.Count);
            var curveDict = new Dictionary<string, UCurve?>();
            var newXsDict = new Dictionary<string, List<int>>();
            var newYsDict = new Dictionary<string, List<int>>();
            for (int ph_i = 0; ph_i < partPhrases.Count; ++ph_i) {
                var phrase = partPhrases[ph_i];
                var results = renderer.LoadRenderedRealCurves(phrase);
                if (results.Count == 0) {
                    continue;
                }
                if (cancellationToken.IsCancellationRequested) break;
                foreach (var result in results) {
                    if (!curveDict.ContainsKey(result.abbr)) {
                        var curve = part.curves.FirstOrDefault(c => c.abbr == result.abbr);
                        curveDict[result.abbr] = curve;
                        newXsDict[result.abbr] = new List<int>();
                        newYsDict[result.abbr] = new List<int>();
                    }
                    var xs = newXsDict[result.abbr];
                    var ys = newYsDict[result.abbr];
                    var ticks = result.ticks.Select(t => phrase.position - part.position + (int)t).ToArray();
                    if (ticks.Length == 0) {
                        continue;
                    }
                    while (xs.Count > 0 && xs[^1] >= ticks[0]) {
                        xs.RemoveAt(xs.Count - 1);
                        ys.RemoveAt(ys.Count - 1);
                    }
                    xs.Add(ticks[0]);
                    ys.Add(-1);
                    xs.AddRange(ticks);
                    ys.AddRange(result.values.Select(v => (int)(v * 1000.0)));
                }
                finished += 1;
                setProgressCallback(finished, partPhrases.Count);
            }

            Execution.AppSession.Current.Lanes.Ui.TryPost(() => {
                var commands = curveDict
                    .Select(kv => new MergedSetCurveCommand(
                        project, part, kv.Key,
                        kv.Value?.realXs.ToArray() ?? Array.Empty<int>(),
                        kv.Value?.realYs.ToArray() ?? Array.Empty<int>(),
                        newXsDict[kv.Key].ToArray(),
                        newYsDict[kv.Key].ToArray(),
                        true))
                    .ToList();
                docManager.StartUndoGroup("command.batch.note", true);
                commands.ForEach(docManager.ExecuteCmd);
                docManager.EndUndoGroup();
            });
        }
    }
}

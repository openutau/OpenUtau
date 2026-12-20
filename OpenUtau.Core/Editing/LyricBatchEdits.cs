using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using OpenUtau.Api;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using WanaKanaNet;

namespace OpenUtau.Core.Editing {

    public abstract class SingleNoteLyricEdit : BatchEdit {
        public abstract string Name { get; }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var initialPart) || initialPart.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(initialPart, selectedNoteIds);
            if (targetIds.Count == 0) {
                return;
            }
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id)) {
                        string nextLyric = Transform(note.Lyric);
                        if (nextLyric != note.Lyric) {
                            note = note with { Lyric = nextLyric };
                            changed = true;
                        }
                    }
                    builder.Add(note);
                }
                return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
            }), nameKey: "command.batch.lyric", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }

        protected abstract string Transform(string lyric);
    }

    public class RomajiToHiragana : SingleNoteLyricEdit {
        static readonly Dictionary<string, string> mapping = new Dictionary<string, string>() {
            {".", "."}, {",", ","}, {":", ":"}, {"/", "/"}, {"!", "!"}, {"?", "?"},
            {"~", "~"}, {"-", "-"}, {"‘", "‘"}, {"’", "’"}, {"“", "“"}, {"”", "”"},
            {"[", "["}, {"]", "]"}, {"(", "("}, {")", ")"}, {"{", "{"}, {"}", "}"},
        };
        private readonly WanaKanaOptions option = new WanaKanaOptions() { CustomKanaMapping = mapping };
        public override string Name => "pianoroll.menu.lyrics.romajitohiragana";
        protected override string Transform(string lyric) {
            string hiragana = WanaKana.ToHiragana(lyric, option).Replace('ゔ', 'ヴ');
            if (Regex.IsMatch(hiragana, "[ぁ-んァ-ヴ]")) {
                return hiragana;
            } else {
                return lyric;
            }
        }
    }

    public class HiraganaToRomaji : SingleNoteLyricEdit {
        public override string Name => "pianoroll.menu.lyrics.hiraganatoromaji";
        protected override string Transform(string lyric) {
            return WanaKana.ToRomaji(lyric);
        }
    }

    public class JapaneseVCVtoCV : SingleNoteLyricEdit {
        public override string Name => "pianoroll.menu.lyrics.javcvtocv";
        protected override string Transform(string lyric) {
            if (lyric.Length > 2 && lyric[1] == ' ') {
                // When the lyric is like "a あ", "a R" or "- あ", cut off the first two characters.
                return lyric.Substring(2);
            } else {
                // Otherwise cannot recognize VCV, return as is.
                return lyric;
            }
        }
    }

    // Removes suffix like "C4", "C#4" or "Cb4"
    public class RemoveToneSuffix : SingleNoteLyricEdit {
        public override string Name => "pianoroll.menu.lyrics.removetonesuffix";
        protected override string Transform(string lyric) {
            if (Regex.IsMatch(lyric, ".+_?[A-G](#|b)?[1-7]")) {
                return Regex.Replace(lyric, "_?[A-G](#|b)?[1-7]", "");
            }
            return lyric;
        }
    }

    public class RemoveLetterSuffix : SingleNoteLyricEdit {
        public override string Name => "pianoroll.menu.lyrics.removelettersuffix";
        protected override string Transform(string lyric) {
            int pos = lyric.Length - 1;
            while (pos >= 0 && ShouldRemove(lyric[pos])) {
                pos--;
            }
            return lyric.Substring(0, pos + 1);
        }

        private bool ShouldRemove(char c) {
            return (c == '_' || c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z') && c != 'R' && c != 'r';
        }
    }

    public class MoveSuffixToVoiceColor : BatchEdit {
        public virtual string Name => name;
        private readonly string name;

        public MoveSuffixToVoiceColor() {
            name = "pianoroll.menu.lyrics.movesuffixtovoicecolor";
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var track = doc.GetTrackByNo(part.TrackNo);
            if (track == null || track.VoiceColorNames.IsDefaultOrEmpty || string.IsNullOrEmpty(track.SingerId)) {
                return;
            }
            if (!Execution.AppSession.Current.Singers.TryGet(track.SingerId, out var singerSnap)) {
                return;
            }
            var colorOptions = track.VoiceColorNames.ToList();
            var colors = new Dictionary<int, string>(); // index, trigger
            foreach (var subbank in singerSnap.Subbanks) {
                int clrIndex = colorOptions.IndexOf(subbank.Color);
                if (clrIndex < 0) {
                    continue;
                }
                string value = Regex.Replace(subbank.Suffix.Replace("_", ""), "[A-G](#|b)?[1-7]", "");
                if (colors.TryGetValue(clrIndex, out var existing)) {
                    string suffix = "";
                    for (int i = 0; i < existing.Length && i < value.Length; i++) {
                        if (existing[i] == value[i]) {
                            suffix += value[i];
                        } else {
                            break;
                        }
                    }
                    colors[clrIndex] = suffix;
                } else {
                    colors.Add(clrIndex, value);
                }
            }

            // Order by the number of letters in the trigger
            var suffixes = colors.Values.Where(v => !string.IsNullOrEmpty(v)).ToList();
            suffixes.Sort((a, b) => b.Length - a.Length);
            if (suffixes.Count == 0) {
                return;
            }

            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id)) {
                        foreach (var suffix in suffixes) {
                            if (note.Lyric.Contains(suffix)) {
                                string lyric = note.Lyric.Split(suffix)[0];
                                int index = colors.FirstOrDefault(c => c.Value == suffix).Key;
                                var exps = BatchEditHelpers.SetNoteExpressionIndex0(note.PhonemeExpressions, Format.Ustx.CLR, index);
                                note = note with { Lyric = lyric, PhonemeExpressions = exps };
                                changed = true;
                                break;
                            }
                        }
                    }
                    builder.Add(note);
                }
                return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
            }), nameKey: "command.batch.lyric", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class AddPhoneticHints : BatchEdit {
        public virtual string Name => name;
        private readonly string name;
        static readonly Regex phoneticHintPattern = new Regex(@"\[(.*)\]");

        public AddPhoneticHints() {
            name = "pianoroll.menu.lyrics.addphonetichints";
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var track = doc.GetTrackByNo(part.TrackNo);
            if (track == null) {
                return;
            }
            var factory = (!string.IsNullOrEmpty(track.PhonemizerName) ? PhonemizerFactory.Get(track.PhonemizerName) : null)
                ?? PhonemizerFactory.Get(typeof(DefaultPhonemizer));
            IG2pSymbols? g2pSymbols = null;
            if (factory?.type != null && typeof(IG2pSymbols).IsAssignableFrom(factory.type)) {
                var phonemizer = factory.Create();
                if (phonemizer != null) {
                    if (!string.IsNullOrEmpty(track.SingerId) &&
                        SingerManager.Inst.Singers.TryGetValue(track.SingerId, out var singer)) {
                        try {
                            phonemizer.SetSinger(singer);
                        } catch { }
                    }
                    g2pSymbols = phonemizer as IG2pSymbols;
                }
            }

            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var livePhonemes);

            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var result = new List<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int n = 0; n < vp.Notes.Length; n++) {
                    var note = vp.Notes[n];
                    if (!targetIds.Contains(note.Id) || phoneticHintPattern.IsMatch(note.Lyric) || note.Lyric.StartsWith("+")) {
                        result.Add(note);
                        continue;
                    }
                    if (g2pSymbols != null) {
                        var constructNote = new Phonemizer.Note {
                            lyric = note.Lyric,
                            position = note.Position + vp.Position,
                            duration = note.Duration,
                            tone = note.Tone,
                        };
                        var phonemeList = g2pSymbols.GetSymbols(constructNote);
                        string lyric = note.Lyric + " [" + string.Join(" ", phonemeList) + "]";
                        if (lyric == "[]") {
                            lyric = note.Lyric;
                        }
                        if (lyric != note.Lyric) {
                            note = note with { Lyric = lyric };
                            changed = true;
                        }
                        result.Add(note);
                    } else if (livePhonemes != null) {
                        // Fallback when phonemizer is not IG2pSymbols: split the note at each
                        // phoneme boundary and assign the phonemizer's unoverridden alias.
                        var phonemeList = livePhonemes.Phonemes
                            .Where(p => p.NoteId == note.Id && p.Position >= note.Position && p.Position < note.End)
                            .OrderBy(p => p.Position)
                            .ToList();
                        if (phonemeList.Count == 0) {
                            result.Add(note);
                            continue;
                        }
                        string originalLyric = note.Lyric;
                        var currentNote = note;
                        for (int i = 1; i < phonemeList.Count; i++) {
                            int splitPos = phonemeList[i].Position;
                            int origEnd = currentNote.End;
                            var resizedCurrent = currentNote with {
                                Duration = splitPos - currentNote.Position,
                                Lyric = phonemeList[i - 1].RawPhoneme,
                            };
                            result.Add(resizedCurrent);

                            var nextExps = ImmutableArray<NoteExpressionDoc>.Empty;
                            foreach (var exp in currentNote.PhonemeExpressions.OrderBy(e => e.Index)) {
                                nextExps = BatchEditHelpers.SetNoteExpressionIndex0(nextExps, exp.Abbr, exp.Value);
                            }
                            currentNote = NoteDoc.CreateDefault(currentNote.Tone, splitPos, origEnd - splitPos) with {
                                PhonemeExpressions = nextExps,
                            };
                            changed = true;
                        }
                        result.Add(currentNote with {
                            Lyric = originalLyric + " [" + phonemeList[^1].RawPhoneme + ']',
                        });
                        changed = true;
                    } else {
                        result.Add(note);
                    }
                }
                if (!changed) {
                    return vp;
                }
                result.Sort(ProjectDocReducers.CompareNotes);
                return vp with { Notes = result.ToImmutableArray() };
            }), nameKey: "command.batch.lyric", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class RemovePhoneticHint : SingleNoteLyricEdit {
        static readonly Regex phoneticHintPattern = new Regex(@"\[(.*)\]");
        public override string Name => "pianoroll.menu.lyrics.removephonetichint";
        protected override string Transform(string lyric) {
            var lrc = phoneticHintPattern.Replace(lyric, match => "");
            return string.IsNullOrEmpty(lrc) ? lyric : lrc;
        }
    }

    public class DashToPlus : SingleNoteLyricEdit {
        public override string Name => "pianoroll.menu.lyrics.dashtoplus";
        protected override string Transform(string lyric) {
            return lyric == "-" ? lyric.Replace("-", "+") : lyric;
        }
    }

    public class DashToPlusTilda : SingleNoteLyricEdit {
        public override string Name => "pianoroll.menu.lyrics.dashtoplustilda";
        protected override string Transform(string lyric) {
            return lyric == "-" ? lyric.Replace("-", "+~") : lyric;
        }
    }

    public class InsertSlur : BatchEdit {
        public virtual string Name => name;
        private readonly string name;

        public InsertSlur() {
            name = "pianoroll.menu.lyrics.insertslur";
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (selectedNoteIds == null || selectedNoteIds.Count == 0) {
                return;
            }
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part)) {
                return;
            }
            var selectedSet = new HashSet<Guid>(selectedNoteIds);
            int? startPos = null;
            for (int i = 0; i < part.Notes.Length; i++) {
                if (selectedSet.Contains(part.Notes[i].Id)) {
                    startPos = part.Notes[i].Position;
                    break;
                }
            }
            if (!startPos.HasValue) {
                return;
            }
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var lyricsQueue = new Queue<string>();
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (note.Position >= startPos.Value) {
                        lyricsQueue.Enqueue(note.Lyric);
                        string nextLyric = selectedSet.Contains(note.Id) ? "+~" : lyricsQueue.Dequeue();
                        if (nextLyric != note.Lyric) {
                            note = note with { Lyric = nextLyric };
                            changed = true;
                        }
                    }
                    builder.Add(note);
                }
                return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
            }), nameKey: "command.batch.lyric", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }
}

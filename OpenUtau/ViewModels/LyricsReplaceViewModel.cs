using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DynamicData.Binding;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    partial class LyricsReplaceViewModel : ViewModelBase {
        [Reactive] public partial string OldValue { get; set; } = "";
        [Reactive] public partial string NewValue { get; set; } = "";
        [Reactive] public partial string Preview { get; set; } = "";
        public List<ReplacePreset> PresetList { get; } = new List<ReplacePreset>() { //Increase!
            new ReplacePreset("-", "", ""),
            new ReplacePreset(ThemeManager.GetString("lyricsreplace.preset.rmvalphabet"), @"[a-zA-Z]", ""),
            new ReplacePreset(ThemeManager.GetString("lyricsreplace.preset.rmvnonhiragana"), @"[^\p{IsHiragana}ヴ]+", ""),
            new ReplacePreset(ThemeManager.GetString("lyricsreplace.preset.rmvphonetichint"), @"\[.*\]", ""),
            new ReplacePreset(ThemeManager.GetString("lyricsreplace.preset.rmvtone"), @"_?[A-G](#|b)?[1-7]", ""),
            new ReplacePreset(ThemeManager.GetString("lyricsreplace.preset.rmvspace"), ".* ", "")
        };
        [Reactive] public partial ReplacePreset SelectedPreset { get; set; } = new ReplacePreset();
        public string[] Lyrics { get; private set; }

        private readonly Guid partId;
        private readonly NoteDoc[] notes;
        private readonly string[] startLyrics;

        public LyricsReplaceViewModel(Guid partId, NoteDoc[] notes) {
            this.partId = partId;
            this.notes = notes;
            startLyrics = notes.Select(n => n.Lyric).ToArray();
            Preview = string.Join(", ", startLyrics);
            Lyrics = (string[])startLyrics.Clone();

            this.WhenAnyValue(x => x.OldValue, x => x.NewValue)
                .Subscribe(t => {
                    try {
                        Preview = Replace();
                    } catch {
                        Preview = ThemeManager.GetString("errors.lyrics.regexpreview");
                    }
                });
            this.WhenAnyValue(x => x.SelectedPreset)
                .Subscribe(p => {
                    if (p != null) {
                        OldValue = p.OldValue;
                        NewValue = p.NewValue;
                    }
                });
        }

        public string Replace() {

            for (int i = 0; i < startLyrics.Length; i++) {
                Lyrics[i] = Regex.Replace(startLyrics[i], OldValue, NewValue);
            }
            return string.Join(", ", Lyrics);
        }

        public bool Finish() {
            try {
                Replace();
            } catch (Exception ex) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(new MessageCustomizableException("Character not allowed in regular expression.", "<translate:errors.lyrics.regex>", ex)));
                return false;
            }

            var changedIds = new List<Guid>();
            var changedLyrics = new List<string>();
            for (int i = 0; i < Lyrics.Length && i < notes.Length; ++i) {
                if (notes[i].Lyric != Lyrics[i]) {
                    changedIds.Add(notes[i].Id);
                    changedLyrics.Add(Lyrics[i]);
                }
            }
            if (changedIds.Count > 0) {
                DocManager.Inst.StartUndoGroup("command.batch.lyric");
                DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(partId, changedIds.ToArray(), changedLyrics.ToArray()));
                DocManager.Inst.EndUndoGroup();
            }
            return true;
        }
    }

    public class ReplacePreset {
        public string Name { get; private set; } = "";
        public string OldValue { get; private set; } = "";
        public string NewValue { get; private set; } = "";

        public ReplacePreset() {

        }

        public ReplacePreset(string name, string oldValue, string newValue) {
            Name = name;
            OldValue = oldValue;
            NewValue = newValue;
        }

        public override string ToString() {
            return Name;
        }
    }
}

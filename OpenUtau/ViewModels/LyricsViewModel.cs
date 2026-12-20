using System;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
   public partial class LyricsViewModel : ViewModelBase {
        [Reactive] public partial string? Text { get; set; } = string.Empty;
        [Reactive] public partial int CurrentCount { get; set; }
        [Reactive] public partial int TotalCount { get; set; }
        [Reactive] public partial bool LivePreview { get; set; } = Preferences.Default.LyricLivePreview;
        [Reactive] public partial bool ApplySelection { get; set; } = Preferences.Default.LyricApplySelectionOnly;

        private Guid? partId;
        private NoteDoc[]? notes;
        private NoteDoc[]? selection;
        private string[]? startLyrics;

        public LyricsViewModel() {
            this.WhenAnyValue(x => x.LivePreview,
                x => x.Text)
                .Subscribe(t => {
                    Preview(t.Item1);
                });
            this.WhenAnyValue(x => x.ApplySelection)
                .Subscribe(a => {
                    UpdateTotalCount();
                    Preview(LivePreview);
                });
        }

        public void Start(Guid partId, NoteDoc[] notes, NoteDoc[] selection) {
            this.partId = partId;
            this.notes = notes;
            this.selection = selection;
            if (selection.Length < 1) {
                ApplySelection = false;
            }

            UpdateTotalCount();
            CurrentCount = TotalCount;
            Text = SplitLyrics.Join(startLyrics!);
            DocManager.Inst.StartUndoGroup("command.note.lyric");
        }

        private void Preview(bool update) {
            var notes = ApplySelection ? selection : this.notes;
            if (startLyrics == null || notes == null || partId is not Guid id) {
                return;
            }
            DocManager.Inst.RollBackUndoGroup();
            var lyrics = SplitLyrics.Split(Text);
            CurrentCount = lyrics.Count;
            if (update) {
                var changedIds = new System.Collections.Generic.List<Guid>();
                var changedLyrics = new System.Collections.Generic.List<string>();
                for (int i = 0; i < lyrics.Count && i < notes.Length; ++i) {
                    if (notes[i].Lyric != lyrics[i]) {
                        changedIds.Add(notes[i].Id);
                        changedLyrics.Add(lyrics[i]);
                    }
                }
                if (changedIds.Count > 0) {
                    DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(id, changedIds.ToArray(), changedLyrics.ToArray()));
                }
            }
        }

        private void UpdateTotalCount() {
            if (ApplySelection) {
                TotalCount = selection?.Length ?? 0;
                startLyrics = selection?.Select(n => n.Lyric).ToArray();
            } else {
                TotalCount = notes?.Length ?? 0;
                startLyrics = notes?.Select(n => n.Lyric).ToArray();
            }
        }

        public void Reset() {
            if (startLyrics == null) {
                return;
            }
            DocManager.Inst.RollBackUndoGroup();
            Text = SplitLyrics.Join(startLyrics);
        }

        public void Cancel() {
            DocManager.Inst.RollBackUndoGroup();
            DocManager.Inst.EndUndoGroup();
            Preferences.Default.LyricLivePreview = LivePreview;
            Preferences.Default.LyricApplySelectionOnly = ApplySelection;
            Preferences.Save();
        }

        public void Finish() {
            Preview(true);
            DocManager.Inst.EndUndoGroup();
            Preferences.Default.LyricLivePreview = LivePreview;
            Preferences.Default.LyricApplySelectionOnly = ApplySelection;
            Preferences.Save();
        }
    }
}

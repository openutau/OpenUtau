using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Execution;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    partial class SearchNoteViewModel : ViewModelBase, ICmdSubscriber {
        [Reactive] public partial bool NoteMode { get; set; }
        [Reactive] public partial string SearchWord { get; set; } = "";
        public string Watermark { get => ThemeManager.GetString(NoteMode ? "pianoroll.menu.searchnote" : "pianoroll.menu.searchnote.searchalias"); }
        [Reactive] public partial int Count { get; private set; }
        public ReactiveCommand<string, RxVoid> SelectCommand { get; }

        NotesViewModel notesViewModel { get; }
        List<Guid> noteIds = new List<Guid>();
        int selection = -1;
        [Reactive] public partial string ResultCount { get; private set; } = "";
        bool CaseSensitive{ get; set; } = true;
        bool WholeWord{ get; set; } = false;

        public SearchNoteViewModel(NotesViewModel notesViewModel) {
            this.notesViewModel = notesViewModel;

            this.WhenAnyValue(x => x.SearchWord)
                .Subscribe(s => {
                    Search();
                });
            this.WhenAnyValue(x => x.NoteMode)
                .Subscribe(s => {
                    this.RaisePropertyChanged(nameof(Watermark));
                    Search();
                });

            SelectCommand = ReactiveCommand.Create<string>(select => {
                switch (select) {
                    case "prev":
                        Prev();
                        break;
                    case "next":
                        Next();
                        break;
                    case "all":
                        SelectAll();
                        break;
                }
            });
            DocManager.Inst.AddSubscriber(this);
        }

        bool IsMatch(string lyric) {
            string noteStr = CaseSensitive ? lyric : lyric.ToLower();
            string matchStr = CaseSensitive ? SearchWord : SearchWord.ToLower();
            if (WholeWord) {
                return noteStr == matchStr;
            } else {
                return noteStr.Contains(matchStr);
            }
        }

        void Search() {
            noteIds.Clear();
            if (!string.IsNullOrEmpty(SearchWord) &&
                notesViewModel.PartId is Guid partId &&
                DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                if (NoteMode) {
                    foreach (var n in partDoc.Notes) {
                        if (IsMatch(n.Lyric)) {
                            noteIds.Add(n.Id);
                        }
                    }
                } else if (AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var live) && live != null) {
                    var seen = new HashSet<Guid>();
                    foreach (var p in live.Phonemes) {
                        if (IsMatch(p.Phoneme) && seen.Add(p.NoteId)) {
                            noteIds.Add(p.NoteId);
                        }
                    }
                }
            }
            Count = noteIds.Count;
            selection = -1;
            UpdateResult();
        }

        public void Prev() {
            if (noteIds.Count == 0) {
                selection = -1;
            } else if (noteIds.Count == 1) {
                selection = 0;
            } else if (selection <= 0 || selection > noteIds.Count) {
                selection = noteIds.Count - 1;
            } else {
                selection--;
            }
            if (selection >= 0) {
                var noteId = noteIds[selection];
                notesViewModel.SelectNote(noteId);
                if (notesViewModel.PartId is Guid partId) {
                    DocManager.Inst.ExecuteCmd(new FocusNoteNotification(partId, noteId));
                }
            }
            UpdateResult();
        }

        public void Next() {
            if (noteIds.Count == 0) {
                selection = -1;
            } else if (noteIds.Count == 1) {
                selection = 0;
            } else if (selection + 1 >= noteIds.Count) {
                selection = 0;
            } else {
                selection++;
            }
            if (selection >= 0) {
                var noteId = noteIds[selection];
                notesViewModel.SelectNote(noteId);
                if (notesViewModel.PartId is Guid partId) {
                    DocManager.Inst.ExecuteCmd(new FocusNoteNotification(partId, noteId));
                }
            }
            UpdateResult();
        }

        public void SelectAll() {
            notesViewModel.Selection.SelectNone();
            notesViewModel.Selection.AddIds(noteIds);
            MessageBus.Current.SendMessage(new NotesSelectionEvent(notesViewModel.Selection));
        }

        public void UpdateResult(){
            if (selection >= 0) {
                ResultCount = $"{selection + 1}/{Count}";
            }else{
                ResultCount = $"{Count}";
            }
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is UNotification notif) {
                if (cmd is LoadPartNotification) {
                    Search();
                    Next();
                }
            }
        }
    }
}

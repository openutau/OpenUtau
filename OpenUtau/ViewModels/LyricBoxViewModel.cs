using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DynamicData.Binding;
using OpenUtau.Core;
using OpenUtau.Core.Execution;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    partial class LyricBoxViewModel : ViewModelBase {
        public class SuggestionItem {
            public string Alias { get; set; } = string.Empty;
            public string Source { get; set; } = string.Empty;
        }

        [Reactive] public partial Guid? PartId { get; set; }
        [Reactive] public partial LyricBoxNoteOrPhoneme? NoteOrPhoneme { get; set; }
        [Reactive] public partial bool IsVisible { get; set; }
        [Reactive] public partial string? Text { get; set; }
        [Reactive] public partial SuggestionItem? SelectedSuggestion { get; set; }
        [Reactive] public partial ObservableCollectionExtended<SuggestionItem> Suggestions { get; set; }

        public bool IsAliasBox => isAliasBox.Value;
        private readonly ObservableAsPropertyHelper<bool> isAliasBox;

        public LyricBoxViewModel() {
            Text = string.Empty;
            Suggestions = new ObservableCollectionExtended<SuggestionItem>();

            this.WhenAnyValue(x => x.Text, x => x.IsVisible)
                .Subscribe(_ => UpdateSuggestion());
            this.WhenAnyValue(x => x.SelectedSuggestion)
                .OfType<SuggestionItem>()
                .Subscribe(ss => Serilog.Log.Information(ss.Alias));

            isAliasBox = this.WhenAnyValue(x => x.NoteOrPhoneme)
                .Select(v => v is LyricBoxPhoneme)
                .ToProperty(this, x => x.IsAliasBox);
        }

        private void UpdateSuggestion() {
            if (PartId is not Guid partId || NoteOrPhoneme == null ||
                !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                Suggestions.Clear();
                return;
            }
            var trackDoc = DocManager.Inst.ProjectDoc.GetTrackByNo(partDoc.TrackNo);
            var singer = trackDoc != null && !string.IsNullOrEmpty(trackDoc.SingerId)
                ? SingerManager.Inst.GetSinger(trackDoc.SingerId)
                : null;
            if (singer == null || !singer.Found || !singer.Loaded) {
                Suggestions.Clear();
                Suggestions.Add(new SuggestionItem() {
                    Alias = "No Singer",
                });
                return;
            }
            var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
            Task.Run(() => singer.GetSuggestions(Text ?? "", IsAliasBox).Select(oto => new SuggestionItem() {
                Alias = oto.Key,
                Source = string.IsNullOrEmpty(oto.Value.Set)
                    ? singer.Id
                    : oto.Key == oto.Value.Alias
                        ? $"{oto.Value.Set}"
                        : ThemeManager.GetString("oto.phonetic"),
            }).Take(32).ToList()).ContinueWith(task => {
                Suggestions.Clear();
                if (!string.IsNullOrEmpty(Text) && Core.Util.ActiveLyricsHelper.Inst.Current != null) {
                    string text = Core.Util.ActiveLyricsHelper.Inst.Current.Convert(Text);
                    Suggestions.Add(new SuggestionItem() {
                        Alias = text,
                        Source = Core.Util.ActiveLyricsHelper.Inst.Current.Source,
                    });
                    if (Core.Util.Preferences.Default.LyricsHelperBrackets) {
                        text = $"[{text}]";
                        Suggestions.Add(new SuggestionItem() {
                            Alias = text,
                            Source = Core.Util.ActiveLyricsHelper.Inst.Current.Source,
                        });
                    }
                }
                if (!task.IsFaulted) {
                    var seenAliases = Suggestions
                        .Select(s => s.Alias)
                        .ToHashSet();
                    var uniqueResults = ((Task<List<SuggestionItem>>)task).Result
                        .Where(s => !string.IsNullOrEmpty(s.Alias) && seenAliases.Add(s.Alias));
                    Suggestions.AddRange(uniqueResults);
                }
            }, scheduler);
        }

        public void Commit() {
            if (PartId is not Guid partId || NoteOrPhoneme == null || Text == null) {
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetVoicePart(partId, out var partDoc)) {
                return;
            }
            if (NoteOrPhoneme is LyricBoxNote noteBox) {
                string? currentLyric = null;
                for (int i = 0; i < partDoc.Notes.Length; i++) {
                    if (partDoc.Notes[i].Id == noteBox.NoteId) {
                        currentLyric = partDoc.Notes[i].Lyric;
                        break;
                    }
                }
                if (currentLyric == null || Text == currentLyric) {
                    return;
                }
                DocManager.Inst.StartUndoGroup("command.note.lyric");
                DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(partId, noteBox.NoteId, Text));
                DocManager.Inst.EndUndoGroup();
            } else if (NoteOrPhoneme is LyricBoxPhoneme phonemeBox) {
                string? currentPhoneme = null;
                if (AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var live) && live != null) {
                    for (int i = 0; i < live.Phonemes.Length; i++) {
                        var p = live.Phonemes[i];
                        if (p.NoteId == phonemeBox.NoteId && p.PhonemeIndex == phonemeBox.PhonemeIndex) {
                            currentPhoneme = p.Phoneme;
                            break;
                        }
                    }
                }
                if (currentPhoneme != null && Text == currentPhoneme) {
                    return;
                }
                Guid targetNoteId = phonemeBox.NoteId;
                var layout = AppSession.Current.WorkGraph.GetOrBuildNoteLayout(doc, partId);
                if (layout != null && layout.TryGetEntry(phonemeBox.NoteId, out var entry) &&
                    entry.ExtendsIndex >= 0 && entry.ExtendsIndex < partDoc.Notes.Length) {
                    targetNoteId = partDoc.Notes[entry.ExtendsIndex].Id;
                }
                DocManager.Inst.StartUndoGroup("command.phoneme.edit");
                DocManager.Inst.ExecuteCmd(new ChangePhonemeAliasCommand(partId, targetNoteId, phonemeBox.PhonemeIndex, Text));
                DocManager.Inst.EndUndoGroup();
            }
        }
    }

    public abstract class LyricBoxNoteOrPhoneme { }
    public class LyricBoxNote : LyricBoxNoteOrPhoneme {
        public Guid NoteId { get; }
        public LyricBoxNote(Guid noteId) { NoteId = noteId; }
    }
    public class LyricBoxPhoneme : LyricBoxNoteOrPhoneme {
        public Guid NoteId { get; }
        public int PhonemeIndex { get; }
        public LyricBoxPhoneme(Guid noteId, int phonemeIndex) {
            NoteId = noteId;
            PhonemeIndex = phonemeIndex;
        }
    }
}

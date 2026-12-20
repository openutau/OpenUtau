using System;
using System.Collections.ObjectModel;
using System.Linq;
using OpenUtau.Core;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class TrackColorViewModel : ViewModelBase {
        public ObservableCollection<TrackColor> TrackColors { get; } = new ObservableCollection<TrackColor>(ThemeManager.TrackColors);
        [Reactive] public partial TrackColor SelectedColor { get; set; }
        private readonly Guid trackId;

        public TrackColorViewModel(Guid trackId) {
            this.trackId = trackId;
            string? colorName = DocManager.Inst.ProjectDoc.TryGetTrack(trackId, out var td) ? td.TrackColor : null;
            SelectedColor = TrackColors.FirstOrDefault(c => c.Name == colorName) ?? TrackColors.First(c => c.Name == "Blue");
        }

        public void Finish() {
            if (DocManager.Inst.ProjectDoc.TryGetTrack(trackId, out var td) && SelectedColor.Name != td.TrackColor) {
                DocManager.Inst.StartUndoGroup("command.track.setting");
                DocManager.Inst.ExecuteCmd(new ChangeTrackColorCommand(trackId, SelectedColor.Name));
                DocManager.Inst.EndUndoGroup();
            }
        }
    }
}

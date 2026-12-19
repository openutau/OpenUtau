using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using Avalonia.Media;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class ExpSelectorViewModel : ViewModelBase, ICmdSubscriber {
        [Reactive] public partial int Index { get; set; }
        [Reactive] public partial int SelectedIndex { get; set; }
        [Reactive] public partial ExpDisMode DisplayMode { get; set; }
        [Reactive] public partial ExpressionDescriptorDoc? Descriptor { get; set; }
        public string Abbr => Descriptor?.Abbr ?? "";
        public ObservableCollection<ExpressionDescriptorDoc> Descriptors => descriptors;
        public string Header => header.Value;
        [Reactive] public partial IBrush TagBrush { get; set; }
        [Reactive] public partial IBrush Background { get; set; }

        ObservableCollection<ExpressionDescriptorDoc> descriptors = new ObservableCollection<ExpressionDescriptorDoc>();
        ObservableAsPropertyHelper<string> header;

        public ExpSelectorViewModel() {
            DocManager.Inst.AddSubscriber(this);
            this.WhenAnyValue(x => x.DisplayMode)
                .Subscribe(_ => RefreshBrushes());
            this.WhenAnyValue(x => x.Descriptor)
                .Select(descriptor => descriptor == null ? string.Empty : descriptor.Abbr.ToUpperInvariant())
                .ToProperty(this, x => x.Header, out header);
            this.WhenAnyValue(x => x.Descriptor)
                .OfType<ExpressionDescriptorDoc>()
                .Subscribe(SelectionChanged);
            this.WhenAnyValue(x => x.Index, x => x.Descriptors)
                .Subscribe(tuple => {
                    var selectors = DocManager.Inst.ProjectDoc.ExpSelectors;
                    if (tuple.Item1 >= 0 && tuple.Item1 < selectors.Length) {
                        SetExp(selectors[tuple.Item1]);
                    }
                });
            MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => RefreshBrushes());
            TagBrush = ThemeManager.ExpNameBrush;
            Background = ThemeManager.ExpBrush;
            OnListChange();
        }

        public bool SetExp(string abbr) {
            var match = Descriptors.FirstOrDefault(d => d.Abbr == abbr);
            if (match != null) {
                Descriptor = match;
                return true;
            }
            if (Descriptors != null && Descriptors.Count > Index) {
                Descriptor = Descriptors[Index];
            }
            return false;
        }

        public void OnSelected(bool store) {
            if (DisplayMode != ExpDisMode.Visible && Descriptor != null) {
                DocManager.Inst.ExecuteCmd(new SelectExpressionNotification(Descriptor.Abbr, Index, true));
            }
            if (store) {
                DocManager.Inst.ApplyTransientDocEdit(
                    doc => doc.ExpSecondary == doc.ExpPrimary && doc.ExpPrimary == Index
                        ? doc
                        : doc with { ExpSecondary = doc.ExpPrimary, ExpPrimary = Index },
                    notify: false);
            }
        }

        void SelectionChanged(ExpressionDescriptorDoc? descriptor) {
            if (descriptor != null) {
                DocManager.Inst.ExecuteCmd(new SelectExpressionNotification(descriptor.Abbr, Index, DisplayMode != ExpDisMode.Visible));
            }
            if (!string.IsNullOrEmpty(Abbr)) {
                DocManager.Inst.ApplyTransientDocEdit(
                    doc => Index >= 0 && Index < doc.ExpSelectors.Length && doc.ExpSelectors[Index] != Abbr
                        ? doc with { ExpSelectors = doc.ExpSelectors.SetItem(Index, Abbr) }
                        : doc,
                    notify: false);
            }
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is LoadProjectNotification ||
                cmd is LoadPartNotification ||
                cmd is ConfigureExpressionsCommand ||
                cmd is TrackChangeRenderSettingCommand) {
                OnListChange();
            } else if (cmd is SelectExpressionNotification) {
                OnSelectExp((SelectExpressionNotification)cmd);
            }
        }

        private void OnListChange() {
            var selectedIndex = SelectedIndex;
            Descriptors.Clear();
            foreach (var kv in DocManager.Inst.ProjectDoc.Expressions) {
                Descriptors.Add(kv.Value);
            }
            if (selectedIndex >= descriptors.Count) {
                selectedIndex = Index;
            }
            SelectedIndex = selectedIndex;
        }

        private void OnSelectExp(SelectExpressionNotification cmd) {
            if (Descriptors.Count == 0) {
                return;
            }
            if (cmd.SelectorIndex == Index) {
                if (Descriptors[SelectedIndex].Abbr != cmd.ExpKey) {
                    var target = Descriptors.FirstOrDefault(d => d.Abbr == cmd.ExpKey);
                    if (target != null) {
                        SelectedIndex = Descriptors.IndexOf(target);
                    }
                }
                DisplayMode = ExpDisMode.Visible;
            } else if (cmd.UpdateShadow) {
                DisplayMode = DisplayMode == ExpDisMode.Visible ? ExpDisMode.Shadow : ExpDisMode.Hidden;
            }
        }

        private void RefreshBrushes() {
            TagBrush = DisplayMode == ExpDisMode.Visible
                    ? ThemeManager.ExpActiveNameBrush
                    : DisplayMode == ExpDisMode.Shadow
                    ? ThemeManager.ExpShadowNameBrush
                    : ThemeManager.ExpNameBrush;
            Background = DisplayMode == ExpDisMode.Visible
                    ? ThemeManager.ExpActiveBrush
                    : DisplayMode == ExpDisMode.Shadow
                    ? ThemeManager.ExpShadowBrush
                    : ThemeManager.ExpBrush;
        }
    }
}

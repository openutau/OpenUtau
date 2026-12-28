using System;
using System.Collections.ObjectModel;
using System.Reactive.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class NoteDefaultsViewModel : ViewModelBase {

        [Reactive] public partial string? DefaultLyric { get; set; }
        [Reactive] public partial string? SplittedLyric { get; set; }
        [Reactive] public partial int CurrentPortamentoLength { get; set; }
        [Reactive] public partial int CurrentPortamentoStart { get; set; }
        [Reactive] public partial int CurrentPitchShape { get; set; }
        [Reactive] public partial float CurrentVibratoLength { get; set; }
        [Reactive] public partial float CurrentVibratoPeriod { get; set; }
        [Reactive] public partial float CurrentVibratoDepth { get; set; }
        [Reactive] public partial float CurrentVibratoIn { get; set; }
        [Reactive] public partial float CurrentVibratoOut { get; set; }
        [Reactive] public partial float CurrentVibratoShift { get; set; }
        [Reactive] public partial float CurrentVibratoDrift { get; set; }
        [Reactive] public partial float CurrentVibratoVolLink { get; set; }
        [Reactive] public partial float AutoVibratoNoteLength { get; set; }
        [Reactive] public partial bool AutoVibratoToggle { get; set; }
        public ObservableCollection<NotePresets.PortamentoPreset> PortamentoPresets { get; }
        public NotePresets.PortamentoPreset? ApplyPortamentoPreset {
            get => appliedPortamentoPreset;
            set => this.RaiseAndSetIfChanged(ref appliedPortamentoPreset, value);
        }
        public ObservableCollection<NotePresets.VibratoPreset> VibratoPresets { get; }
        public NotePresets.VibratoPreset? ApplyVibratoPreset {
            get => appliedVibratoPreset;
            set => this.RaiseAndSetIfChanged(ref appliedVibratoPreset, value);
        }

        private NotePresets.PortamentoPreset? appliedPortamentoPreset = NotePresets.Default.DefaultPortamento;
        private NotePresets.VibratoPreset? appliedVibratoPreset = NotePresets.Default.DefaultVibrato;

        public bool IsPortamentoApplied => appliedPortamentoPreset != null;
        public bool IsVibratoApplied => appliedVibratoPreset != null;
        public NoteDefaultsViewModel() {
            DefaultLyric = NotePresets.Default.DefaultLyric;
            SplittedLyric = NotePresets.Default.SplittedLyric;
            CurrentPortamentoLength = NotePresets.Default.DefaultPortamento.PortamentoLength;
            CurrentPortamentoStart = NotePresets.Default.DefaultPortamento.PortamentoStart;
            CurrentPitchShape = (int)NotePresets.Default.DefaultPitchShape;
            CurrentVibratoLength = NotePresets.Default.DefaultVibrato.VibratoLength;
            CurrentVibratoPeriod = NotePresets.Default.DefaultVibrato.VibratoPeriod;
            CurrentVibratoDepth = NotePresets.Default.DefaultVibrato.VibratoDepth;
            CurrentVibratoIn = NotePresets.Default.DefaultVibrato.VibratoIn;
            CurrentVibratoOut = NotePresets.Default.DefaultVibrato.VibratoOut;
            CurrentVibratoShift = NotePresets.Default.DefaultVibrato.VibratoShift;
            CurrentVibratoDrift = NotePresets.Default.DefaultVibrato.VibratoDrift;
            CurrentVibratoVolLink = NotePresets.Default.DefaultVibrato.VibratoVolLink;
            AutoVibratoNoteLength = NotePresets.Default.AutoVibratoNoteDuration;
            AutoVibratoToggle = NotePresets.Default.AutoVibratoToggle;
            PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
            VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);

            this.WhenAnyValue(vm => vm.DefaultLyric)
                .OfType<String>()
                    .Subscribe(defaultLyric => {
                        if(defaultLyric == null){
                            return;
                        }
                        NotePresets.Default.DefaultLyric = defaultLyric;
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.SplittedLyric)
                .OfType<String>()
                    .Subscribe(splittedLyric => {
                        if(splittedLyric == null){
                            return;
                        }
                        NotePresets.Default.SplittedLyric = splittedLyric;
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentPortamentoLength)
                    .Subscribe(portamentoLength => {
                        NotePresets.Default.DefaultPortamento.PortamentoLength = portamentoLength;
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentPortamentoStart)
                    .Subscribe(portamentoStart => {
                        NotePresets.Default.DefaultPortamento.PortamentoStart = portamentoStart;
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentPitchShape)
                    .Subscribe(pitchShape => {
                        NotePresets.Default.DefaultPitchShape = (PitchPointShape)pitchShape;
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentVibratoLength)
                    .Subscribe(vibratoLength => {
                        NotePresets.Default.DefaultVibrato.VibratoLength = Math.Max(0, Math.Min(100, vibratoLength));
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentVibratoPeriod)
                    .Subscribe(vibratoPeriod => {
                        NotePresets.Default.DefaultVibrato.VibratoPeriod = Math.Max(5, Math.Min(500, vibratoPeriod));
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentVibratoDepth)
                    .Subscribe(vibratoDepth => {
                        NotePresets.Default.DefaultVibrato.VibratoDepth = Math.Max(5, Math.Min(200, vibratoDepth));
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentVibratoIn)
                    .Subscribe(vibratoIn => {
                        NotePresets.Default.DefaultVibrato.VibratoIn = Math.Max(0, Math.Min(100, vibratoIn));
                        CurrentVibratoOut = (float)Math.Round(Math.Min(NotePresets.Default.DefaultVibrato.VibratoOut, 100 - NotePresets.Default.DefaultVibrato.VibratoIn), 1);
                        NotePresets.Default.DefaultVibrato.VibratoOut = CurrentVibratoOut;
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentVibratoOut)
                    .Subscribe(vibratoOut => {
                        NotePresets.Default.DefaultVibrato.VibratoOut = Math.Max(0, Math.Min(100, vibratoOut));
                        CurrentVibratoIn = (float)Math.Round(Math.Min(NotePresets.Default.DefaultVibrato.VibratoIn, 100 - NotePresets.Default.DefaultVibrato.VibratoOut), 1);
                        NotePresets.Default.DefaultVibrato.VibratoIn = CurrentVibratoIn;
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentVibratoShift)
                    .Subscribe(vibratoShift => {
                        NotePresets.Default.DefaultVibrato.VibratoShift = Math.Max(0, Math.Min(100, vibratoShift));
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentVibratoDrift)
                    .Subscribe(vibratoDrift => {
                        NotePresets.Default.DefaultVibrato.VibratoDrift = Math.Max(-100, Math.Min(100, vibratoDrift));
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.CurrentVibratoVolLink)
                    .Subscribe(vibratoVolLink => {
                        NotePresets.Default.DefaultVibrato.VibratoVolLink = Math.Max(-100, Math.Min(100, vibratoVolLink));
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.AutoVibratoToggle)
                    .Subscribe(autoVibratoToggle => {
                        NotePresets.Default.AutoVibratoToggle = autoVibratoToggle;
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.AutoVibratoNoteLength)
                    .Subscribe(autoVibratoNoteLength => {
                        NotePresets.Default.AutoVibratoNoteDuration = (int)Math.Max(10, autoVibratoNoteLength);
                        NotePresets.Save();
                    });
            this.WhenAnyValue(vm => vm.ApplyPortamentoPreset)
                .OfType<NotePresets.PortamentoPreset>()
                .Subscribe(portamentoPreset => {
                    if (portamentoPreset != null) {
                        CurrentPortamentoLength = portamentoPreset.PortamentoLength;
                        CurrentPortamentoStart = portamentoPreset.PortamentoStart;
                        NotePresets.Default.DefaultPortamento.PortamentoLength = CurrentPortamentoLength;
                        NotePresets.Default.DefaultPortamento.PortamentoStart = CurrentPortamentoStart;
                        NotePresets.Save();
                    }
                });
            this.WhenAnyValue(vm => vm.ApplyVibratoPreset)
                .OfType<NotePresets.VibratoPreset>()
                .Subscribe(vibratoPreset => {
                    if (vibratoPreset != null) {
                        CurrentVibratoLength = Math.Max(0, Math.Min(100, vibratoPreset.VibratoLength));
                        CurrentVibratoPeriod = Math.Max(5, Math.Min(500, vibratoPreset.VibratoPeriod));
                        CurrentVibratoDepth = Math.Max(5, Math.Min(200, vibratoPreset.VibratoDepth));
                        CurrentVibratoIn = Math.Max(0, Math.Min(100, vibratoPreset.VibratoIn));
                        CurrentVibratoOut = Math.Max(0, Math.Min(100, vibratoPreset.VibratoOut));
                        CurrentVibratoShift = Math.Max(0, Math.Min(100, vibratoPreset.VibratoShift));
                        CurrentVibratoDrift = Math.Max(-100, Math.Min(100, vibratoPreset.VibratoDrift));
                        CurrentVibratoVolLink = Math.Max(-100, Math.Min(100, vibratoPreset.VibratoVolLink));
                        NotePresets.Default.DefaultVibrato.VibratoLength = CurrentVibratoLength;
                        NotePresets.Default.DefaultVibrato.VibratoPeriod = CurrentVibratoPeriod;
                        NotePresets.Default.DefaultVibrato.VibratoDepth = CurrentVibratoDepth;
                        NotePresets.Default.DefaultVibrato.VibratoIn = CurrentVibratoIn;
                        NotePresets.Default.DefaultVibrato.VibratoOut = CurrentVibratoOut;
                        NotePresets.Default.DefaultVibrato.VibratoShift = CurrentVibratoShift;
                        NotePresets.Default.DefaultVibrato.VibratoDrift = CurrentVibratoDrift;
                        NotePresets.Default.DefaultVibrato.VibratoVolLink = CurrentVibratoVolLink;
                        NotePresets.Save();
                    }
                });
        }

        public void SavePortamentoPreset(string name) {
            if (string.IsNullOrEmpty(name)) {
                return;
            }
            var preset = new NotePresets.PortamentoPreset(name, CurrentPortamentoLength, CurrentPortamentoStart);
            NotePresets.Default.PortamentoPresets.Add(preset);
            PortamentoPresets.Add(preset);
            NotePresets.Save();
            DocManager.Inst.ExecuteCmd(new NotePresetChangedNotification());
        }

        public void RemoveAppliedPortamentoPreset() {
            if (appliedPortamentoPreset is not { } preset) {
                return;
            }
            NotePresets.Default.PortamentoPresets.Remove(preset);
            NotePresets.Save();
            ApplyPortamentoPreset = null;
            PortamentoPresets.Remove(preset);
            DocManager.Inst.ExecuteCmd(new NotePresetChangedNotification());
        }

        public void SaveVibratoPreset(string name) {
            if (string.IsNullOrEmpty(name)) {
                return;
            }
            var preset = new NotePresets.VibratoPreset(name, CurrentVibratoLength, CurrentVibratoPeriod, CurrentVibratoDepth, CurrentVibratoIn, CurrentVibratoOut, CurrentVibratoShift, CurrentVibratoDrift, CurrentVibratoVolLink);
            NotePresets.Default.VibratoPresets.Add(preset);
            VibratoPresets.Add(preset);
            NotePresets.Save();
            DocManager.Inst.ExecuteCmd(new NotePresetChangedNotification());
        }

        public void RemoveAppliedVibratoPreset() {
            if (appliedVibratoPreset is not { } preset) {
                return;
            }
            NotePresets.Default.VibratoPresets.Remove(preset);
            NotePresets.Save();
            ApplyVibratoPreset = null;
            VibratoPresets.Remove(preset);
            DocManager.Inst.ExecuteCmd(new NotePresetChangedNotification());
        }

        public void ResetSettings() {
            DefaultLyric = NotePresets.Default.DefaultLyric;
            SplittedLyric = NotePresets.Default.SplittedLyric;
            CurrentPortamentoLength = NotePresets.Default.DefaultPortamento.PortamentoLength;
            CurrentPortamentoStart = NotePresets.Default.DefaultPortamento.PortamentoStart;
            CurrentPitchShape = (int)NotePresets.Default.DefaultPitchShape;
            CurrentVibratoLength = NotePresets.Default.DefaultVibrato.VibratoLength;
            CurrentVibratoPeriod = NotePresets.Default.DefaultVibrato.VibratoPeriod;
            CurrentVibratoDepth = NotePresets.Default.DefaultVibrato.VibratoDepth;
            CurrentVibratoIn = NotePresets.Default.DefaultVibrato.VibratoIn;
            CurrentVibratoOut = NotePresets.Default.DefaultVibrato.VibratoOut;
            CurrentVibratoShift = NotePresets.Default.DefaultVibrato.VibratoShift;
            CurrentVibratoDrift = NotePresets.Default.DefaultVibrato.VibratoDrift;
            CurrentVibratoVolLink = NotePresets.Default.DefaultVibrato.VibratoVolLink;
            AutoVibratoNoteLength = NotePresets.Default.AutoVibratoNoteDuration;
            AutoVibratoToggle = NotePresets.Default.AutoVibratoToggle;
            ApplyPortamentoPreset = null;
            ApplyVibratoPreset = null;
            PortamentoPresets.Clear();
            foreach (var preset in NotePresets.Default.PortamentoPresets) {
                PortamentoPresets.Add(preset);
            }
            VibratoPresets.Clear();
            foreach (var preset in NotePresets.Default.VibratoPresets) {
                VibratoPresets.Add(preset);
            }
            DocManager.Inst.ExecuteCmd(new NotePresetChangedNotification());
        }
    }
}

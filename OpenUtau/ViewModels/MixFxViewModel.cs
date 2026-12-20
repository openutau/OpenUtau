using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain.Effects;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    /// <summary>
    /// Backing view-model for the per-track Track Polish dialog.
    /// Operates on a single <see cref="UTrack"/>'s <see cref="UMixFx"/> instance.
    /// User presets (full-rack snapshots) live in <see cref="Preferences"/>.
    ///
    /// Every edit is pushed to the track immediately so it is heard during
    /// playback; <see cref="Revert"/> restores the state from when the dialog
    /// opened (Cancel), <see cref="Apply"/> keeps it (OK).
    /// </summary>
    public partial class MixFxViewModel : ViewModelBase {
        public class PresetOption {
            public string Key { get; }
            public string Label { get; }
            public PresetOption(string key, string label) {
                Key = key;
                Label = label;
            }
            public override string ToString() => Label;
        }

        [Reactive] public partial string TrackName { get; set; }

        public List<PresetOption> EqPresets { get; }
        public List<PresetOption> CompPresets { get; }
        public List<PresetOption> ReverbPresets { get; }

        public ObservableCollection<Preferences.MixFxUserPreset> UserPresets { get; }

        // The synthetic, always-present "Default" library entry.  Cannot be
        // deleted or overwritten and never persisted into Preferences.
        private readonly Preferences.MixFxUserPreset defaultPreset;

        [Reactive] public partial bool Enabled { get; set; }
        [Reactive] public partial bool EqEnabled { get; set; }
        [Reactive] public partial bool CompEnabled { get; set; }
        [Reactive] public partial bool ReverbEnabled { get; set; }
        [Reactive] public partial PresetOption? SelectedEq { get; set; }
        [Reactive] public partial PresetOption? SelectedComp { get; set; }
        [Reactive] public partial PresetOption? SelectedReverb { get; set; }
        [Reactive] public partial Preferences.MixFxUserPreset? SelectedUserPreset { get; set; }

        [Reactive] public partial double EqLowDb { get; set; }
        [Reactive] public partial double EqMidFreq { get; set; }
        [Reactive] public partial double EqMidDb { get; set; }
        [Reactive] public partial double EqHighDb { get; set; }

        [Reactive] public partial double CompThresholdDb { get; set; }
        [Reactive] public partial double CompRatio { get; set; }
        [Reactive] public partial double CompMakeupDb { get; set; }

        [Reactive] public partial double ReverbSize { get; set; }
        [Reactive] public partial double ReverbDamp { get; set; }
        [Reactive] public partial double ReverbWet { get; set; }
        [Reactive] public partial double ReverbPreDelayMs { get; set; }

        [Reactive] public partial bool ApplyOnExportMixdown { get; set; }

        // True when the currently-selected library entry is user-deletable
        // (anything except the protected Default entry).
        public bool CanDeleteSelectedPreset => canDeleteSelectedPreset.Value;
        private readonly ObservableAsPropertyHelper<bool> canDeleteSelectedPreset;

        public ReactiveCommand<RxVoid, RxVoid> ApplyRecommendedCommand { get; }
        public ReactiveCommand<RxVoid, RxVoid> SaveUserPresetCommand { get; }
        public ReactiveCommand<RxVoid, RxVoid> DeleteUserPresetCommand { get; }

        public Func<Task<string?>>? AskForName;

        private readonly Guid? trackId;
        // The track's MixFx when the dialog opened, restored on Cancel.
        private readonly Core.Doc.MixFxDoc? original;
        private bool suspendBindings;

        public MixFxViewModel() : this(null) { }

        public MixFxViewModel(Guid? trackId) {
            this.trackId = trackId;
            Core.Doc.TrackDoc? trackDoc = null;
            if (trackId is Guid id && DocManager.Inst.ProjectDoc.TryGetTrack(id, out var td)) {
                trackDoc = td;
            }
            TrackName = trackDoc?.TrackName ?? "Preview";

            EqPresets = FxPresets.EqPresetNames
                .Select(k => new PresetOption(k, PrettyLabel(k)))
                .ToList();
            CompPresets = FxPresets.CompPresetNames
                .Select(k => new PresetOption(k, PrettyLabel(k)))
                .ToList();
            ReverbPresets = FxPresets.ReverbPresetNames
                .Select(k => new PresetOption(k, PrettyLabel(k)))
                .ToList();

            defaultPreset = new Preferences.MixFxUserPreset {
                Name = ThemeManager.GetString("mixfx.library.default"),
                Fx = BuildDefaultFx(),
            };
            UserPresets = new ObservableCollection<Preferences.MixFxUserPreset> { defaultPreset };
            foreach (var p in Preferences.Default.MixFxUserPresets ?? new List<Preferences.MixFxUserPreset>()) {
                UserPresets.Add(p);
            }

            // Seed dialog state from track's existing FX, or sensible defaults.
            original = trackDoc?.MixFx;
            var fx = original ?? Core.Doc.MixFxDoc.CreateDefault();
            suspendBindings = true;
            try {
                Enabled = original?.Enabled ?? false;
                EqEnabled = fx.EqEnabled;
                CompEnabled = fx.CompEnabled;
                ReverbEnabled = fx.ReverbEnabled;
                SelectedEq = FindOrFirst(EqPresets, fx.EqPreset);
                SelectedComp = FindOrFirst(CompPresets, fx.CompPreset);
                SelectedReverb = FindOrFirst(ReverbPresets, fx.ReverbPreset);
                EqLowDb = fx.EqLowDb;
                EqMidFreq = fx.EqMidFreq;
                EqMidDb = fx.EqMidDb;
                EqHighDb = fx.EqHighDb;
                CompThresholdDb = fx.CompThresholdDb;
                CompRatio = fx.CompRatio;
                CompMakeupDb = fx.CompMakeupDb;
                ReverbSize = fx.ReverbSize;
                ReverbDamp = fx.ReverbDamp;
                ReverbWet = fx.ReverbWet;
                ReverbPreDelayMs = fx.ReverbPreDelayMs;
                ApplyOnExportMixdown = Preferences.Default.MixFxApplyOnExportMixdown;
            } finally {
                suspendBindings = false;
            }

            // Picking a preset reloads its parameters into the knobs.
            // WhenAnyValue emits the current value on subscribe; suspend so
            // that doesn't overwrite the track's saved values with the
            // preset's.
            suspendBindings = true;
            try {
                this.WhenAnyValue(x => x.SelectedEq).OfType<PresetOption>().Subscribe(opt => { if (opt != null) LoadEqPreset(opt.Key); });
                this.WhenAnyValue(x => x.SelectedComp).OfType<PresetOption>().Subscribe(opt => { if (opt != null) LoadCompPreset(opt.Key); });
                this.WhenAnyValue(x => x.SelectedReverb).OfType<PresetOption>().Subscribe(opt => { if (opt != null) LoadReverbPreset(opt.Key); });
                this.WhenAnyValue(x => x.SelectedUserPreset).OfType<Preferences.MixFxUserPreset>().Subscribe(p => { if (p != null) LoadUserPreset(p); });
            } finally {
                suspendBindings = false;
            }

            this.WhenAnyValue(x => x.SelectedUserPreset)
                .Select(p => p != null && !ReferenceEquals(p, defaultPreset))
                .ToProperty(this, x => x.CanDeleteSelectedPreset, out canDeleteSelectedPreset);

            // Live preview: any edit replaces the track's MixFx with a fresh
            // snapshot.  Swapping the reference (rather than mutating it)
            // means the audio thread never sees a half-updated set.
            Changed.Subscribe(_ => {
                if (trackId is Guid id) {
                    var mixFxDoc = BuildMixFxDoc();
                    DocManager.Inst.ApplyTransientDocEdit(
                        doc => Core.Doc.ProjectDocReducers.UpdateTrack(doc, id,
                            t => t with { MixFx = mixFxDoc }),
                        notify: false);
                }
            });

            ApplyRecommendedCommand = ReactiveCommand.Create(ApplyRecommended);
            SaveUserPresetCommand = ReactiveCommand.CreateFromTask(SaveUserPresetAsync);
            DeleteUserPresetCommand = ReactiveCommand.Create(DeleteUserPreset);
        }

        /// <summary>
        /// Routed through the library so that selecting Default → 111 → Default
        /// always fires a change event, fixing the "same item re-selected does
        /// nothing" ComboBox quirk.
        /// </summary>
        public void ApplyRecommended() {
            // If Default is already selected, force a change to re-fire load.
            if (ReferenceEquals(SelectedUserPreset, defaultPreset)) {
                SelectedUserPreset = null;
            }
            SelectedUserPreset = defaultPreset;
        }

        private static UMixFx BuildDefaultFx() {
            var e = FxPresets.Eq["vocal_air"];
            var c = FxPresets.Comp["gentle"];
            var r = FxPresets.Reverb["small_room"];
            return new UMixFx {
                Enabled = true,
                EqPreset = "vocal_air",
                EqLowDb = e.LowDb, EqMidFreq = e.MidFreq, EqMidDb = e.MidDb, EqHighDb = e.HighDb,
                CompPreset = "gentle",
                CompThresholdDb = c.ThresholdDb, CompRatio = c.Ratio, CompMakeupDb = c.MakeupDb,
                ReverbPreset = "small_room",
                ReverbSize = r.RoomSize, ReverbDamp = r.Damp, ReverbWet = 1.0,
                ReverbPreDelayMs = r.PreDelayMs,
            };
        }

        private void LoadEqPreset(string key) {
            if (suspendBindings) return;
            if (!FxPresets.Eq.TryGetValue(key, out var e)) return;
            suspendBindings = true;
            try {
                EqLowDb = e.LowDb;
                EqMidFreq = e.MidFreq;
                EqMidDb = e.MidDb;
                EqHighDb = e.HighDb;
            } finally {
                suspendBindings = false;
            }
        }
        private void LoadCompPreset(string key) {
            if (suspendBindings) return;
            if (!FxPresets.Comp.TryGetValue(key, out var c)) return;
            suspendBindings = true;
            try {
                CompThresholdDb = c.ThresholdDb;
                CompRatio = c.Ratio;
                CompMakeupDb = c.MakeupDb;
            } finally {
                suspendBindings = false;
            }
        }
        private void LoadReverbPreset(string key) {
            if (suspendBindings) return;
            if (!FxPresets.Reverb.TryGetValue(key, out var r)) return;
            suspendBindings = true;
            try {
                ReverbSize = r.RoomSize;
                ReverbDamp = r.Damp;
                ReverbWet = 1.0;
                ReverbPreDelayMs = r.PreDelayMs;
            } finally {
                suspendBindings = false;
            }
        }

        private void LoadUserPreset(Preferences.MixFxUserPreset p) {
            if (p == null || p.Fx == null) return;
            var fx = p.Fx;
            suspendBindings = true;
            try {
                Enabled = fx.Enabled || Enabled;
                EqEnabled = fx.EqEnabled;
                CompEnabled = fx.CompEnabled;
                ReverbEnabled = fx.ReverbEnabled;
                SelectedEq = FindOrFirst(EqPresets, fx.EqPreset);
                SelectedComp = FindOrFirst(CompPresets, fx.CompPreset);
                SelectedReverb = FindOrFirst(ReverbPresets, fx.ReverbPreset);
                EqLowDb = fx.EqLowDb; EqMidFreq = fx.EqMidFreq; EqMidDb = fx.EqMidDb; EqHighDb = fx.EqHighDb;
                CompThresholdDb = fx.CompThresholdDb; CompRatio = fx.CompRatio; CompMakeupDb = fx.CompMakeupDb;
                ReverbSize = fx.ReverbSize; ReverbDamp = fx.ReverbDamp; ReverbWet = fx.ReverbWet;
                ReverbPreDelayMs = fx.ReverbPreDelayMs;
            } finally {
                suspendBindings = false;
            }
        }

        public async Task SaveUserPresetAsync() {
            if (AskForName == null) return;
            string? name = await AskForName();
            if (string.IsNullOrWhiteSpace(name)) return;
            // Don't allow overwriting the synthetic Default entry by name.
            if (name == defaultPreset.Name) return;
            var snapshot = new Preferences.MixFxUserPreset { Name = name!, Fx = BuildUMixFx() };
            var existing = UserPresets.FirstOrDefault(p => p.Name == name && !ReferenceEquals(p, defaultPreset));
            if (existing != null) {
                int idx = UserPresets.IndexOf(existing);
                UserPresets[idx] = snapshot;
            } else {
                UserPresets.Add(snapshot);
            }
            PersistUserPresets();
            SelectedUserPreset = snapshot;
        }

        public void DeleteUserPreset() {
            if (SelectedUserPreset == null) return;
            if (ReferenceEquals(SelectedUserPreset, defaultPreset)) return;
            UserPresets.Remove(SelectedUserPreset);
            PersistUserPresets();
            SelectedUserPreset = null;
        }

        private void PersistUserPresets() {
            Preferences.Default.MixFxUserPresets = UserPresets
                .Where(p => !ReferenceEquals(p, defaultPreset))
                .ToList();
            Preferences.Save();
        }

        private static string PrettyLabel(string key) {
            if (string.IsNullOrEmpty(key)) return key;
            var parts = key.Split('_');
            for (int i = 0; i < parts.Length; i++) {
                if (parts[i].Length == 0) continue;
                parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i].Substring(1);
            }
            return string.Join(" ", parts);
        }

        private PresetOption FindOrFirst(List<PresetOption> list, string key) {
            return list.FirstOrDefault(o => o.Key == key) ?? list[0];
        }

        public UMixFx BuildUMixFx() {
            return new UMixFx {
                Enabled = Enabled,
                EqEnabled = EqEnabled,
                CompEnabled = CompEnabled,
                ReverbEnabled = ReverbEnabled,
                EqPreset = SelectedEq?.Key ?? FxPresets.Off,
                CompPreset = SelectedComp?.Key ?? FxPresets.Off,
                ReverbPreset = SelectedReverb?.Key ?? FxPresets.Off,
                EqLowDb = EqLowDb, EqMidFreq = EqMidFreq, EqMidDb = EqMidDb, EqHighDb = EqHighDb,
                CompThresholdDb = CompThresholdDb, CompRatio = CompRatio, CompMakeupDb = CompMakeupDb,
                ReverbSize = ReverbSize, ReverbDamp = ReverbDamp, ReverbWet = ReverbWet,
                ReverbPreDelayMs = ReverbPreDelayMs,
            };
        }

        public Core.Doc.MixFxDoc BuildMixFxDoc() {
            return new Core.Doc.MixFxDoc(
                Enabled: Enabled,
                EqEnabled: EqEnabled,
                CompEnabled: CompEnabled,
                ReverbEnabled: ReverbEnabled,
                EqPreset: SelectedEq?.Key ?? FxPresets.Off,
                CompPreset: SelectedComp?.Key ?? FxPresets.Off,
                ReverbPreset: SelectedReverb?.Key ?? FxPresets.Off,
                EqLowDb: EqLowDb, EqMidFreq: EqMidFreq, EqMidDb: EqMidDb, EqHighDb: EqHighDb,
                CompThresholdDb: CompThresholdDb, CompRatio: CompRatio, CompMakeupDb: CompMakeupDb,
                ReverbSize: ReverbSize, ReverbDamp: ReverbDamp, ReverbWet: ReverbWet,
                ReverbPreDelayMs: ReverbPreDelayMs);
        }

        /// <summary>Undo the live preview: put back the track's MixFx from when the dialog opened.</summary>
        public void Revert() {
            if (trackId is Guid id) {
                DocManager.Inst.ApplyTransientDocEdit(
                    doc => Core.Doc.ProjectDocReducers.UpdateTrack(doc, id,
                        t => t with { MixFx = original }),
                    notify: false);
            }
        }

        /// <summary>
        /// Commit dialog state back to the track + Preferences.  Called on OK.  The whole session
        /// of live edits becomes one undo step, from the rack as it was when the dialog opened.
        /// </summary>
        public void Apply() {
            if (trackId is Guid id) {
                var mixFxDoc = BuildMixFxDoc();
                DocManager.Inst.ApplyTransientDocEdit(
                    doc => Core.Doc.ProjectDocReducers.UpdateTrack(doc, id,
                        t => t with { MixFx = mixFxDoc }),
                    notify: false);
                DocManager.Inst.RecordPreviewedEdit(
                    doc => Core.Doc.ProjectDocReducers.UpdateTrack(doc, id,
                        t => Equals(t.MixFx, original) ? t : t with { MixFx = original }),
                    new SetTrackMixFxCommand(id, mixFxDoc),
                    "command.track.mixfx");
            }
            Preferences.Default.MixFxApplyOnExportMixdown = ApplyOnExportMixdown;
            Preferences.Save();
        }
    }
}

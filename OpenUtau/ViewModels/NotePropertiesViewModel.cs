using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class NotePropertiesViewModel : ViewModelBase, ICmdSubscriber {
        public string Title { get => ThemeManager.GetString("noteproperty") + " (" + selectedNoteIds.Count + " notes)"; }
        [Reactive] public partial string Lyric { get; set; } = string.Empty;
        [Reactive] public partial string Tone { get; set; } = string.Empty;
        [Reactive] public partial int Tuning { get; set; }
        [Reactive] public partial FontWeight TuningFontWeight { get; set; } = FontWeight.Normal;
        [Reactive] public partial float PortamentoLength { get; set; }
        [Reactive] public partial float PortamentoStart { get; set; }
        [Reactive] public partial int PitchCurveShape { get; set; } = -1;
        [Reactive] public partial bool VibratoEnable { get; set; }
        [Reactive] public partial float VibratoLength { get; set; }
        [Reactive] public partial float VibratoPeriod { get; set; }
        [Reactive] public partial float VibratoDepth { get; set; }
        [Reactive] public partial float VibratoIn { get; set; }
        [Reactive] public partial float VibratoOut { get; set; }
        [Reactive] public partial float VibratoShift { get; set; }
        [Reactive] public partial float VibratoDrift { get; set; }
        [Reactive] public partial float VibratoVolLink { get; set; }
        [Reactive] public partial float AutoVibratoNoteLength { get; set; }
        [Reactive] public partial bool AutoVibratoToggle { get; set; }
        [Reactive] public partial bool IsNoteSelected { get; set; } = false;
        [Reactive] public partial IReadOnlyList<MenuItemViewModel>? PhonemizerMenuItems { get; set; }
        public ReactiveCommand<string?, RxVoid> SelectPhonemizerCommand { get; }
        [Reactive] public partial bool IsPhonemizerEnabled { get; set; } = true;
        public string PhonemizerOverrideText {
            get {
                string? targetId = PhonemizerOverride;
                bool isDefault = string.IsNullOrEmpty(targetId);
                if (isDefault) {
                    var trackDoc = CurrentTrackDoc;
                    if (trackDoc == null) return "Default";
                    string trackId = trackDoc.PhonemizerName ?? string.Empty;
                    return $"Default ({GetPhonemizerDisplayName(trackId)})";
                }
                var factory = PhonemizerFactory.GetAll().FirstOrDefault(f =>
                    f.name == targetId || f.Id == targetId || f.type.Name == targetId);
                if (factory != null) {
                    string displayName = !string.IsNullOrEmpty(factory.tag) ? factory.tag : factory.language;
                    return !string.IsNullOrEmpty(displayName) ? displayName : factory.ToString();
                }
                return targetId ?? "Default";
            }
        }

        private string? _phonemizerOverride;
        public string? PhonemizerOverride {
            get => _phonemizerOverride;
            set {
                this.RaiseAndSetIfChanged(ref _phonemizerOverride, value);
                this.RaisePropertyChanged(nameof(PhonemizerOverrideText));
            }
        }
        [Reactive] public partial ObservableCollection<NotePresets.PortamentoPreset>? PortamentoPresets { get; private set; }
        public NotePresets.PortamentoPreset? ApplyPortamentoPreset {
            get => appliedPortamentoPreset;
            set => this.RaiseAndSetIfChanged(ref appliedPortamentoPreset, value);
        }
        [Reactive] public partial ObservableCollection<NotePresets.VibratoPreset>? VibratoPresets { get; private set; }
        public NotePresets.VibratoPreset? ApplyVibratoPreset {
            get => appliedVibratoPreset;
            set => this.RaiseAndSetIfChanged(ref appliedVibratoPreset, value);
        }
        private NotePresets.PortamentoPreset? appliedPortamentoPreset = NotePresets.Default.DefaultPortamento;
        private NotePresets.VibratoPreset? appliedVibratoPreset = NotePresets.Default.DefaultVibrato;

        public Guid? PartId { get; private set; }
        private readonly HashSet<Guid> selectedNoteIds = new HashSet<Guid>();
        public List<NotePropertyExpViewModel> Expressions = new List<NotePropertyExpViewModel>();
        public static bool PanelControlPressed { get; set; } = false;
        public static bool NoteLoading { get; set; } = false;
        private static bool AllowNoteEdit { get => PanelControlPressed && !NoteLoading; }

        private VoicePartDoc? CurrentPartDoc =>
            PartId is Guid id && DocManager.Inst.ProjectDoc.TryGetVoicePart(id, out var vp) ? vp : null;

        private TrackDoc? CurrentTrackDoc =>
            CurrentPartDoc is { } vp ? DocManager.Inst.ProjectDoc.GetTrackByNo(vp.TrackNo) : null;

        private List<NoteDoc> ResolveSelectedNotes() {
            var vp = CurrentPartDoc;
            if (vp == null || selectedNoteIds.Count == 0) {
                return new List<NoteDoc>();
            }
            var list = new List<NoteDoc>(selectedNoteIds.Count);
            for (int i = 0; i < vp.Notes.Length; i++) {
                if (selectedNoteIds.Contains(vp.Notes[i].Id)) {
                    list.Add(vp.Notes[i]);
                }
            }
            return list;
        }

        public NotePropertiesViewModel() {
            PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
            VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);

            SubscribeExtensions.Subscribe(this.WhenAnyValue(vm => vm.ApplyPortamentoPreset)
                    .OfType<NotePresets.PortamentoPreset>(), portamentoPreset => {
                        if (portamentoPreset != null) {
                            DocManager.Inst.StartUndoGroup("command.pitch.editpoint");
                            PanelControlPressed = true;
                            SetNoteParams("PortamentoPreset", portamentoPreset);
                            PanelControlPressed = false;
                            DocManager.Inst.EndUndoGroup();
                            RefreshFromSelection();
                        }
                    });
            SubscribeExtensions.Subscribe(this.WhenAnyValue(vm => vm.ApplyVibratoPreset)
                    .OfType<NotePresets.VibratoPreset>(), vibratoPreset => {
                        if (vibratoPreset != null) {
                            DocManager.Inst.StartUndoGroup("command.vibrato.edit");
                            PanelControlPressed = true;
                            SetNoteParams("VibratoLength", Math.Max(0, Math.Min(100, vibratoPreset.VibratoLength)));
                            SetNoteParams("VibratoPeriod", Math.Max(5, Math.Min(500, vibratoPreset.VibratoPeriod)));
                            SetNoteParams("VibratoDepth", Math.Max(5, Math.Min(200, vibratoPreset.VibratoDepth)));
                            SetNoteParams("VibratoIn", Math.Max(0, Math.Min(100, vibratoPreset.VibratoIn)));
                            SetNoteParams("VibratoOut", Math.Max(0, Math.Min(100, vibratoPreset.VibratoOut)));
                            SetNoteParams("VibratoShift", Math.Max(0, Math.Min(100, vibratoPreset.VibratoShift)));
                            SetNoteParams("VibratoDrift", Math.Max(-100, Math.Min(100, vibratoPreset.VibratoDrift)));
                            SetNoteParams("VibratoVolLink", Math.Max(0, Math.Min(100, vibratoPreset.VibratoVolLink)));
                            PanelControlPressed = false;
                            DocManager.Inst.EndUndoGroup();
                            RefreshFromSelection();
                        }
                    });
            SubscribeExtensions.Subscribe(this.WhenAnyValue(vm => vm.PitchCurveShape)
                    .WhereNotNull(), shape => {
                        if (shape >= 0) {
                            DocManager.Inst.StartUndoGroup("command.pitch.editpoint");
                            PanelControlPressed = true;
                            SetNoteParams("PitchCurveShape", shape);
                            PanelControlPressed = false;
                            DocManager.Inst.EndUndoGroup();
                        }
                    });
            SelectPhonemizerCommand = ReactiveCommand.Create<string?>(name => {
                DocManager.Inst.StartUndoGroup("command.property.edit");
                PanelControlPressed = true;
                SetNoteParams("PhonemizerOverride", name);
                PanelControlPressed = false;
                DocManager.Inst.EndUndoGroup();
            });

            SubscribeExtensions.Subscribe(MessageBus.Current.Listen<NotesSelectionEvent>(), e => {
                if (PanelControlPressed) {
                    PanelControlPressed = false;
                    DocManager.Inst.EndUndoGroup();
                }
                NoteLoading = true;

                selectedNoteIds.Clear();
                selectedNoteIds.UnionWith(e.selectedNoteIds);
                selectedNoteIds.UnionWith(e.tempSelectedNoteIds);
                OnSelectNotes();

                NoteLoading = false;
            });

            DocManager.Inst.AddSubscriber(this);
        }

        // note -> panel
        private void OnSelectNotes() {
            this.RaisePropertyChanged(nameof(Title));
            ApplyPortamentoPreset = null;
            ApplyVibratoPreset = null;
            PitchCurveShape = -1;

            var selected = ResolveSelectedNotes();
            if (selected.Count > 0) {
                IsNoteSelected = true;
                var note = selected[0];
                IsPhonemizerEnabled = !note.Lyric.StartsWith("+");
                if (!IsPhonemizerEnabled) {
                    PhonemizerOverride = ThemeManager.GetString("noteproperty.parent.phonemizer");
                } else {
                    PhonemizerOverride = note.PhonemizerOverride ?? "";
                }

                Lyric = note.Lyric;
                Tone = MusicMath.GetToneName(note.Tone);
                Tuning = note.Tuning;
                SetTuningFontWeight(selected);
                if (note.Pitch.Data.Length >= 2) {
                    PortamentoLength = note.Pitch.Data[^1].X - note.Pitch.Data[0].X;
                    PortamentoStart = note.Pitch.Data[0].X;
                } else {
                    PortamentoLength = NotePresets.Default.DefaultPortamento.PortamentoLength;
                    PortamentoStart = NotePresets.Default.DefaultPortamento.PortamentoStart;
                }
                VibratoEnable = note.Vibrato.Length != 0;
                VibratoLength = note.Vibrato.Length;
                VibratoPeriod = note.Vibrato.Period;
                VibratoDepth = note.Vibrato.Depth;
                VibratoIn = note.Vibrato.In;
                VibratoOut = note.Vibrato.Out;
                VibratoShift = note.Vibrato.Shift;
                VibratoDrift = note.Vibrato.Drift;
                VibratoVolLink = note.Vibrato.VolLink;
            } else {
                IsNoteSelected = false;
                Lyric = string.Empty;
                Tone = string.Empty;
                Tuning = 0;
                PhonemizerOverride = "";
                SetTuningFontWeight(selected);
                PortamentoLength = NotePresets.Default.DefaultPortamento.PortamentoLength;
                PortamentoStart = NotePresets.Default.DefaultPortamento.PortamentoStart;
                VibratoEnable = false;
                VibratoLength = NotePresets.Default.DefaultVibrato.VibratoLength;
                VibratoPeriod = NotePresets.Default.DefaultVibrato.VibratoPeriod;
                VibratoDepth = NotePresets.Default.DefaultVibrato.VibratoDepth;
                VibratoIn = NotePresets.Default.DefaultVibrato.VibratoIn;
                VibratoOut = NotePresets.Default.DefaultVibrato.VibratoOut;
                VibratoShift = NotePresets.Default.DefaultVibrato.VibratoShift;
                VibratoDrift = NotePresets.Default.DefaultVibrato.VibratoDrift;
                VibratoVolLink = NotePresets.Default.DefaultVibrato.VibratoVolLink;
            }
            AutoVibratoNoteLength = NotePresets.Default.AutoVibratoNoteDuration;
            AutoVibratoToggle = NotePresets.Default.AutoVibratoToggle;

            AttachExpressions(selected);
        }

        private static IRenderer? ResolveTrackRenderer(TrackDoc trackDoc) {
            var singer = !string.IsNullOrEmpty(trackDoc.SingerId)
                ? SingerManager.Inst.GetSinger(trackDoc.SingerId)
                : null;
            if (singer == null || !singer.Found || !singer.Loaded) {
                return Preferences.Default.PlaySineWhenNoSinger ? SineRenderer.Instance : null;
            }
            string? name = trackDoc.RendererSettings.Renderer;
            if (string.IsNullOrEmpty(name)) {
                name = Renderers.GetDefaultRenderer(singer.SingerType);
            }
            return Renderers.GetOrCreate(name);
        }

        public void LoadPart(Guid? partId) {
            Expressions.Clear();
            var doc = DocManager.Inst.ProjectDoc;
            if (partId is Guid id && doc.TryGetVoicePart(id, out var partDoc)) {
                var trackDoc = doc.GetTrackByNo(partDoc.TrackNo);
                if (trackDoc == null) {
                    return;
                }
                PartId = id;
                var renderer = ResolveTrackRenderer(trackDoc);
                if (renderer != null) {
                    var singer = !string.IsNullOrEmpty(trackDoc.SingerId)
                        ? SingerManager.Inst.GetSinger(trackDoc.SingerId)
                        : null;
                    string[]? voiceColors = singer != null && singer.Found && singer.Loaded && singer.Subbanks.Count > 0
                        ? singer.Subbanks.Select(s => s.Color).Distinct().OrderBy(c => c).ToArray()
                        : null;
                    var seenAbbrs = new HashSet<string>();
                    void TryAddExpression(ExpressionDescriptorDoc descDoc) {
                        if (!seenAbbrs.Add(descDoc.Abbr)) {
                            return;
                        }
                        var uDesc = MutableProjectBridge.ToMutable(descDoc);
                        if (!renderer.SupportsExpression(uDesc)) {
                            return;
                        }
                        if (descDoc.Type is UExpressionType.Numerical or UExpressionType.Options) {
                            var viewModel = new NotePropertyExpViewModel(descDoc, this);
                            if (descDoc.Abbr == Ustx.CLR && voiceColors != null && voiceColors.Length > 0) {
                                viewModel.Options.Clear();
                                foreach (var opt in voiceColors) {
                                    viewModel.Options.Add(opt);
                                }
                            }
                            Expressions.Add(viewModel);
                        }
                    }
                    foreach (var kv in doc.Expressions) {
                        if (doc.TryGetTrackExpression(partDoc.TrackNo, kv.Key, out var descDoc)) {
                            TryAddExpression(descDoc);
                        }
                    }
                    foreach (var trackExp in trackDoc.TrackExpressions) {
                        TryAddExpression(trackExp);
                    }
                }
                AttachExpressions(ResolveSelectedNotes());
                RefreshPhonemizers();
            } else {
                PartId = null;
            }
        }

        private string GetPhonemizerDisplayName(string? targetId) {
            if (string.IsNullOrEmpty(targetId)) return "Default";
            var factory = PhonemizerFactory.GetAll().FirstOrDefault(f =>
                f.name == targetId || f.Id == targetId || f.type.Name == targetId);

            if (factory == null) return targetId;
            string displayName = !string.IsNullOrEmpty(factory.tag) ? factory.tag : factory.language;
            return !string.IsNullOrEmpty(displayName) ? displayName : factory.ToString();
        }

        public void RefreshPhonemizers() {
            var items = new List<MenuItemViewModel>();

            string defaultHeader = "Default";
            if (CurrentTrackDoc is { } trackDoc) {
                string trackId = trackDoc.PhonemizerName ?? "";
                defaultHeader = $"Default ({GetPhonemizerDisplayName(trackId)})";
            }
            items.Add(new MenuItemViewModel() {
                Header = defaultHeader,
                Command = SelectPhonemizerCommand,
                CommandParameter = null
            });

            items.Add(new MenuItemViewModel() { Header = "-", Height = 1 });
            items.AddRange(Preferences.Default.RecentPhonemizers
                .Select(name => PhonemizerFactory.Get(name))
                .OfType<PhonemizerFactory>()
                .OrderBy(factory => factory.tag)
                .Select(factory => new MenuItemViewModel() {
                    Header = factory.ToString(),
                    Command = SelectPhonemizerCommand,
                    CommandParameter = factory.name,
                }));

            items.Add(new MenuItemViewModel() {
                Header = $"{ThemeManager.GetString("tracks.more")} ...",
                Items = PhonemizerFactory.GetAll().GroupBy(factory => factory.language)
                .OrderBy(group => group.Key)
                .Select(group => new MenuItemViewModel() {
                    Header = GetPhonemizerGroupHeader(group.Key),
                    Items = group.Select(factory => new MenuItemViewModel() {
                        Header = factory.ToString(),
                        Command = SelectPhonemizerCommand,
                        CommandParameter = factory.name,
                    }).ToArray(),
                }).ToArray()
            });

            PhonemizerMenuItems = items;
        }

        public string GetPhonemizerGroupHeader(string key) {
            if (string.IsNullOrEmpty(key)) return "General";
            if (ThemeManager.TryGetString($"languages.{key.ToLowerInvariant()}", out var value)) {
                return $"{key}: {value}";
            }
            return key;
        }

        private void AttachExpressions(List<NoteDoc> selected) {
            if (Expressions.Count > 0) {
                if (selected.Count > 0) {
                    var note = selected[0];

                    foreach (NotePropertyExpViewModel exp in Expressions) {
                        exp.IsNoteSelected = true;
                        NoteExpressionDoc? phonemeExpression = null;
                        for (int i = 0; i < note.PhonemeExpressions.Length; i++) {
                            var pe = note.PhonemeExpressions[i];
                            if (pe.Abbr == exp.abbr && pe.Index == 0) {
                                phonemeExpression = pe;
                                break;
                            }
                        }
                        if (phonemeExpression is { } found) {
                            if (exp.IsNumerical) {
                                exp.Value = found.Value;
                            } else if (exp.IsOptions) {
                                exp.SelectedOption = (int)found.Value;
                            }
                            exp.HasValue = true;
                        } else {
                            if (exp.IsNumerical) {
                                exp.Value = exp.defaultValue;
                            } else if (exp.IsOptions) {
                                exp.SelectedOption = (int)exp.defaultValue;
                            }

                            bool anyHas = false;
                            for (int s = 0; s < selected.Count && !anyHas; s++) {
                                var exps = selected[s].PhonemeExpressions;
                                for (int i = 0; i < exps.Length; i++) {
                                    if (exps[i].Abbr == exp.abbr) {
                                        anyHas = true;
                                        break;
                                    }
                                }
                            }
                            exp.HasValue = anyHas;
                        }
                    }
                } else {
                    foreach (NotePropertyExpViewModel exp in Expressions) {
                        exp.IsNoteSelected = false;
                        exp.HasValue = false;
                        if (exp.IsNumerical) {
                            exp.Value = exp.defaultValue;
                        } else if (exp.IsOptions) {
                            exp.SelectedOption = (int)exp.defaultValue;
                        }
                    }
                }
            }
        }

        #region ICmdSubscriber
        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is TrackChangePhonemizerCommand) {
                RefreshPhonemizers();
                this.RaisePropertyChanged(nameof(PhonemizerOverrideText));
            }
            if (cmd is NotePresetChangedNotification) {
                PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
                VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);
                return;
            }
            var selected = ResolveSelectedNotes();
            if (selected.Count == 0) {
                return;
            }
            var note = selected[0];

            if (cmd is NoteCommand) {
                if (cmd is ChangeNoteLyricCommand) {
                    Lyric = note.Lyric;
                    this.RaisePropertyChanged(nameof(Lyric));
                } else if (cmd is MoveNoteCommand) {
                    Tone = MusicMath.GetToneName(note.Tone);
                    this.RaisePropertyChanged(nameof(Tone));
                } else if (cmd is ChangeNoteTuningCommand) {
                    Tuning = note.Tuning;
                    SetTuningFontWeight(selected);
                    this.RaisePropertyChanged(nameof(Tuning));
                    this.RaisePropertyChanged(nameof(TuningFontWeight));
                } else if (cmd is VibratoCommand) {
                    if (cmd is VibratoLengthCommand || cmd is SetVibratoCommand) {
                        VibratoEnable = note.Vibrato.Length > 0;
                        VibratoLength = note.Vibrato.Length;
                        this.RaisePropertyChanged(nameof(VibratoEnable));
                        this.RaisePropertyChanged(nameof(VibratoLength));
                    }
                    if (cmd is VibratoFadeInCommand || cmd is SetVibratoCommand) {
                        VibratoIn = note.Vibrato.In;
                        this.RaisePropertyChanged(nameof(VibratoIn));
                    }
                    if (cmd is VibratoFadeOutCommand || cmd is SetVibratoCommand) {
                        VibratoOut = note.Vibrato.Out;
                        this.RaisePropertyChanged(nameof(VibratoOut));
                    }
                    if (cmd is VibratoDepthCommand || cmd is SetVibratoCommand) {
                        VibratoDepth = note.Vibrato.Depth;
                        this.RaisePropertyChanged(nameof(VibratoDepth));
                    }
                    if (cmd is VibratoPeriodCommand || cmd is SetVibratoCommand) {
                        VibratoPeriod = note.Vibrato.Period;
                        this.RaisePropertyChanged(nameof(VibratoPeriod));
                    }
                    if (cmd is VibratoShiftCommand || cmd is SetVibratoCommand) {
                        VibratoShift = note.Vibrato.Shift;
                        this.RaisePropertyChanged(nameof(VibratoShift));
                    }
                    if (cmd is VibratoDriftCommand || cmd is SetVibratoCommand) {
                        VibratoDrift = note.Vibrato.Drift;
                        this.RaisePropertyChanged(nameof(VibratoDrift));
                    }
                    if (cmd is VibratoVolumeLinkCommand || cmd is SetVibratoCommand) {
                        VibratoVolLink = note.Vibrato.VolLink;
                        this.RaisePropertyChanged(nameof(VibratoVolLink));
                    }
                } else if (cmd is ChangeNotePhonemizerCommand) {
                    PhonemizerOverride = note.PhonemizerOverride ?? "";
                }
            } else if (cmd is ExpCommand) {
                if (cmd is PitchExpCommand) {
                    if (note.Pitch.Data.Length >= 2) {
                        PortamentoLength = note.Pitch.Data[^1].X - note.Pitch.Data[0].X;
                        PortamentoStart = note.Pitch.Data[0].X;
                    } else {
                        PortamentoLength = NotePresets.Default.DefaultPortamento.PortamentoLength;
                        PortamentoStart = NotePresets.Default.DefaultPortamento.PortamentoStart;
                    }
                    this.RaisePropertyChanged(nameof(PortamentoLength));
                    this.RaisePropertyChanged(nameof(PortamentoStart));
                } else if (cmd is SetNoteExpressionCommand || cmd is SetNotesSameExpressionCommand || cmd is SetPhonemeExpressionCommand || cmd is ResetExpressionsCommand) {
                    AttachExpressions(selected);
                }
            } else if (cmd is ValidateProjectNotification && !PanelControlPressed) {
                RefreshFromSelection();
            }
        }
        #endregion

        private void RefreshFromSelection() {
            NoteLoading = true;
            try {
                OnSelectNotes();
            } finally {
                NoteLoading = false;
            }
        }

        private void SetTuningFontWeight(List<NoteDoc> selected) {
            TuningFontWeight = selected.Any(n => n.Tuning != 0)
                ? FontWeight.Bold
                : FontWeight.Normal;
        }

        private float ParseValue(object? obj, string tag, float min, float max, float defaultValue) {
            if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f))) {
                if (tag.EndsWith("_TextBox")) {
                    return f;
                }
                return Math.Clamp(f, min, max);
            }
            return defaultValue;
        }

        private void EditSelectedNotes(
            Guid partId,
            Func<NoteDoc, NoteDoc> updater,
            bool skipPhonemizer = true,
            string? nameKey = null) {
            var ids = new HashSet<Guid>(selectedNoteIds);
            DocManager.Inst.ExecuteDocEdit(
                doc => ProjectDocReducers.UpdateNotes(doc, partId, ids, updater),
                nameKey: nameKey,
                validateOptions: new ValidateOptions {
                    SkipTiming = true,
                    PartId = partId,
                    SkipPhonemizer = skipPhonemizer,
                },
                notification: new ValidateProjectNotification());
        }

        // panel -> note
        public void SetNoteParams(string tag, object? obj) {
            if (!AllowNoteEdit || PartId is not Guid partId || selectedNoteIds.Count == 0) {
                return;
            }
            var selected = ResolveSelectedNotes();
            if (selected.Count == 0) {
                return;
            }
            if (tag == "Lyric") {
                if (obj is string s && !string.IsNullOrEmpty(s)) {
                    DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(
                        partId,
                        selected.Select(n => n.Id).ToArray(),
                        Enumerable.Repeat(s, selected.Count).ToArray()));
                } else {
                    Lyric = selected[0].Lyric;
                    this.RaisePropertyChanged(nameof(Lyric));
                }
            } else if (tag == "PhonemizerOverride") {
                string? newOverride = obj as string;
                if (string.IsNullOrEmpty(newOverride)) {
                    newOverride = null;
                }
                EditSelectedNotes(partId,
                    n => n.PhonemizerOverride == newOverride ? n : n with { PhonemizerOverride = newOverride },
                    skipPhonemizer: false);
                PhonemizerOverride = newOverride ?? "";
            } else if (tag == "Tone") {
                try {
                    if (obj is string s && !string.IsNullOrEmpty(s)) {
                        int tone = MusicMath.NameToTone(s);
                        if ((s.StartsWith("+") || s.StartsWith("-")) && int.TryParse(s, out int delta) && delta != 0) {
                            EditSelectedNotes(partId, n => n with { Tone = n.Tone + delta }, skipPhonemizer: false);
                        } else if (tone >= 0) {
                            EditSelectedNotes(partId, n => n.Tone == tone ? n : n with { Tone = tone }, skipPhonemizer: false);
                        } else {
                            throw new FormatException();
                        }
                    } else {
                        throw new FormatException();
                    }
                } catch {
                    Tone = MusicMath.GetToneName(selected[0].Tone);
                    this.RaisePropertyChanged(nameof(Tone));
                }
            } else if (tag == "Tuning") {
                int value = obj != null && (obj is int i || int.TryParse(obj.ToString(), out i)) && i >= -100 && i <= 100
                    ? i
                    : 0;
                EditSelectedNotes(partId, n => n.Tuning == value ? n : n with { Tuning = value });
                Tuning = value;
                SetTuningFontWeight(ResolveSelectedNotes());
            } else if (tag == "PortamentoLength" || tag == "PortamentoLength_TextBox") {
                PortamentoLength = ParseValue(obj, tag, 2, 320, NotePresets.Default.DefaultPortamento.PortamentoLength);
                float targetLen = PortamentoLength;
                EditSelectedNotes(partId, n => {
                    if (n.Pitch.Data.Length < 2) {
                        return n;
                    }
                    float firstX = n.Pitch.Data[0].X;
                    float oldLen = n.Pitch.Data[^1].X - firstX;
                    if (oldLen <= 0) {
                        return n;
                    }
                    float scale = targetLen / oldLen;
                    var builder = ImmutableArray.CreateBuilder<PitchPointDoc>(n.Pitch.Data.Length);
                    builder.Add(n.Pitch.Data[0]);
                    for (int i = 1; i < n.Pitch.Data.Length; i++) {
                        var pt = n.Pitch.Data[i];
                        builder.Add(pt with { X = firstX + (pt.X - firstX) * scale });
                    }
                    return n with { Pitch = n.Pitch with { Data = builder.MoveToImmutable() } };
                });
            } else if (tag == "PortamentoStart" || tag == "PortamentoStart_TextBox") {
                float oldStart = selected[0].Pitch.Data.Length > 0
                    ? selected[0].Pitch.Data[0].X
                    : NotePresets.Default.DefaultPortamento.PortamentoStart;
                PortamentoStart = ParseValue(obj, tag, -200, 200, NotePresets.Default.DefaultPortamento.PortamentoStart);
                float deltaX = PortamentoStart - oldStart;
                if (deltaX != 0) {
                    EditSelectedNotes(partId, n => {
                        if (n.Pitch.Data.Length == 0) {
                            return n;
                        }
                        var builder = ImmutableArray.CreateBuilder<PitchPointDoc>(n.Pitch.Data.Length);
                        for (int i = 0; i < n.Pitch.Data.Length; i++) {
                            var pt = n.Pitch.Data[i];
                            builder.Add(pt with { X = pt.X + deltaX });
                        }
                        return n with { Pitch = n.Pitch with { Data = builder.MoveToImmutable() } };
                    });
                }
            } else if (tag == "PortamentoPreset") {
                if (obj is NotePresets.PortamentoPreset preset) {
                    PortamentoStart = preset.PortamentoStart;
                    PortamentoLength = preset.PortamentoLength;
                    var pitchDoc = CreatePitchDocFromPreset(preset);
                    EditSelectedNotes(partId, n => n with { Pitch = pitchDoc });
                }
            } else if (tag == "PitchCurveShape") {
                if (obj != null && (obj is int value || int.TryParse(obj.ToString(), out value)) && Enum.IsDefined(typeof(PitchPointShape), value)) {
                    var shape = (PitchPointShape)value;
                    EditSelectedNotes(partId, n => {
                        if (n.Pitch.Data.Length == 0) {
                            return n;
                        }
                        var builder = ImmutableArray.CreateBuilder<PitchPointDoc>(n.Pitch.Data.Length);
                        for (int i = 0; i < n.Pitch.Data.Length; i++) {
                            builder.Add(n.Pitch.Data[i] with { Shape = shape });
                        }
                        return n with { Pitch = n.Pitch with { Data = builder.MoveToImmutable() } };
                    });
                }
            } else if (tag == "VibratoLength") {
                float value = obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 0 && f <= 100
                    ? f
                    : NotePresets.Default.DefaultVibrato.VibratoLength;
                Guid firstId = selected[0].Id;
                bool autoToggle = AutoVibratoToggle;
                float autoLen = AutoVibratoNoteLength;
                EditSelectedNotes(partId, n => {
                    float nextLen = (n.Id != firstId && autoToggle && n.Duration < autoLen) ? 0 : value;
                    return n.Vibrato.Length == nextLen ? n : n with { Vibrato = n.Vibrato with { Length = nextLen } };
                });
                VibratoEnable = value > 0;
            } else if (tag == "VibratoPeriod") {
                float value = obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 5 && f <= 500
                    ? f
                    : NotePresets.Default.DefaultVibrato.VibratoPeriod;
                EditSelectedNotes(partId, n => n.Vibrato.Period == value ? n : n with { Vibrato = n.Vibrato with { Period = value } });
            } else if (tag == "VibratoDepth") {
                float value = obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 5 && f <= 200
                    ? f
                    : NotePresets.Default.DefaultVibrato.VibratoDepth;
                EditSelectedNotes(partId, n => n.Vibrato.Depth == value ? n : n with { Vibrato = n.Vibrato with { Depth = value } });
            } else if (tag == "VibratoIn") {
                float value = obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 0 && f <= 100
                    ? f
                    : NotePresets.Default.DefaultVibrato.VibratoIn;
                EditSelectedNotes(partId, n => {
                    float nextOut = Math.Min(n.Vibrato.Out, 100f - value);
                    return n.Vibrato.In == value && n.Vibrato.Out == nextOut
                        ? n
                        : n with { Vibrato = n.Vibrato with { In = value, Out = nextOut } };
                });
            } else if (tag == "VibratoOut") {
                float value = obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 0 && f <= 100
                    ? f
                    : NotePresets.Default.DefaultVibrato.VibratoOut;
                EditSelectedNotes(partId, n => {
                    float nextIn = Math.Min(n.Vibrato.In, 100f - value);
                    return n.Vibrato.Out == value && n.Vibrato.In == nextIn
                        ? n
                        : n with { Vibrato = n.Vibrato with { In = nextIn, Out = value } };
                });
            } else if (tag == "VibratoShift") {
                float value = obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 0 && f <= 100
                    ? f
                    : NotePresets.Default.DefaultVibrato.VibratoShift;
                EditSelectedNotes(partId, n => n.Vibrato.Shift == value ? n : n with { Vibrato = n.Vibrato with { Shift = value } });
            } else if (tag == "VibratoDrift") {
                float value = obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= -100 && f <= 100
                    ? f
                    : NotePresets.Default.DefaultVibrato.VibratoDrift;
                EditSelectedNotes(partId, n => n.Vibrato.Drift == value ? n : n with { Vibrato = n.Vibrato with { Drift = value } });
            } else if (tag == "VibratoVolLink") {
                float value = obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= -100 && f <= 100
                    ? f
                    : NotePresets.Default.DefaultVibrato.VibratoVolLink;
                EditSelectedNotes(partId, n => n.Vibrato.VolLink == value ? n : n with { Vibrato = n.Vibrato with { VolLink = value } });
            }
        }

        public void SetVibratoEnable() {
            if (PartId is not Guid partId || selectedNoteIds.Count == 0) {
                return;
            }
            var selected = ResolveSelectedNotes();
            if (selected.Count == 0) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.vibrato.edit");
            bool enable = VibratoEnable;
            Guid firstId = selected[0].Id;
            bool autoToggle = AutoVibratoToggle;
            float autoLen = AutoVibratoNoteLength;
            float defaultLen = NotePresets.Default.DefaultVibrato.VibratoLength;

            EditSelectedNotes(partId, n => {
                float nextLen;
                if (enable) {
                    nextLen = 0;
                } else if (n.Id != firstId && autoToggle && n.Duration < autoLen) {
                    nextLen = 0;
                } else {
                    nextLen = defaultLen;
                }
                return n.Vibrato.Length == nextLen ? n : n with { Vibrato = n.Vibrato with { Length = nextLen } };
            });
            DocManager.Inst.EndUndoGroup();
        }

        public void SetNumericalExpressionsChanges(string abbr, float? value) {
            if (AllowNoteEdit && PartId is Guid partId && selectedNoteIds.Count > 0 &&
                DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                if (DocManager.Inst.ProjectDoc.TryGetTrackExpression(partDoc.TrackNo, abbr, out var descriptor) &&
                    descriptor.CustomDefaultValue == value) {
                    value = null;
                }
                DocManager.Inst.ExecuteCmd(new SetNotesSameExpressionCommand(partId, selectedNoteIds, abbr, value));
            }
        }

        public void SetOptionalExpressionsChanges(string abbr, int? value) {
            if (!NoteLoading && PartId is Guid partId && selectedNoteIds.Count > 0 &&
                DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                if (DocManager.Inst.ProjectDoc.TryGetTrackExpression(partDoc.TrackNo, abbr, out var descriptor) &&
                    descriptor.DefaultValue == value) {
                    value = null;
                }
                DocManager.Inst.StartUndoGroup("command.exp.edit");
                DocManager.Inst.ExecuteCmd(new SetNotesSameExpressionCommand(partId, selectedNoteIds, abbr, value));
                DocManager.Inst.EndUndoGroup();
            }
        }

        // presets
        public static PitchDoc CreatePitchDocFromPreset(NotePresets.PortamentoPreset preset) {
            var builder = ImmutableArray.CreateBuilder<PitchPointDoc>();
            if (preset.PitchPoints.Count >= 2) {
                foreach (var point in preset.PitchPoints) {
                    builder.Add(new PitchPointDoc(point.X, point.Y, point.shape));
                }
            } else {
                var shape = NotePresets.Default.DefaultPitchShape;
                builder.Add(new PitchPointDoc(preset.PortamentoStart, 0, shape));
                builder.Add(new PitchPointDoc(preset.PortamentoStart + preset.PortamentoLength, 0, shape));
            }
            return new PitchDoc(builder.ToImmutable(), SnapFirst: true);
        }

        public static UPitch CreatePitchFromPreset(NotePresets.PortamentoPreset preset) {
            var pitch = new UPitch();
            if (preset.PitchPoints.Count >= 2) {
                foreach (var point in preset.PitchPoints) {
                    pitch.AddPoint(point.Clone());
                }
            } else {
                var shape = NotePresets.Default.DefaultPitchShape;
                pitch.AddPoint(new PitchPoint(preset.PortamentoStart, 0, shape));
                pitch.AddPoint(new PitchPoint(preset.PortamentoStart + preset.PortamentoLength, 0, shape));
            }
            return pitch;
        }

        public void SavePortamentoPreset(string name) {
            if (string.IsNullOrEmpty(name)) {
                return;
            }
            var note = ResolveSelectedNotes().FirstOrDefault();
            if (note != null && note.Pitch.Data.Length > 2) {
                NotePresets.Default.PortamentoPresets.Add(new NotePresets.PortamentoPreset(
                    name,
                    note.Pitch.Data.Select(p => new PitchPoint(p.X, p.Y, p.Shape)).ToList()));
            } else {
                NotePresets.Default.PortamentoPresets.Add(new NotePresets.PortamentoPreset(name, (int)PortamentoLength, (int)PortamentoStart));
            }
            NotePresets.Save();
            PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
        }
        public void RemoveAppliedPortamentoPreset() {
            if (appliedPortamentoPreset == null) {
                return;
            }
            NotePresets.Default.PortamentoPresets.Remove(appliedPortamentoPreset);
            NotePresets.Save();
            PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
        }
        public void SaveVibratoPreset(string name) {
            if (string.IsNullOrEmpty(name)) {
                return;
            }
            NotePresets.Default.VibratoPresets.Add(new NotePresets.VibratoPreset(name, VibratoLength, VibratoPeriod, VibratoDepth, VibratoIn, VibratoOut, VibratoShift, VibratoDrift, VibratoVolLink));
            NotePresets.Save();
            VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);
        }
        public void RemoveAppliedVibratoPreset() {
            if (appliedVibratoPreset == null) {
                return;
            }
            NotePresets.Default.VibratoPresets.Remove(appliedVibratoPreset);
            NotePresets.Save();
            VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);
        }
    }

    public partial class NotePropertyExpViewModel : ViewModelBase {
        public string Name { get; set; }
        public bool IsNumerical { get; set; } = false;
        public bool IsOptions { get; set; } = false;
        public float Min { get; set; }
        public float Max { get; set; }
        public ObservableCollection<string> Options { get; set; } = new ObservableCollection<string>();
        public string abbr;
        public float defaultValue;

        [Reactive] public partial bool IsNoteSelected { get; set; } = false;
        [Reactive] public partial float Value { get; set; }
        [Reactive] public partial int SelectedOption { get; set; }
        [Reactive] public partial bool DropDownOpen { get; set; }
        [Reactive] public partial bool HasValue { get; set; } = false;
        [Reactive] public partial FontWeight NameFontWeight { get; set; }

        private NotePropertiesViewModel parentViewmodel;

        public NotePropertyExpViewModel(ExpressionDescriptorDoc descriptor, NotePropertiesViewModel parent) {
            Name = descriptor.Name;
            defaultValue = descriptor.CustomDefaultValue;
            abbr = descriptor.Abbr;
            if (descriptor.Type == UExpressionType.Numerical) {
                IsNumerical = true;
                Max = descriptor.Max;
                Min = descriptor.Min;
                Value = defaultValue;
            } else if (descriptor.Type == UExpressionType.Options) {
                IsOptions = true;
                foreach (var opt in descriptor.Options) {
                    Options.Add(opt);
                }
                SelectedOption = (int)defaultValue;
            }

            parentViewmodel = parent;

            if (IsOptions) {
                SubscribeExtensions.Subscribe(this.WhenAnyValue(vm => vm.SelectedOption), value => {
                    if (value >= 0 && DropDownOpen) {
                        parentViewmodel.SetOptionalExpressionsChanges(abbr, value);
                    }
                });
            }

            SubscribeExtensions.Subscribe(this.WhenAnyValue(vm => vm.HasValue), value => {
                if (value) {
                    NameFontWeight = FontWeight.Bold;
                } else {
                    NameFontWeight = FontWeight.Normal;
                }
            });
        }

        public void SetNumericalExpressions(object? obj) {
            float? value = null;
            if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f))) {
                if (f < Min && f > Max) {
                    return;
                }
                value = f;
            }
            parentViewmodel.SetNumericalExpressionsChanges(abbr, value);
            this.RaisePropertyChanged(nameof(Value));
        }

        public override string ToString() {
            return Name;
        }
    }
}

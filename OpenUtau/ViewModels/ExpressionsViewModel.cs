using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using DynamicData;
using DynamicData.Binding;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.Primitives;
using static ReactiveUI.Primitives.SubscribeExtensions;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class ExpressionBuilder : ReactiveObject {
        [Reactive] public partial string Name { get; set; }
        [Reactive] public partial string Abbr { get; set; }
        [Reactive] public partial int ExpressionType { get; set; }
        [Reactive] public partial float Min { get; set; }
        [Reactive] public partial float Max { get; set; }
        [Reactive] public partial float DefaultValue { get; set; }
        [Reactive] public partial float CustomeDefaultValue { get; set; }
        [Reactive] public partial bool IsFlag { get; set; }
        [Reactive] public partial string Flag { get; set; }
        [Reactive] public partial string OptionValues { get; set; }
        [Reactive] public partial bool SkipOutputIfDefault { get; set; } = false;

        public bool IsCustom => isCustom.Value;
        public bool IsRemovable => isRemovable.Value;
        public bool IsNumerical => isNumerical.Value;
        public bool IsCurve => isCurve.Value;
        public bool IsOptions => isOptions.Value;

        private ObservableAsPropertyHelper<bool> isCustom;
        private ObservableAsPropertyHelper<bool> isRemovable;
        private ObservableAsPropertyHelper<bool> isNumerical;
        private ObservableAsPropertyHelper<bool> isCurve;
        private ObservableAsPropertyHelper<bool> isOptions;

        public ExpressionBuilder(Core.Doc.ExpressionDescriptorDoc descriptor)
            : this(descriptor.Name, descriptor.Abbr, descriptor.Min, descriptor.Max, descriptor.IsFlag, descriptor.Flag ?? string.Empty,
                  descriptor.Options.IsDefaultOrEmpty ? string.Empty : string.Join(',', descriptor.Options)) {
            ExpressionType = (int)descriptor.Type;
            DefaultValue = descriptor.DefaultValue;
            CustomeDefaultValue = descriptor.CustomDefaultValue;
            SkipOutputIfDefault = descriptor.SkipOutputIfDefault;
        }

        public ExpressionBuilder()
            : this("new expression", string.Empty, 0, 100, false, string.Empty, string.Empty) {
        }

        public ExpressionBuilder(string name, string abbr, float min, float max, bool isFlag, string flag, string optionValues) {
            Name = name;
            Abbr = abbr;
            Min = min;
            Max = max;
            IsFlag = isFlag;
            Flag = flag;
            OptionValues = optionValues;

            this.WhenAnyValue(x => x.Abbr)
                .Select(abbr => !Core.Format.Ustx.required.Contains(abbr))
                .ToProperty(this, x => x.IsCustom, out isCustom);
            this.WhenAnyValue(x => x.Abbr)
                .Select(abbr => !Core.Format.Ustx.required.Contains(abbr) || ExpressionsViewModel.isTrackOverride)
                .ToProperty(this, x => x.IsRemovable, out isRemovable);
            this.WhenAnyValue(x => x.ExpressionType )
                .Select(type => type == 0 || type == 4) // Numerical or MorphingCurve
                .ToProperty(this, x => x.IsNumerical, out isNumerical);
            this.WhenAnyValue(x => x.ExpressionType)
                .Select(type => type == 1) // Options
                .ToProperty(this, x => x.IsOptions, out isOptions);
            this.WhenAnyValue(x => x.ExpressionType)
                .Select(type => type == 2) // Curve
                .ToProperty(this, x => x.IsCurve, out isCurve);
        }

        public string[]? Validate() {
            if (string.IsNullOrWhiteSpace(Name)) {
                return new string[] { "Name must be set.", "<translate:errors.expression.name>" };
            }
            if (string.IsNullOrWhiteSpace(Abbr)) {
                return new string[] { "Abbreviation must be set.", "<translate:errors.expression.abbrset>" };
            }
            if ((ExpressionType is (int)UExpressionType.Curve or (int)UExpressionType.MaskedCurve) && Min >= Max) {
                return new string[] { "Min must be smaller than max.", $"<translate:errors.expression.min>: {Name}" };
            }
            if (ExpressionType == 0 || ExpressionType == 4) { // Numerical or MorphingCurve
                if (Abbr.Trim().Length < 1 || Abbr.Trim().Length > 4) {
                    return new string[] { "Abbreviation must be between 1 and 4 characters long.", $"<translate:errors.expression.abbrlong>: {Name}" };
                }
                if (Min >= Max) {
                    return new string[] { "Min must be smaller than max.", $"<translate:errors.expression.min>: {Name}" };
                }
                if (DefaultValue < Min || DefaultValue > Max) {
                    return new string[] { "Default value must be between min and max.", $"<translate:errors.expression.default>: {Name}" };
                }
                if (CustomeDefaultValue < Min || CustomeDefaultValue > Max) {
                    return new string[] { "Project/Track default value must be between min and max.", $"<translate:errors.expression.customDefault>: {Name}" };
                }
            }
            return null;
        }

        public Core.Doc.ExpressionDescriptorDoc BuildDoc() {
            string name = Name.Trim();
            string abbr = Abbr.Trim().ToLower();
            switch ((UExpressionType)ExpressionType) {
                case UExpressionType.Numerical:
                    return new Core.Doc.ExpressionDescriptorDoc(
                        Name: name,
                        Abbr: abbr,
                        Type: UExpressionType.Numerical,
                        Min: Min,
                        Max: Max,
                        DefaultValue: DefaultValue,
                        CustomDefaultValue: Math.Clamp(CustomeDefaultValue, Min, Max),
                        IsFlag: !string.IsNullOrEmpty(Flag),
                        Flag: Flag ?? string.Empty,
                        Options: System.Collections.Immutable.ImmutableArray<string>.Empty,
                        SkipOutputIfDefault: SkipOutputIfDefault);
                case UExpressionType.Options: {
                    var options = System.Collections.Immutable.ImmutableArray.Create(OptionValues.Split(','));
                    float max = Math.Max(0, options.Length - 1);
                    return new Core.Doc.ExpressionDescriptorDoc(
                        Name: name,
                        Abbr: abbr,
                        Type: UExpressionType.Options,
                        Min: 0,
                        Max: max,
                        DefaultValue: 0,
                        CustomDefaultValue: 0,
                        IsFlag: IsFlag,
                        Flag: string.Empty,
                        Options: options,
                        SkipOutputIfDefault: false);
                }
                case UExpressionType.Curve:
                    return new Core.Doc.ExpressionDescriptorDoc(
                        Name: name,
                        Abbr: abbr,
                        Type: UExpressionType.Curve,
                        Min: Min,
                        Max: Max,
                        DefaultValue: DefaultValue,
                        CustomDefaultValue: DefaultValue,
                        IsFlag: false,
                        Flag: string.Empty,
                        Options: System.Collections.Immutable.ImmutableArray<string>.Empty,
                        SkipOutputIfDefault: false);
                case UExpressionType.MaskedCurve:
                    // No default: a masked curve has no value where none is set. Min and max scale its lane.
                    return new Core.Doc.ExpressionDescriptorDoc(
                        Name: name,
                        Abbr: abbr,
                        Type: UExpressionType.MaskedCurve,
                        Min: Min,
                        Max: Max,
                        DefaultValue: Min,
                        CustomDefaultValue: Min,
                        IsFlag: false,
                        Flag: string.Empty,
                        Options: System.Collections.Immutable.ImmutableArray<string>.Empty,
                        SkipOutputIfDefault: false);
                case UExpressionType.MorphingCurve:
                    return new Core.Doc.ExpressionDescriptorDoc(
                        Name: name,
                        Abbr: abbr,
                        Type: UExpressionType.MorphingCurve,
                        Min: Min,
                        Max: Max,
                        DefaultValue: DefaultValue,
                        CustomDefaultValue: Math.Clamp(CustomeDefaultValue, Min, Max),
                        IsFlag: !string.IsNullOrEmpty(Flag),
                        Flag: Flag ?? string.Empty,
                        Options: System.Collections.Immutable.ImmutableArray<string>.Empty,
                        SkipOutputIfDefault: SkipOutputIfDefault);
            }
            throw new Exception("Unexpected expression type");
        }

        public override string ToString() => Name;
    }

    public partial class ExpressionsViewModel : ViewModelBase {
        [Reactive] public partial string WindowTitle { get; set; } = "Expressions";
        [Reactive] public partial bool IsTrackOverride { get; set; }
        /// <summary>The window's page: <see cref="ProjectPage"/>, <see cref="TrackPage"/> or <see cref="GraphsPage"/>.</summary>
        [Reactive] public partial int Page { get; set; }
        public bool IsGraphsPage => Page == GraphsPage;
        public const int ProjectPage = 0;
        public const int TrackPage = 1;
        public const int GraphsPage = 2;
        [Reactive] public partial string CustomDefaultLabel { get; set; } = ThemeManager.GetString("exps.projectdefault");

        public ReadOnlyObservableCollection<ExpressionBuilder> Expressions => expressions;
        public ExpressionBuilder? Expression {
            get => expression;
            set {
                this.RaiseAndSetIfChanged(ref expression, value);
                this.RaisePropertyChanged(nameof(IsSelected));
            }
        }
        public ObservableCollection<ExpressionBuilder>? SelectExpressions => selectexpressions;
        public bool IsSwitchVisible { get; } = false;
        public static bool isTrackOverride = false;
        public bool IsSelected => expression != null;

        public IReadOnlyList<MenuItemViewModel>? AddMenuItems { get; set; }
        public ReactiveCommand<ExpressionBuilder, RxVoid> AddItemCommand { get; }

        private ReadOnlyObservableCollection<ExpressionBuilder> expressions;
        private ExpressionBuilder? expression;
        private ObservableCollection<ExpressionBuilder>? selectexpressions;
        private ObservableCollectionExtended<ExpressionBuilder> expressionsSourceProject;
        private ObservableCollectionExtended<ExpressionBuilder> expressionsSourceTrack;
        private readonly Guid? trackId;

        /// <param name="page">The page to show; by default a track's expressions, or the project's without a track.</param>
        public ExpressionsViewModel(Guid? trackId = null, int? page = null) {
            selectexpressions = new ObservableCollection<ExpressionBuilder>();
            expressionsSourceProject = new ObservableCollectionExtended<ExpressionBuilder>();
            var doc = DocManager.Inst.ProjectDoc;
            expressionsSourceProject.AddRange(doc.Expressions.Select(pair => new ExpressionBuilder(pair.Value)));
            expressionsSourceTrack = new ObservableCollectionExtended<ExpressionBuilder>();
            if (trackId is Guid tid && doc.TryGetTrack(tid, out var trackDoc)) {
                IsSwitchVisible = true;
                this.trackId = tid;
                expressionsSourceTrack.AddRange(trackDoc.TrackExpressions.Select(d => new ExpressionBuilder(d)));
            }
            expressionsSourceProject.ToObservableChangeSet()
                .Bind(out expressions)
                .Subscribe();
            Page = page == TrackPage && this.trackId == null ? ProjectPage : page ?? (this.trackId != null ? TrackPage : ProjectPage);
            // The expression pages share one editor, showing the project's or the track's expressions.
            this.WhenAnyValue(x => x.Page).Subscribe(p => {
                this.RaisePropertyChanged(nameof(IsGraphsPage));
                if (p != GraphsPage) {
                    IsTrackOverride = p == TrackPage;
                    SetExpressionsList();
                }
            });
            AddItemCommand = ReactiveCommand.Create<ExpressionBuilder>(exp => {
                var newExpression = new ExpressionBuilder(exp.BuildDoc());
                expressionsSourceTrack.Add(newExpression);
                Expression = newExpression;
            });
        }

        private void SetExpressionsList() {
            selectexpressions?.Clear();
            isTrackOverride = IsTrackOverride;
            if (IsTrackOverride) { // Track
                if (trackId is Guid tid && DocManager.Inst.ProjectDoc.TryGetTrack(tid, out var td)) {
                    WindowTitle = $"{ThemeManager.GetString("exps.track")}: {td.TrackName}";
                    CustomDefaultLabel = ThemeManager.GetString("exps.trackdefault");
                    expressionsSourceTrack.ToObservableChangeSet()
                        .Bind(out expressions)
                        .Subscribe();
                }
            } else { // Project
                if (IsSwitchVisible) {
                    WindowTitle = ThemeManager.GetString("exps.project");
                } else {
                    WindowTitle = ThemeManager.GetString("exps.caption");
                }
                CustomDefaultLabel = ThemeManager.GetString("exps.projectdefault");
                expressionsSourceProject.ToObservableChangeSet()
                    .Bind(out expressions)
                    .Subscribe();
            }
            this.RaisePropertyChanged(nameof(Expressions));
            if (Expressions.Count > 0) {
                Expression = Expressions[0];
            }
        }

        public void Apply() {
            var invalid = expressionsSourceProject.FirstOrDefault(builder => builder.Validate() != null);
            if (invalid != null) {
                Expression = invalid;
                string[] validate = invalid.Validate()!;
                throw new MessageCustomizableException(validate[0], validate[1], new ArgumentException(validate[0]), false);
            }
            var abbrs = expressionsSourceProject.GroupBy(builder => builder.Abbr).Where(g => g.Count() > 1).Select(g => g.Key);
            if (abbrs.Count() > 0) {
                throw new MessageCustomizableException("", $"<translate:errors.expression.abbrunique>: {string.Join(", ", abbrs)}", new ArgumentException($"Abbreviations must be unique: {string.Join(", ", abbrs)}"), false);
            }
            var flags = expressionsSourceProject.Where(builder => !string.IsNullOrEmpty(builder.Flag)).GroupBy(builder => builder.Flag).Where(g => g.Count() > 1).Select(g => g.Key);
            if (flags.Count() > 0) {
                throw new MessageCustomizableException("", $"<translate:errors.expression.flagunique>: {string.Join(", ", flags)}", new ArgumentException($"Flags must be unique: {string.Join(", ", flags)}"), false);
            }

            if (trackId is Guid tid) {
                invalid = expressionsSourceTrack.FirstOrDefault(builder => builder.Validate() != null);
                if (invalid != null) {
                    Expression = invalid;
                    string[] validate = invalid.Validate()!;
                    throw new MessageCustomizableException(validate[0], validate[1], new ArgumentException(validate[0]), false);
                }
                abbrs = expressionsSourceTrack.GroupBy(builder => builder.Abbr).Where(g => g.Count() > 1).Select(g => g.Key);
                if (abbrs.Count() > 0) {
                    throw new MessageCustomizableException("", $"<translate:errors.expression.abbrunique>: {string.Join(", ", abbrs)}", new ArgumentException($"Abbreviations must be unique: {string.Join(", ", abbrs)}"), false);
                }
                flags = expressionsSourceTrack.Where(builder => !string.IsNullOrEmpty(builder.Flag)).GroupBy(builder => builder.Flag).Where(g => g.Count() > 1).Select(g => g.Key);
                if (flags.Count() > 0) {
                    throw new MessageCustomizableException("", $"<translate:errors.expression.flagunique>: {string.Join(", ", flags)}", new ArgumentException($"Flags must be unique: {string.Join(", ", flags)}"), false);
                }
                DocManager.Inst.StartUndoGroup("command.track.exp");
                DocManager.Inst.ExecuteCmd(new ConfigureExpressionsCommand(
                    expressionsSourceProject.Select(builder => builder.BuildDoc()).ToArray(),
                    tid,
                    expressionsSourceTrack.Select(builder => builder.BuildDoc()).ToArray()));
                DocManager.Inst.EndUndoGroup();
                return;
            }
            DocManager.Inst.StartUndoGroup("command.project.exp");
            DocManager.Inst.ExecuteCmd(new ConfigureExpressionsCommand(expressionsSourceProject.Select(builder => builder.BuildDoc()).ToArray()));
            DocManager.Inst.EndUndoGroup();
        }

        public void Add() {
            if (!IsTrackOverride) {
                var newExpression = new ExpressionBuilder();
                expressionsSourceProject.Add(newExpression);
                Expression = newExpression;
            } else {
                var items = new List<MenuItemViewModel>();
                items.AddRange(expressionsSourceProject
                    .Where(exp => !expressionsSourceTrack.Any(e => e.Abbr == exp.Abbr))
                    .Select(exp => new SingerMenuItemViewModel() {
                        Header = $"{exp.Name}: {exp.Abbr}",
                        Command = AddItemCommand,
                        CommandParameter = exp,
                    }));
                items.Add(new SingerMenuItemViewModel() {
                    Header = "new expression",
                    Command = AddItemCommand,
                    CommandParameter = new ExpressionBuilder(),
                });
                AddMenuItems = items;
                this.RaisePropertyChanged(nameof(AddMenuItems));
            }
        }

        public void Remove() {
            if (SelectExpressions != null) {
                var selectedItems = SelectExpressions.ToList();
                foreach (var expression in selectedItems) {
                    if (expression.IsRemovable) {
                        if (IsTrackOverride) {
                            expressionsSourceTrack.Remove(expression);
                        } else {
                            expressionsSourceProject.Remove(expression);
                        }
                    }
                }
            } else if (Expression != null) {
                if (IsTrackOverride) {
                    expressionsSourceTrack.Remove(Expression);
                } else {
                    expressionsSourceProject.Remove(Expression);
                }
            }
        }

        public void GetSuggestions() {
            // User-editable external resampler flags take priority, while the built-in Worldline resampler is processed last.
            var tracks = DocManager.Inst.ProjectDoc.Tracks
                .Select(track => {
                    var renderer = Core.Render.Renderers.ResolveRenderer(track);
                    string? resampler = renderer is Classic.ClassicRenderer
                        ? Core.Render.Renderers.ResolveClassicTools(track.RendererSettings).resampler
                        : track.RendererSettings.Resampler;
                    return (track, renderer, resampler);
                })
                .Where(t => t.renderer != null)
                .OrderBy(t => t.resampler == "worldline" ? 1 : 0)
                .ToList();
            foreach (var (track, renderer, resampler) in tracks) {
                var singer = !string.IsNullOrEmpty(track.SingerId) ? SingerManager.Inst.GetSinger(track.SingerId) : null;
                var settings = new URenderSettings {
                    renderer = track.RendererSettings.Renderer ?? string.Empty,
                    resampler = resampler ?? string.Empty,
                    wavtool = track.RendererSettings.Wavtool ?? string.Empty,
                    Renderer = renderer,
                };
                if (!string.IsNullOrEmpty(resampler)) {
                    settings.Resampler = Classic.ToolsManager.Inst.GetResampler(resampler);
                }
                var suggestions = renderer!.GetSuggestedExpressions(singer!, settings);
                if (suggestions == null) {
                    continue;
                }
                foreach (var suggestion in suggestions) {
                    // Skip when the abbreviation, or a non-empty flag, is already taken.
                    if (!expressionsSourceProject.Any(builder => builder.Abbr == suggestion.Abbr
                        || (!string.IsNullOrEmpty(suggestion.Flag) && builder.Flag == suggestion.Flag))) {
                        expressionsSourceProject.Add(new ExpressionBuilder(suggestion));
                    }
                }
            }
        }
    }
}

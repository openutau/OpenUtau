using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Core;
using ReactiveUI.SourceGenerators;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace OpenUtau.App.ViewModels {
    public partial class PackageRowViewModel : ViewModelBase {
        public RegistrySoftware? Software { get; }
        public string Id { get; }
        public string Name { get; }
        public string Developer { get; }
        public string Version { get; }
        /// <summary>Name of the plugin source that listed this package.</summary>
        public string Source { get; }
        [Reactive] public partial bool IsInstalled { get; set; }
        [Reactive] public partial string InstalledVersion { get; set; } = string.Empty;

        public bool HasRegistry => Software != null;
        public bool IsUpToDate => IsInstalled && HasRegistry && !string.IsNullOrEmpty(InstalledVersion) && InstalledVersion == Version;
        public bool CanInstallOrUpdate => HasRegistry && (!IsInstalled || !IsUpToDate);
        public string PrimaryActionLabel => !HasRegistry ? ThemeManager.GetString("packages.install") : (!IsInstalled ? ThemeManager.GetString("packages.install") : (IsUpToDate ? ThemeManager.GetString("packages.install") : ThemeManager.GetString("packages.update")));
        public bool CanUninstall => IsInstalled;
        public string InstalledDisplay => IsInstalled ? (string.IsNullOrEmpty(InstalledVersion) ? ThemeManager.GetString("packages.unknownversion") : InstalledVersion) : string.Empty;

        public PackageRowViewModel(PluginCatalogEntry entry) {
            Software = entry.Software;
            Id = entry.Software.id;
            Name = entry.Software.LocalizedName();
            Developer = (entry.Software.developers != null && entry.Software.developers.Length > 0) ? string.Join(", ", entry.Software.developers) : string.Empty;
            Version = entry.LatestVersion;
            Source = entry.SourceName;

            SubscribeExtensions.Subscribe(this.WhenAnyValue(x => x.IsInstalled, x => x.InstalledVersion), _ => {
                    this.RaisePropertyChanged(nameof(IsUpToDate));
                    this.RaisePropertyChanged(nameof(CanInstallOrUpdate));
                    this.RaisePropertyChanged(nameof(PrimaryActionLabel));
                    this.RaisePropertyChanged(nameof(CanUninstall));
                    this.RaisePropertyChanged(nameof(InstalledDisplay));
                });
        }

        public PackageRowViewModel(string id, string name, string developer, string version) {
            Software = null;
            Id = id;
            Name = name;
            Developer = developer;
            Version = version;
            Source = string.Empty;
            IsInstalled = false;
        }

        public void SetInstalled(OudepMetadata info) {
            IsInstalled = true;
            InstalledVersion = info.version ?? string.Empty;
            this.RaisePropertyChanged(nameof(IsUpToDate));
            this.RaisePropertyChanged(nameof(CanInstallOrUpdate));
            this.RaisePropertyChanged(nameof(PrimaryActionLabel));
            this.RaisePropertyChanged(nameof(CanUninstall));
            this.RaisePropertyChanged(nameof(InstalledDisplay));
        }
    }

    /// <summary>
    /// One row of the source list: the configured URL, its enabled flag, and the result of
    /// the last fetch.
    /// </summary>
    public partial class PluginSourceViewModel : ViewModelBase {
        public PluginSourceConfig Config { get; }
        public string Url => Config.url;
        public string Name => string.IsNullOrWhiteSpace(Config.name)
            ? PluginSourceUrls.HostOf(Config.url)
            : Config.name;
        public string Display => Name == Url ? Url : $"{Name} — {Url}";
        public bool CanRemove { get; }
        public ReactiveCommand<RxVoid, RxVoid> RemoveCommand { get; }

        [Reactive] public partial bool Enabled { get; set; }
        [Reactive] public partial string Status { get; set; } = string.Empty;

        public PluginSourceViewModel(
            PluginSourceConfig config,
            Action<PluginSourceViewModel>? onToggled = null,
            Action<PluginSourceViewModel>? onRemove = null) {
            Config = config;
            CanRemove = !PluginSourceUrls.IsOfficial(config.url);
            Enabled = config.enabled;
            SubscribeExtensions.Subscribe(this.WhenAnyValue(x => x.Enabled), enabled => {
                    if (enabled == Config.enabled) return;
                    Config.enabled = enabled;
                    onToggled?.Invoke(this);
                });
            RemoveCommand = ReactiveCommand.Create(() => onRemove?.Invoke(this), this.WhenAnyValue(x => x.CanRemove));
        }
    }

    public partial class PackageManagerViewModel : ViewModelBase {
        public ObservableCollection<PackageRowViewModel> Available { get; } = new ObservableCollection<PackageRowViewModel>();
        public ObservableCollection<PluginSourceViewModel> Sources { get; } = new ObservableCollection<PluginSourceViewModel>();
        [Reactive] public partial string Status { get; set; } = string.Empty;
        [Reactive] public partial string NewSourceUrl { get; set; } = string.Empty;
        public ReactiveCommand<RxVoid, RxVoid> RefreshCommand { get; }
        public ReactiveCommand<RxVoid, RxVoid> AddSourceCommand { get; }
        public ReactiveCommand<PackageRowViewModel, RxVoid> InstallCommand { get; }
        public ReactiveCommand<PackageRowViewModel, RxVoid> UninstallCommand { get; }

        public PackageManagerViewModel() {
            RefreshCommand = ReactiveCommand.CreateFromTask(RefreshAsync);
            AddSourceCommand = ReactiveCommand.CreateFromTask(AddSourceAsync);
            InstallCommand = ReactiveCommand.CreateFromTask<PackageRowViewModel>(InstallAsync);
            UninstallCommand = ReactiveCommand.CreateFromTask<PackageRowViewModel>(UninstallAsync);
            ReloadSources();
            _ = RefreshAsync();
        }

        void ReloadSources() {
            Sources.Clear();
            foreach (var config in PackageManager.Inst.GetSources()) {
                Sources.Add(new PluginSourceViewModel(config, OnSourceToggled, OnSourceRemove));
            }
        }

        void OnSourceToggled(PluginSourceViewModel source) {
            PackageManager.Inst.SetSourceEnabled(source.Url, source.Enabled);
            _ = RefreshAsync();
        }

        void OnSourceRemove(PluginSourceViewModel source) {
            PackageManager.Inst.RemoveSource(source.Url);
            ReloadSources();
            _ = RefreshAsync();
        }

        public async Task AddSourceAsync() {
            var input = NewSourceUrl;
            if (string.IsNullOrWhiteSpace(input)) return;
            if (!PluginSourceUrls.TryNormalizeUserInput(input, out var url, out _)) {
                Status = string.Format(ThemeManager.GetString("packages.sources.invalid"), input);
                return;
            }
            NewSourceUrl = string.Empty;
            PackageManager.Inst.AddSource(url);
            ReloadSources();
            await RefreshAsync();
        }

        public async Task RefreshAsync() {
            try {
                Status = ThemeManager.GetString("packages.status.fetching");
                var catalog = await PackageManager.Inst.FetchCatalogAsync();
                Status = ThemeManager.GetString("packages.status.listinginstalled");
                var installed = await PackageManager.Inst.GetInstalledAsync();

                ApplySourceStatus(catalog);
                var installedById = installed.ToDictionary(i => i.id, i => i);

                var rows = new List<PackageRowViewModel>();

                foreach (var entry in catalog.Entries) {
                    var row = new PackageRowViewModel(entry);
                    if (installedById.TryGetValue(row.Id, out var info)) {
                        row.SetInstalled(info);
                        installedById.Remove(row.Id);
                    }
                    rows.Add(row);
                }

                foreach (var info in installedById.Values) {
                    var id = info.id;
                    var row = new PackageRowViewModel(id, id, string.Empty, string.Empty);
                    row.SetInstalled(info);
                    rows.Add(row);
                }

                var ordered = rows.OrderByDescending(r => r.IsInstalled).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();

                Available.Clear();
                foreach (var r in ordered) Available.Add(r);

                Status = catalog.Failures.Count == 0
                    ? ThemeManager.GetString("packages.status.ready")
                    : string.Format(ThemeManager.GetString("packages.status.partial"), catalog.Failures.Count);
            } catch (Exception e) {
                Status = ThemeManager.GetString("packages.status.error");
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        /// <summary>
        /// Writes the per-source result of the last fetch next to each source row.
        /// </summary>
        void ApplySourceStatus(PluginCatalog catalog) {
            foreach (var source in Sources) {
                var failure = catalog.Failures.FirstOrDefault(f =>
                    string.Equals(PluginSourceUrls.Normalize(f.Url), PluginSourceUrls.Normalize(source.Url), StringComparison.OrdinalIgnoreCase));
                if (failure != null) {
                    source.Status = string.Format(ThemeManager.GetString("packages.sources.failed"), failure.Error);
                    continue;
                }
                if (!source.Enabled) {
                    source.Status = ThemeManager.GetString("packages.sources.disabled");
                    continue;
                }
                var count = catalog.Entries.Count(e =>
                    string.Equals(PluginSourceUrls.Normalize(e.SourceUrl), PluginSourceUrls.Normalize(source.Url), StringComparison.OrdinalIgnoreCase));
                source.Status = string.Format(ThemeManager.GetString("packages.sources.count"), count);
            }
        }

        public async Task InstallAsync(PackageRowViewModel row) {
            try {
                if (row.Software == null) {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(new InvalidOperationException("No registry entry to install.")));
                    return;
                }
                if (row.IsUpToDate) return;
                var installingTemplate = ThemeManager.GetString("packages.status.installing");
                var baseStatus = string.Format(installingTemplate, row.Id);
                Status = baseStatus;
                var progress = new Progress<int>(p => {
                    Status = $"{baseStatus} ({p}%)";
                });
                await PackageManager.Inst.InstallAsync(row.Software, progress);
                await RefreshAsync();
                Status = ThemeManager.GetString("packages.status.installfinished");
            } catch (Exception e) {
                Status = ThemeManager.GetString("packages.status.installfailed");
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        public async Task UninstallAsync(PackageRowViewModel row) {
            try {
                if (!row.IsInstalled) {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(new InvalidOperationException("Package is not installed.")));
                    return;
                }
                Status = string.Format(ThemeManager.GetString("packages.status.uninstalling"), row.Id);
                await PackageManager.Inst.UninstallAsync(row.Id);
                await RefreshAsync();
                Status = ThemeManager.GetString("packages.status.uninstallfinished");
            } catch (Exception e) {
                Status = ThemeManager.GetString("packages.status.uninstallfailed");
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }
    }
}

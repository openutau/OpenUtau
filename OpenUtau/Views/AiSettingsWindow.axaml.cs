using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core.Ai;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    /// <summary>
    /// AI settings: which providers exist, where they point, and which local model fits this
    /// machine. Downloads are delegated to Ollama instead of an in app downloader, because
    /// Ollama already resolves, resumes and verifies the same tags on all three platforms.
    /// </summary>
    public partial class AiSettingsWindow : Window {
        AiProviderConfig? selected;
        readonly AiHardware hardware = AiHardware.Probe();

        public AiSettingsWindow() {
            InitializeComponent();
            ProviderBox.ItemsSource = AiClient.Inst.Providers;
            ProviderBox.SelectedIndex = 0;

            var recommended = hardware.Recommend();
            HardwareText.Text = hardware.Explain(recommended);
            var entries = new List<ModelEntry>();
            foreach (var model in AiCatalog.LocalModels) {
                entries.Add(new ModelEntry {
                    Model = model,
                    Fits = model.MinMemoryGb <= hardware.UsableMemoryGb,
                });
            }
            DownloadBox.ItemsSource = entries;
            DownloadBox.SelectedItem = entries.FirstOrDefault(e => e.Model.Id == recommended.Id);
        }

        void OnProviderChanged(object? sender, SelectionChangedEventArgs e) {
            selected = ProviderBox.SelectedItem as AiProviderConfig;
            if (selected == null) return;
            BaseUrlBox.Text = selected.baseUrl;
            KeyEnvBox.Text = selected.apiKeyEnv;
            var model = string.IsNullOrEmpty(selected.defaultModel)
                ? selected.models.FirstOrDefault() ?? string.Empty
                : selected.defaultModel;
            ModelBox.Text = model;
        }

        void OnSettingEdited(object? sender, TextChangedEventArgs e) {
            if (selected == null) return;
            selected.baseUrl = BaseUrlBox.Text ?? string.Empty;
            selected.apiKeyEnv = KeyEnvBox.Text ?? string.Empty;
            var model = ModelBox.Text ?? string.Empty;
            selected.defaultModel = model;
            if (!selected.models.Contains(model) && !string.IsNullOrWhiteSpace(model)) {
                selected.models.Insert(0, model);
            }
        }

        async void OnDownloadSelected(object? sender, RoutedEventArgs e) {
            if (DownloadBox.SelectedItem is ModelEntry entry) {
                await DownloadAsync(entry.Model);
            }
        }

        async void OnDownloadRecommended(object? sender, RoutedEventArgs e) {
            await DownloadAsync(hardware.Recommend());
        }

        /// <summary>
        /// Runs <c>ollama pull</c> and streams its progress. The output is shown rather than
        /// parsed: it already reports percentages and the final location of the model.
        /// </summary>
        async Task DownloadAsync(AiModelInfo model) {
            AppendLog($"ollama pull {model.Id} ({model.DownloadGb:0.#} GB)");
            var executable = FindOllama();
            if (executable == null) {
                AppendLog(ThemeManager.GetString("ai.error.noollama"));
                return;
            }
            try {
                var startInfo = new ProcessStartInfo(executable, $"pull {model.Id}") {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var process = Process.Start(startInfo);
                if (process == null) {
                    AppendLog(ThemeManager.GetString("ai.error.noollama"));
                    return;
                }
                process.OutputDataReceived += (_, args) => { if (args.Data != null) AppendLog(args.Data); };
                process.ErrorDataReceived += (_, args) => { if (args.Data != null) AppendLog(args.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                await process.WaitForExitAsync();
                AppendLog(process.ExitCode == 0
                    ? string.Format(ThemeManager.GetString("ai.downloaddone"), model.Id)
                    : string.Format(ThemeManager.GetString("ai.downloadfailed"), process.ExitCode));
                if (process.ExitCode == 0 && selected != null) {
                    if (!selected.models.Contains(model.Id)) selected.models.Insert(0, model.Id);
                    selected.defaultModel = model.Id;
                    ModelBox.Text = model.Id;
                    Preferences.Save();
                }
            } catch (Exception e) {
                AppendLog(e.Message);
            }
        }

        /// <summary>Ollama is looked up on PATH; there is no bundled copy to point at.</summary>
        static string? FindOllama() {
            var name = OperatingSystem.IsWindows() ? "ollama.exe" : "ollama";
            var paths = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            foreach (var directory in paths) {
                try {
                    var candidate = System.IO.Path.Combine(directory, name);
                    if (System.IO.File.Exists(candidate)) return candidate;
                } catch (Exception) {
                    // A malformed PATH entry is not worth failing the whole lookup.
                }
            }
            return null;
        }

        void AppendLog(string line) {
            Dispatcher.UIThread.Post(() => {
                LogBox.Text = string.IsNullOrEmpty(LogBox.Text) ? line : $"{LogBox.Text}\n{line}";
            });
        }

        void OnOk(object? sender, RoutedEventArgs e) {
            AiClient.Inst.Invalidate();
            Preferences.Save();
            Close();
        }

        class ModelEntry {
            public AiModelInfo Model { get; set; } = new AiModelInfo();
            public bool Fits { get; set; }
            public override string ToString() =>
                $"{Model.DisplayName} · {Model.Parameters:0.#}B · {Model.DownloadGb:0.#} GB{(Fits ? "" : " · ⚠")}";
        }
    }
}

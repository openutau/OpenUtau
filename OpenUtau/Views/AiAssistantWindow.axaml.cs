using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ai;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public enum AiAssistantMode {
        Chat,
        LyricsDraft,
        FillLyrics,
        RewriteLyrics,
    }

    public class AiChatLine {
        public string Role { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    /// <summary>
    /// The assistant window: a chat that can call the project tools, plus the two lyrics tasks
    /// as starting points. The tool loop lives here rather than in the view model because it
    /// is the view that has to show each step, including tool calls.
    /// </summary>
    public partial class AiAssistantWindow : Window {
        readonly AiAssistantMode mode;
        readonly ObservableCollection<AiChatLine> lines = new ObservableCollection<AiChatLine>();
        readonly AiAgent agent;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        CancellationTokenSource? current;
        UProject Project => DocManager.Inst.Project!;

        public AiAssistantWindow() : this(AiAssistantMode.Chat, null) { }

        public AiAssistantWindow(AiAssistantMode mode, string? initialPrompt) {
            this.mode = mode;
            InitializeComponent();
            agent = new AiAgent(DocManager.Inst.Project!, ApplyLyricsThroughUndo);
            ChatList.ItemsSource = lines;
            ThinkCheck.IsChecked = AiClient.Inst.Settings.deepThinking;
            SearchCheck.IsChecked = AiClient.Inst.Settings.webSearch;
            PopulateModels();
            PopulateParts();
            AddLine("ai.system", ThemeManager.GetString(ModeIntroKey(mode)));
            if (!string.IsNullOrEmpty(initialPrompt)) {
                InputBox.Text = initialPrompt;
            }
            Closed += (_, _) => {
                current?.Cancel();
                lifetime.Cancel();
            };
        }

        static string ModeIntroKey(AiAssistantMode mode) => mode switch {
            AiAssistantMode.LyricsDraft => "ai.intro.draft",
            AiAssistantMode.FillLyrics => "ai.intro.fill",
            AiAssistantMode.RewriteLyrics => "ai.intro.rewrite",
            _ => "ai.intro.chat",
        };

        void AddLine(string roleKey, string text) {
            lines.Add(new AiChatLine { Role = ThemeManager.GetString(roleKey), Text = text });
            Dispatcher.UIThread.Post(() => ChatScroll.ScrollToEnd());
        }

        void PopulateModels() {
            var choices = new List<ModelChoice>();
            foreach (var provider in AiClient.Inst.Providers) {
                var models = provider.models.Count > 0
                    ? provider.models
                    : AiCatalog.LocalModels.Select(m => m.Id).ToList();
                foreach (var model in models) {
                    choices.Add(new ModelChoice {
                        Provider = provider.id,
                        Model = model,
                        Display = $"{provider.name} · {model}",
                    });
                }
            }
            ModelBox.ItemsSource = choices;
            var settings = AiClient.Inst.Settings;
            var index = choices.FindIndex(c =>
                c.Provider == settings.defaultProviderId && c.Model == settings.defaultModel);
            ModelBox.SelectedIndex = index >= 0 ? index : 0;
        }

        void PopulateParts() {
            var choices = new List<PartChoice>();
            if (DocManager.Inst.Project != null) {
                var parts = agent.Parts();
                for (int i = 0; i < parts.Count; i++) {
                    var part = parts[i];
                    choices.Add(new PartChoice {
                        Index = i,
                        Display = $"#{i} · {ThemeManager.GetString("ai.track")} {part.trackNo + 1} · " +
                            $"{(int)Project.timeAxis.TickPosToMsPos(part.position) / 1000.0:0.0}s · {part.notes.Count}",
                    });
                }
            }
            PartBox.ItemsSource = choices;
            if (choices.Count > 0) PartBox.SelectedIndex = 0;
        }

        ModelChoice? Selected => ModelBox.SelectedItem as ModelChoice;

        void OnModelChanged(object? sender, SelectionChangedEventArgs e) {
            // Remember the pick so the next window opens where this one left off.
            if (Selected is { } choice) {
                AiClient.Inst.Settings.defaultProviderId = choice.Provider;
                AiClient.Inst.Settings.defaultModel = choice.Model;
                Preferences.Save();
            }
        }

        void OnSwitchChanged(object? sender, RoutedEventArgs e) {
            AiClient.Inst.Settings.deepThinking = ThinkCheck.IsChecked == true;
            AiClient.Inst.Settings.webSearch = SearchCheck.IsChecked == true;
            Preferences.Save();
        }

        void OnClearChat(object? sender, RoutedEventArgs e) {
            lines.Clear();
        }

        async void OnOpenSettings(object? sender, RoutedEventArgs e) {
            var window = new AiSettingsWindow();
            await window.ShowDialog(this);
            PopulateModels();
        }

        async void OnAttachFile(object? sender, RoutedEventArgs e) {
            var path = await FilePicker.OpenFile(this, "ai.filetosend", FilePicker.TextFiles);
            if (string.IsNullOrEmpty(path)) return;
            var text = await File.ReadAllTextAsync(path);
            // Files are pasted into the prompt rather than uploaded: providers disagree on
            // attachments, and a lyric or timestamp file is small enough to inline.
            InputBox.Text = $"{InputBox.Text}{(InputBox.Text?.Length > 0 ? "\n" : "")}" +
                $"[{Path.GetFileName(path)}]\n{text}";
        }

        void OnInputKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Shift) == 0) {
                e.Handled = true;
                _ = SendAsync();
            }
        }

        void OnSend(object? sender, RoutedEventArgs e) => _ = SendAsync();

        void OnStop(object? sender, RoutedEventArgs e) => current?.Cancel();

        async Task SendAsync() {
            var input = InputBox.Text?.Trim() ?? string.Empty;
            if (input.Length == 0 || current != null) return;
            var choice = Selected;
            if (choice == null) {
                AddLine("ai.system", ThemeManager.GetString("ai.error.noprovider"));
                return;
            }
            InputBox.Text = string.Empty;
            AddLine("ai.you", input);

            current = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var token = current;
            SendButton.IsVisible = false;
            StopButton.IsVisible = true;
            StatusText.Text = ThemeManager.GetString("ai.thinking");
            try {
                await RunLoopAsync(choice, input, token.Token);
            } catch (OperationCanceledException) {
                AddLine("ai.system", ThemeManager.GetString("ai.stopped"));
            } catch (AiException e) {
                AddLine("ai.system", e.Message);
            } catch (Exception e) {
                AddLine("ai.system", e.Message);
            } finally {
                current = null;
                SendButton.IsVisible = true;
                StopButton.IsVisible = false;
                StatusText.Text = string.Empty;
                token.Dispose();
            }
        }

        /// <summary>
        /// One turn: ask, run whatever tools came back, ask again with the results, until the
        /// model answers without calling a tool. The cap keeps a confused model from looping.
        /// </summary>
        async Task RunLoopAsync(ModelChoice choice, string input, CancellationToken token) {
            var messages = new List<AiMessage> {
                AiMessage.System(BuildSystemPrompt()),
                AiMessage.User(input),
            };
            var tools = agent.Tools;
            for (int round = 0; round < 8; round++) {
                var response = await AiClient.Inst.ChatAsync(messages, choice.Provider, choice.Model,
                    ThinkCheck.IsChecked == true, tools, token);
                if (response.ToolCalls.Count == 0) {
                    AddLine("ai.assistant", string.IsNullOrWhiteSpace(response.Text)
                        ? ThemeManager.GetString("ai.empty")
                        : response.Text);
                    return;
                }
                foreach (var call in response.ToolCalls) {
                    StatusText.Text = $"{ThemeManager.GetString("ai.tool")}: {call.Name}";
                    var result = await agent.ExecuteAsync(call.Name, call.Arguments);
                    AddLine("ai.tool", $"{call.Name} → {(result.Ok ? "ok" : "error")}: {Trim(result.Text, 600)}");
                    messages.Add(AiMessage.Assistant($"Calling {call.Name}"));
                    messages.Add(new AiMessage {
                        Role = AiRole.Tool,
                        ToolName = call.Name,
                        Content = result.Text,
                    });
                }
            }
            AddLine("ai.system", ThemeManager.GetString("ai.tool.limit"));
        }

        string BuildSystemPrompt() {
            var builder = new StringBuilder();
            builder.AppendLine(AiPrompts.System);
            builder.AppendLine();
            builder.AppendLine("Current project:");
            var info = agent.ExecuteAsync("get_project_info", new System.Text.Json.Nodes.JsonObject())
                .GetAwaiter().GetResult();
            builder.AppendLine(info.Text);
            if (mode == AiAssistantMode.LyricsDraft) {
                builder.AppendLine(AiPrompts.LyricsDraft);
            } else if (mode == AiAssistantMode.FillLyrics) {
                builder.AppendLine(AiPrompts.FillLyrics);
            } else if (mode == AiAssistantMode.RewriteLyrics) {
                builder.AppendLine(AiPrompts.RewriteLyrics);
            }
            if (AiClient.Inst.Settings.deepThinking) {
                builder.AppendLine("Think carefully before answering.");
            }
            return builder.ToString();
        }

        static string Trim(string text, int length) =>
            text.Length <= length ? text : text.Substring(0, length) + "…";

        /// <summary>
        /// Writes go through the normal undoable command, so an AI edit can be undone with
        /// Ctrl+Z exactly like a hand edit.
        /// </summary>
        void ApplyLyricsThroughUndo(UVoicePart part, UNote[] notes, string[] lyrics) {
            Dispatcher.UIThread.Post(() => {
                DocManager.Inst.StartUndoGroup("ai.edit");
                DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(part, notes, lyrics));
                DocManager.Inst.EndUndoGroup();
            });
        }

        /// <summary>Takes the last answer as lyrics text and writes it onto the selected part.</summary>
        async void OnApplyToPart(object? sender, RoutedEventArgs e) {
            if (PartBox.SelectedItem is not PartChoice choice) return;
            var last = lines.LastOrDefault(l => l.Role == ThemeManager.GetString("ai.assistant"));
            if (last == null) return;
            var result = await agent.ExecuteAsync("apply_timed_lyrics", new System.Text.Json.Nodes.JsonObject {
                ["part"] = choice.Index,
                ["text"] = last.Text,
            });
            StatusText.Text = result.Ok
                ? string.Format(ThemeManager.GetString("ai.applied"), result.Text)
                : result.Text;
        }

        class ModelChoice {
            public string Provider { get; set; } = string.Empty;
            public string Model { get; set; } = string.Empty;
            public string Display { get; set; } = string.Empty;
            public override string ToString() => Display;
        }

        class PartChoice {
            public int Index { get; set; }
            public string Display { get; set; } = string.Empty;
            public override string ToString() => Display;
        }
    }
}

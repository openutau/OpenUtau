#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ai;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Ai.Tests {
    public class AiLyricsTest {
        [Fact]
        public void ParsesLrcTimesAndText() {
            var lines = AiLyrics.Parse("[ti:demo]\n[00:01.20]first\n[00:12.34]second");
            Assert.Equal(2, lines.Count);
            Assert.Equal(1200, lines[0].TimeMs);
            Assert.Equal("first", lines[0].Text);
            Assert.Equal(12340, lines[1].TimeMs);
        }

        [Fact]
        public void ParsesSrtCues() {
            var text = "1\n00:00:02,500 --> 00:00:04,000\nhello\n\n2\n00:00:05,000 --> 00:00:06,000\nworld";
            var lines = AiLyrics.Parse(text);
            Assert.Equal(2, lines.Count);
            Assert.Equal(2500, lines[0].TimeMs);
            Assert.Equal("hello", lines[0].Text);
            Assert.Equal("world", lines[1].Text);
        }

        [Fact]
        public void PlainTextHasNoTimes() {
            var lines = AiLyrics.Parse("a\nb\n\nc");
            Assert.Equal(3, lines.Count);
            Assert.All(lines, l => Assert.Equal(-1, l.TimeMs));
        }

        [Fact]
        public void FormatsLrcAndSrt() {
            var lines = new[] { new AiLyricLine { TimeMs = 1200, Text = "a" } };
            Assert.Equal("[00:01.20]a" + Environment.NewLine, AiLyrics.Format(lines, false));
            var srt = AiLyrics.Format(lines, true);
            Assert.Contains("00:00:01,200 -->", srt);
            Assert.Contains("a", srt);
        }

        [Fact]
        public void AssignsUntimedLinesInOrderAndSkipsDashes() {
            var host = FakeProject.Create();
            var part = host.Doc.Parts.OfType<OpenUtau.Core.Doc.VoicePartDoc>().Single();
            var lyrics = AiLyrics.Assign(part.Notes, AiLyrics.Parse("la\n-\nlu"), host.Doc.TimeAxis, part.Position, out _);
            Assert.Equal("la", lyrics[0]);
            Assert.Equal(part.Notes[1].Lyric, lyrics[1]);
            Assert.Equal("lu", lyrics[2]);
        }

        [Fact]
        public void AssignsTimedLinesToNearestNote() {
            var host = FakeProject.Create();
            var part = host.Doc.Parts.OfType<OpenUtau.Core.Doc.VoicePartDoc>().Single();
            // Notes are half a beat apart; at 120 bpm that is 250 ms.
            var lines = AiLyrics.Parse("[00:00.00]a\n[00:00.55]b");
            var lyrics = AiLyrics.Assign(part.Notes, lines, host.Doc.TimeAxis, part.Position, out int matched);
            Assert.Equal(2, matched);
            Assert.Equal("a", lyrics[0]);
            Assert.Equal("b", lyrics[2]);
        }
    }

    public class AiProviderTest {
        static AiProviderConfig Config() => new AiProviderConfig {
            id = "test", name = "Test", baseUrl = "http://localhost:11434/v1",
        };

        [Theory]
        [InlineData("http://host:11434/v1", "http://host:11434/v1/chat/completions")]
        [InlineData("http://host:11434/v1/", "http://host:11434/v1/chat/completions")]
        [InlineData("http://host:11434/v1/chat/completions", "http://host:11434/v1/chat/completions")]
        public void BuildsChatUrl(string baseUrl, string expected) {
            var config = Config();
            config.baseUrl = baseUrl;
            Assert.Equal(expected, new OpenAiCompatibleProvider(config).ChatCompletionsUrl());
        }

        [Fact]
        public void BodyCarriesThinkingAndTools() {
            var provider = new OpenAiCompatibleProvider(Config());
            var request = new AiRequest { Model = "m", DeepThinking = true };
            request.Messages.Add(AiMessage.System("s"));
            request.Messages.Add(AiMessage.User("u"));
            request.Tools = new[] {
                new AiTool { Name = "t", Description = "d", ParametersJson = "{\"type\":\"object\"}" },
            };
            request.Extra = new JsonObject { ["top_p"] = 0.5 };
            var body = provider.BuildBody(request);
            Assert.Equal("m", body["model"]!.GetValue<string>());
            Assert.Equal(2, body["messages"]!.AsArray().Count);
            Assert.True(body["enable_thinking"]!.GetValue<bool>());
            Assert.Equal("t", body["tools"]![0]!["function"]!["name"]!.GetValue<string>());
            Assert.Equal(0.5, body["top_p"]!.GetValue<double>());
        }

        [Fact]
        public void ParsesContentAndUsage() {
            var response = OpenAiCompatibleProvider.ParseResponse(
                "{\"choices\":[{\"message\":{\"content\":\"hi\"},\"finish_reason\":\"stop\"}]," +
                "\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":5}}");
            Assert.Equal("hi", response.Text);
            Assert.Equal("stop", response.FinishReason);
            Assert.Equal(5, response.CompletionTokens);
        }

        [Fact]
        public void ParsesToolCallsWithStringArguments() {
            var response = OpenAiCompatibleProvider.ParseResponse(
                "{\"choices\":[{\"message\":{\"content\":null,\"tool_calls\":[{\"function\":" +
                "{\"name\":\"get_notes\",\"arguments\":\"{\\\"part\\\":1}\"}}]}}]}");
            Assert.Single(response.ToolCalls);
            Assert.Equal("get_notes", response.ToolCalls[0].Name);
            Assert.Equal(1, response.ToolCalls[0].Arguments["part"]!.GetValue<int>());
        }

        [Fact]
        public void ApiKeyComesFromEnvironmentFirst() {
            const string name = "OPENUTAU_TEST_AI_KEY";
            Environment.SetEnvironmentVariable(name, "from-env");
            try {
                var config = Config();
                config.apiKeyEnv = name;
                config.apiKey = "from-prefs";
                Assert.Equal("from-env", OpenAiCompatibleProvider.ResolveApiKey(config));
                Environment.SetEnvironmentVariable(name, null);
                Assert.Equal("from-prefs", OpenAiCompatibleProvider.ResolveApiKey(config));
            } finally {
                Environment.SetEnvironmentVariable(name, null);
            }
        }
    }

    public class AiHardwareTest {
        [Fact]
        public void RecommendsLargestModelThatFits() {
            Assert.Equal("qwen2.5:0.5b", AiHardware.Recommend(2).Id);
            Assert.Equal("qwen2.5:7b", AiHardware.Recommend(10).Id);
            Assert.Equal("qwen2.5:32b", AiHardware.Recommend(36).Id);
            Assert.Equal("deepseek-v3:671b", AiHardware.Recommend(1024).Id);
        }

        [Fact]
        public void PrefersGeneralFamilyOverReasoning() {
            // 11 GB fits qwen2.5:7b and deepseek-r1:7b; the chat model wins.
            Assert.Equal("Qwen", AiHardware.Recommend(11).Family);
        }

        [Fact]
        public void TinyMachineStillGetsSmallestModel() {
            Assert.Equal("qwen2.5:0.5b", AiHardware.Recommend(0.5).Id);
        }
    }

    public class AiAgentTest {
        static AiAgent Agent(out MemoryAiHost host) {
            host = FakeProject.Create();
            return new AiAgent(host);
        }

        [Fact]
        public void ToolsCoverTheEditor() {
            var agent = Agent(out _);
            var names = agent.Tools.Select(t => t.Name).ToList();
            // Reading
            Assert.Contains("get_project_info", names);
            Assert.Contains("get_tracks", names);
            Assert.Contains("get_parts", names);
            Assert.Contains("get_notes", names);
            Assert.Contains("get_tempo_map", names);
            Assert.Contains("search_notes", names);
            Assert.Contains("export_lyrics", names);
            Assert.Contains("get_capabilities", names);
            // Editing notes, lyrics and pitch
            Assert.Contains("add_note", names);
            Assert.Contains("add_notes", names);
            Assert.Contains("delete_notes", names);
            Assert.Contains("move_notes", names);
            Assert.Contains("resize_notes", names);
            Assert.Contains("set_lyrics", names);
            Assert.Contains("apply_timed_lyrics", names);
            Assert.Contains("set_note_pitch", names);
            // Editing parts, tracks and the project
            Assert.Contains("add_part", names);
            Assert.Contains("delete_part", names);
            Assert.Contains("move_part", names);
            Assert.Contains("duplicate_part", names);
            Assert.Contains("add_track", names);
            Assert.Contains("delete_track", names);
            Assert.Contains("set_track", names);
            Assert.Contains("set_tempo", names);
            Assert.Contains("set_time_signature", names);
            Assert.Contains("set_key", names);
            Assert.Contains("save_project", names);
            // The in-memory host keeps no history, so the tools are not offered.
            Assert.DoesNotContain("undo", names);
            Assert.DoesNotContain("redo", names);
        }

        [Fact]
        public void EveryToolHasAnObjectSchema() {
            var agent = Agent(out _);
            foreach (var tool in agent.Tools) {
                var schema = JsonNode.Parse(tool.ParametersJson);
                Assert.Equal("object", schema!["type"]!.GetValue<string>());
            }
        }

        [Fact]
        public void RejectsOutOfRangePart() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("get_notes", new JsonObject { ["part"] = 7 }).Result;
            Assert.False(result.Ok);
            Assert.Contains("0..0", result.Text);
        }

        [Fact]
        public void ProjectInfoCountsPartsAndNotes() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("get_project_info", new JsonObject()).Result;
            var info = JsonNode.Parse(result.Text)!;
            Assert.Equal(1, info["parts"]!.AsArray().Count);
            Assert.Equal(4, info["parts"]![0]!["notes"]!.GetValue<int>());
            Assert.Equal(120, info["bpm"]!.GetValue<double>());
        }

        [Fact]
        public void AddsANoteAtATimeAndPitch() {
            var agent = Agent(out var host);
            var result = agent.ExecuteAsync("add_note", new JsonObject {
                ["part"] = 0,
                ["startMs"] = 2000,
                ["durationMs"] = 250,
                ["pitch"] = "D4",
                ["lyric"] = "do",
            }).Result;
            Assert.True(result.Ok, result.Text);
            Assert.True(agent.Changed);
            var part = agent.Parts()[0];
            Assert.Equal(5, part.Notes.Length);
            var added = part.Notes.Single(n => n.Tone == 62);
            Assert.Equal("do", added.Lyric);
            Assert.InRange(host.Doc.TimeAxis.TickPosToMsPos(added.Position), 1999, 2001);
        }

        [Fact]
        public void AddsSeveralNotesInOneCall() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("add_notes", new JsonObject {
                ["part"] = 0,
                ["notes"] = new JsonArray(
                    new JsonObject { ["startMs"] = 2000, ["durationMs"] = 250, ["pitch"] = "E4", ["lyric"] = "mi" },
                    new JsonObject { ["startMs"] = 2250, ["durationMs"] = 250, ["pitch"] = "F4", ["lyric"] = "fa" }),
            }).Result;
            Assert.True(result.Ok, result.Text);
            Assert.Equal(6, agent.Parts()[0].Notes.Length);
        }

        [Fact]
        public void DeletesAMiddleRun() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("delete_notes", new JsonObject {
                ["part"] = 0, ["from"] = 1, ["count"] = 2,
            }).Result;
            Assert.True(result.Ok, result.Text);
            Assert.Equal(2, agent.Parts()[0].Notes.Length);
        }

        [Fact]
        public void MovesAndTransposesNotes() {
            var agent = Agent(out _);
            var first = agent.Parts()[0].Notes[0];
            var result = agent.ExecuteAsync("move_notes", new JsonObject {
                ["part"] = 0, ["from"] = 0, ["count"] = 1, ["deltaSemitones"] = 3,
            }).Result;
            Assert.True(result.Ok, result.Text);
            var moved = agent.Parts()[0].Notes.Single(n => n.Id == first.Id);
            Assert.Equal(first.Tone + 3, moved.Tone);
        }

        [Fact]
        public void ResizesToAnAbsoluteLength() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("resize_notes", new JsonObject {
                ["part"] = 0, ["from"] = 0, ["count"] = 1, ["durationMs"] = 500,
            }).Result;
            Assert.True(result.Ok, result.Text);
            Assert.Equal(480, agent.Parts()[0].Notes[0].Duration);
        }

        [Fact]
        public void WritesLyricsOntoTheDocument() {
            var agent = Agent(out var host);
            var result = agent.ExecuteAsync("set_lyrics", new JsonObject {
                ["part"] = 0,
                ["start"] = 0,
                ["lyrics"] = new JsonArray("do", "re"),
            }).Result;
            Assert.True(result.Ok, result.Text);
            Assert.True(agent.Changed);
            var notes = agent.Parts()[0].Notes;
            Assert.Equal("do", notes[0].Lyric);
            Assert.Equal("re", notes[1].Lyric);
            Assert.Equal("do", host.Doc.Parts.OfType<OpenUtau.Core.Doc.VoicePartDoc>().Single().Notes[0].Lyric);
        }

        [Fact]
        public void AppliesTimedLyrics() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("apply_timed_lyrics", new JsonObject {
                ["part"] = 0,
                ["text"] = "[00:00.00]la\n[00:00.55]lu",
            }).Result;
            Assert.True(result.Ok, result.Text);
            var notes = agent.Parts()[0].Notes;
            Assert.Equal("la", notes[0].Lyric);
            Assert.Equal("lu", notes[2].Lyric);
        }

        [Fact]
        public void SetsThePitchOfOneNote() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("set_note_pitch", new JsonObject {
                ["part"] = 0, ["index"] = 0, ["pitch"] = "A#3",
            }).Result;
            Assert.True(result.Ok, result.Text);
            Assert.Equal(58, agent.Parts()[0].Notes[0].Tone);
        }

        [Fact]
        public void RejectsAnUnknownPitch() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("add_note", new JsonObject {
                ["part"] = 0, ["pitch"] = "H9",
            }).Result;
            Assert.False(result.Ok);
            Assert.Contains("pitch", result.Text);
        }

        [Fact]
        public void AddsPartsAndTracks() {
            var agent = Agent(out var host);
            Assert.True(agent.ExecuteAsync("add_track", new JsonObject { ["name"] = "Second" }).Result.Ok);
            Assert.Equal(2, host.Doc.Tracks.Length);
            var added = agent.ExecuteAsync("add_part", new JsonObject {
                ["track"] = 1, ["startMs"] = 0, ["durationMs"] = 2000,
            }).Result;
            Assert.True(added.Ok, added.Text);
            Assert.Equal(2, agent.Parts().Count);
        }

        [Fact]
        public void DuplicatesAPartWithFreshNoteIds() {
            var agent = Agent(out _);
            var source = agent.Parts()[0];
            var result = agent.ExecuteAsync("duplicate_part", new JsonObject {
                ["part"] = 0, ["startMs"] = 2000,
            }).Result;
            Assert.True(result.Ok, result.Text);
            var parts = agent.Parts();
            Assert.Equal(2, parts.Count);
            var copy = parts.Single(p => p.Position != source.Position);
            Assert.Equal(source.Notes.Length, copy.Notes.Length);
            Assert.Empty(copy.Notes.Select(n => n.Id).Intersect(source.Notes.Select(n => n.Id)));
        }

        [Fact]
        public void ChangesTrackSettings() {
            var agent = Agent(out var host);
            var result = agent.ExecuteAsync("set_track", new JsonObject {
                ["track"] = 0, ["mute"] = true, ["volume"] = -6.0,
            }).Result;
            Assert.True(result.Ok, result.Text);
            var track = host.Doc.Tracks[0];
            Assert.True(track.Mute);
            Assert.Equal(-6, track.Volume);
        }

        [Fact]
        public void ChangesTempoKeyAndTimeSignature() {
            var agent = Agent(out var host);
            Assert.True(agent.ExecuteAsync("set_tempo", new JsonObject { ["bpm"] = 90.0 }).Result.Ok);
            Assert.Equal(90, host.Doc.TimeAxis.Tempos[0].Bpm);
            Assert.True(agent.ExecuteAsync("set_tempo", new JsonObject { ["bpm"] = 100.0, ["atMs"] = 1000 }).Result.Ok);
            Assert.Equal(2, host.Doc.TimeAxis.Tempos.Length);
            Assert.True(agent.ExecuteAsync("set_key", new JsonObject { ["key"] = 2 }).Result.Ok);
            Assert.Equal(2, host.Doc.Key);
            Assert.True(agent.ExecuteAsync("set_time_signature",
                new JsonObject { ["bar"] = 0, ["beatPerBar"] = 3, ["beatUnit"] = 4 }).Result.Ok);
            Assert.Equal(3, host.Doc.TimeAxis.TimeSignatures[0].BeatPerBar);
        }

        [Fact]
        public void SearchesNotesByLyricAndPitch() {
            var agent = Agent(out _);
            var all = JsonNode.Parse(agent.ExecuteAsync("search_notes",
                new JsonObject { ["query"] = "a" }).Result.Text)!;
            Assert.Equal(4, all["count"]!.GetValue<int>());
            var none = JsonNode.Parse(agent.ExecuteAsync("search_notes",
                new JsonObject { ["query"] = "a", ["pitch"] = "D4" }).Result.Text)!;
            Assert.Equal(0, none["count"]!.GetValue<int>());
        }

        [Fact]
        public void ExportsLyricsForTheWholeProject() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("export_lyrics", new JsonObject { ["format"] = "lrc" }).Result;
            Assert.True(result.Ok, result.Text);
            Assert.StartsWith("[00:00.00]a", result.Text);
            Assert.Contains("[00:00.25]a", result.Text);
            var srt = agent.ExecuteAsync("export_lyrics", new JsonObject { ["format"] = "srt" }).Result;
            Assert.Contains("-->", srt.Text);
        }

        [Fact]
        public void UndoAndSaveSayWhyTheyCannotRun() {
            var agent = Agent(out _);
            var undo = agent.ExecuteAsync("undo", new JsonObject()).Result;
            Assert.False(undo.Ok);
            Assert.Contains("undo", undo.Text);
            var save = agent.ExecuteAsync("save_project", new JsonObject()).Result;
            Assert.False(save.Ok);
        }

        [Fact]
        public void UnknownToolIsReportedNotThrown() {
            var agent = Agent(out _);
            var result = agent.ExecuteAsync("delete_everything", new JsonObject()).Result;
            Assert.False(result.Ok);
            Assert.Contains("Unknown tool", result.Text);
        }
    }

    /// <summary>Minimal project with one voice part of four notes at 120 bpm, in a memory host.</summary>
    static class FakeProject {
        public static MemoryAiHost Create() {
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tempos.Clear();
            project.tempos.Add(new UTempo { position = 0, bpm = 120 });
            var track = new UTrack(project);
            track.TrackNo = 0;
            project.tracks.Clear();
            project.tracks.Add(track);
            var part = new UVoicePart { trackNo = 0, position = 0 };
            for (int i = 0; i < 4; i++) {
                var note = project.CreateNote(60, i * project.resolution / 2, project.resolution / 2);
                note.lyric = "a";
                part.notes.Add(note);
            }
            project.parts.Clear();
            project.parts.Add(part);
            return new MemoryAiHost(project);
        }
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ai;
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
            var parts = FakeProject.Create(out var project, out var part);
            var notes = part.notes.ToArray();
            var lyrics = AiLyrics.Assign(notes, AiLyrics.Parse("la\n-\nlu"), project, part, out _);
            Assert.Equal("la", lyrics[0]);
            Assert.Equal(notes[1].lyric, lyrics[1]);
            Assert.Equal("lu", lyrics[2]);
        }

        [Fact]
        public void AssignsTimedLinesToNearestNote() {
            var parts = FakeProject.Create(out var project, out var part);
            var notes = part.notes.ToArray();
            // Notes are one beat apart; at 120 bpm that is 500 ms.
            var lines = AiLyrics.Parse("[00:00.00]a\n[00:01.05]b");
            var lyrics = AiLyrics.Assign(notes, lines, project, part, out _);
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
        [Fact]
        public void ToolListIsStableWithoutSearch() {
            FakeProject.Create(out var project, out _);
            var agent = new AiAgent(project);
            var names = agent.Tools.Select(t => t.Name).ToList();
            Assert.Equal(new[] { "get_project_info", "get_notes", "set_lyrics", "apply_timed_lyrics" }, names);
        }

        [Fact]
        public void RejectsOutOfRangePart() {
            FakeProject.Create(out var project, out _);
            var agent = new AiAgent(project);
            var result = agent.ExecuteAsync("get_notes", new JsonObject { ["part"] = 7 }).Result;
            Assert.False(result.Ok);
            Assert.Contains("0..0", result.Text);
        }

        [Fact]
        public void WritesLyricsThroughTheHandler() {
            FakeProject.Create(out var project, out var part);
            string[]? written = null;
            var agent = new AiAgent(project, (_, _, lyrics) => written = lyrics);
            var result = agent.ExecuteAsync("set_lyrics", new JsonObject {
                ["part"] = 0,
                ["start"] = 0,
                ["lyrics"] = new JsonArray("do", "re"),
            }).Result;
            Assert.True(result.Ok);
            Assert.True(agent.Changed);
            Assert.Equal(new[] { "do", "re" }, written!);
        }

        [Fact]
        public void ProjectInfoCountsPartsAndNotes() {
            FakeProject.Create(out var project, out _);
            var agent = new AiAgent(project);
            var result = agent.ExecuteAsync("get_project_info", new JsonObject()).Result;
            var info = JsonNode.Parse(result.Text)!;
            Assert.Equal(1, info["parts"]!.AsArray().Count);
            Assert.Equal(4, info["parts"]![0]!["notes"]!.GetValue<int>());
        }
    }

    /// <summary>Minimal project with one voice part of four quarter notes at 120 bpm.</summary>
    static class FakeProject {
        public static UProject Create(out UProject project, out UVoicePart part) {
            project = OpenUtau.Core.Format.Ustx.Create();
            project.tempos.Clear();
            project.tempos.Add(new UTempo { position = 0, bpm = 120 });
            var track = new UTrack(project);
            track.TrackNo = 0;
            project.tracks.Clear();
            project.tracks.Add(track);
            part = new UVoicePart { trackNo = 0, position = 0 };
            for (int i = 0; i < 4; i++) {
                var note = project.CreateNote(60, i * project.resolution, project.resolution / 2);
                note.lyric = "a";
                part.notes.Add(note);
            }
            project.parts.Clear();
            project.parts.Add(part);
            return project;
        }
    }
}

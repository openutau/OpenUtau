using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ai;
using OpenUtau.Core.Format;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>
    /// The app-side host is the difference between "an AI that talks" and "an AI that edits":
    /// every tool call has to land in the project document and come back with one undo.
    /// </summary>
    public class AiHostTest {
        [Fact]
        public void ToolEditsLandInTheDocumentAndUndoAsOneStep() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var document = DocManager.Inst;
            document.ExecuteCmd(new LoadProjectNotification(Ustx.Create()));
            HeadlessUi.Flush();
            try {
                var host = new AiProjectHost();
                var agent = new AiAgent(host);

                var part = agent.ExecuteAsync("add_part", new JsonObject {
                    ["track"] = 0, ["startMs"] = 0, ["durationMs"] = 2000,
                }).Result;
                Assert.True(part.Ok, part.Text);
                Assert.Single(agent.Parts());

                var note = agent.ExecuteAsync("add_note", new JsonObject {
                    ["part"] = 0, ["startMs"] = 0, ["durationMs"] = 500, ["pitch"] = "C4", ["lyric"] = "la",
                }).Result;
                Assert.True(note.Ok, note.Text);
                HeadlessUi.Flush();
                Assert.Single(agent.Parts()[0].Notes);

                // The note is in the mutable project too, so everything else in the app sees it.
                var mutablePart = document.Project!.parts.OfType<Core.Ustx.UVoicePart>().Single();
                Assert.Single(mutablePart.notes);

                // One AI call is one undo step.
                host.Undo();
                HeadlessUi.Flush();
                Assert.Empty(agent.Parts()[0].Notes);
                host.Redo();
                HeadlessUi.Flush();
                Assert.Single(agent.Parts()[0].Notes);
            } finally {
                // Leave a clean project behind: the app state is shared with every other UI test.
                document.ExecuteCmd(new LoadProjectNotification(Ustx.Create()));
                HeadlessUi.Flush();
            }
        });

        [Fact]
        public void LyricsAndTempoGoThroughTheSamePath() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var document = DocManager.Inst;
            document.ExecuteCmd(new LoadProjectNotification(Ustx.Create()));
            HeadlessUi.Flush();
            try {
                var agent = new AiAgent(new AiProjectHost());
                Assert.True(agent.ExecuteAsync("add_part", new JsonObject {
                    ["track"] = 0, ["startMs"] = 0, ["durationMs"] = 2000,
                }).Result.Ok);
                Assert.True(agent.ExecuteAsync("add_notes", new JsonObject {
                    ["part"] = 0,
                    ["notes"] = new JsonArray(
                        new JsonObject { ["startMs"] = 0, ["durationMs"] = 500, ["pitch"] = "C4" },
                        new JsonObject { ["startMs"] = 500, ["durationMs"] = 500, ["pitch"] = "D4" }),
                }).Result.Ok);
                var applied = agent.ExecuteAsync("apply_timed_lyrics", new JsonObject {
                    ["part"] = 0, ["text"] = "[00:00.00]do\n[00:00.55]re",
                }).Result;
                Assert.True(applied.Ok, applied.Text);

                var tempo = agent.ExecuteAsync("set_tempo", new JsonObject { ["bpm"] = 90.0 }).Result;
                Assert.True(tempo.Ok, tempo.Text);
                HeadlessUi.Flush();

                Assert.Equal(new[] { "do", "re" }, agent.Parts()[0].Notes.Select(n => n.Lyric).ToArray());
                Assert.Equal(90, document.Project!.tempos[0].bpm);
            } finally {
                document.ExecuteCmd(new LoadProjectNotification(Ustx.Create()));
                HeadlessUi.Flush();
            }
        });
    }
}

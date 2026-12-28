using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.WorkGraph;
using Xunit;

namespace OpenUtau.Core {
    /// <summary>
    /// Serializes the test classes that touch process-wide singletons — the
    /// DocManager command routing seam and the singer search paths.
    /// </summary>
    [CollectionDefinition(nameof(RenderSingletonCollection))]
    public sealed class RenderSingletonCollection {
        public const string Name = nameof(RenderSingletonCollection);
    }

    /// <summary>
    /// Phonemes and phrases of a test project, built from its document the way the app builds them.
    /// The given raw phonemes stand in for the phonemizer; without any, each note gets one "A" at its start.
    /// The track's singer and renderer instances are used as they are, so they needn't be registered.
    /// </summary>
    internal static class TestPhrases {
        public static RawPhonemeEntry Raw(UNote note, int? position = null, string phoneme = "A", Exception? error = null) =>
            new RawPhonemeEntry {
                NoteId = note.Id,
                RawPosition = position ?? note.position,
                RawPhoneme = phoneme,
                ErrorException = error,
            };

        public static LivePhonemeSnapshot Phonemes(UProject project, UTrack track, UVoicePart part, params RawPhonemeEntry[] raw) {
            var (doc, trackDoc, partDoc, layout) = Convert(project, track, part);
            return Phonemes(doc, trackDoc, partDoc, layout, track, part, raw);
        }

        /// <summary>The part's phrase source, or null when there is nothing to render.</summary>
        public static PhraseSource? Source(UProject project, UTrack track, UVoicePart part, long generation = 0, params RawPhonemeEntry[] raw) {
            var (doc, trackDoc, partDoc, layout) = Convert(project, track, part);
            var phonemes = Phonemes(doc, trackDoc, partDoc, layout, track, part, raw);
            return PhraseSource.FromDoc(doc, trackDoc, partDoc, layout, phonemes, generation,
                singerOverride: track.Singer, rendererOverride: track.RendererSettings.Renderer);
        }

        public static List<RenderPhrase> Build(UProject project, UTrack track, UVoicePart part, params RawPhonemeEntry[] raw) =>
            Source(project, track, part, 0, raw)?.BuildPhrases().ToList() ?? new List<RenderPhrase>();

        static (ProjectDoc, TrackDoc, VoicePartDoc, PartNoteLayout) Convert(UProject project, UTrack track, UVoicePart part) {
            var doc = MutableProjectBridge.FromMutable(project);
            Assert.True(doc.TryGetVoicePart(part.Id, out var partDoc));
            var singer = track.Singer != null ? SingerSnapshot.FromSinger(track.Singer) : null;
            return (doc, doc.Tracks[project.tracks.IndexOf(track)], partDoc!, PartNoteLayout.Build(partDoc!, doc.TimeAxis, singer));
        }

        static LivePhonemeSnapshot Phonemes(ProjectDoc doc, TrackDoc trackDoc, VoicePartDoc partDoc, PartNoteLayout layout,
                UTrack track, UVoicePart part, RawPhonemeEntry[] raw) {
            if (track.Singer == null) {
                raw = Array.Empty<RawPhonemeEntry>();
            } else if (raw.Length == 0) {
                raw = part.notes.Select(note => Raw(note)).ToArray();
            }
            var snapshot = DocValidationPipeline.ValidatePhonemes(doc, trackDoc, partDoc, layout, track.Singer, raw);
            // Only the errors the test asked for.
            Assert.Equal(raw.Select(r => r.ErrorException), snapshot.Phonemes.Select(p => p.ErrorException));
            return snapshot;
        }
    }
}

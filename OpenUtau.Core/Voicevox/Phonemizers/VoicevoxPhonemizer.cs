using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Voicevox {
    [Phonemizer("Voicevox Japanese Phonemizer", "VOICEVOX JA", language: "JA")]
    public class VoicevoxPhonemizer : MachineLearningPhonemizer {

        protected VoicevoxSinger? singer;
        readonly Dictionary<int, string> teachers = new Dictionary<int, string>();

        public override void SetSinger(USinger singer) {
            this.singer = singer as VoicevoxSinger;
        }

        public override void SetUp(Note[][] groups, UProject project, UTrack track) {
            if (singer == null) {
                throw new VoicevoxException("Singer is not a VOICEVOX singer.");
            }
            if (singer.voicevoxConfig == null) {
                // The engine may have been started after OpenUtau. VoicevoxClient's cooldown keeps this cheap while it is down.
                singer.Reload();
            }
            if (singer.voicevoxConfig == null) {
                throw new VoicevoxException("Could not connect to the VOICEVOX engine. Please start the engine.");
            }
            LoadTeachers(project, track);
            // Splits the part into phrases at rests and calls ProcessPart for each,
            // the same way the renderer queries the engine per phrase.
            base.SetUp(groups, project, track);
        }

        void LoadTeachers(UProject project, UTrack track) {
            teachers.Clear();
            if (!track.TryGetExpDescriptor(project, VoicevoxUtils.TEAC, out var descriptor) || descriptor.options == null) {
                return;
            }
            foreach (var part in project.parts.OfType<UVoicePart>()) {
                foreach (var note in part.notes) {
                    var exp = note.phonemeExpressions.FirstOrDefault(e => e.abbr == VoicevoxUtils.TEAC && e.index == 0);
                    int option = (int)(exp?.value ?? descriptor.CustomDefaultValue);
                    if (option > 0 && option < descriptor.options.Length) {
                        teachers[part.position + note.position] = descriptor.options[option];
                    }
                }
            }
        }

        protected override void ProcessPart(Note[][] phrase) {
            //One query has one teacher. The renderer also takes it from the first note of the phrase.
            string teacherID = VoicevoxUtils.getBaseSingerID(singer!, teachers.GetValueOrDefault(phrase[0][0].position));
            VoicevoxNote[] vNotes = new VoicevoxNote[phrase.Length];
            for (int i = 0; i < phrase.Length; i++) {
                vNotes[i] = new VoicevoxNote() {
                    lyric = VoicevoxUtils.ToQueryLyric(phrase[i][0].lyric),
                    positionMs = timeAxis.TickPosToMsPos(phrase[i][0].position),
                    durationMs = timeAxis.TickPosToMsPos(phrase[i][0].position + phrase[i][0].duration) - timeAxis.TickPosToMsPos(phrase[i][0].position),
                    tone = phrase[i][0].tone + (phrase[i][0].phonemeAttributes.FirstOrDefault().toneShift ?? 0)
                };
            }
            VoicevoxQueryMain vqMain = VoicevoxUtils.NoteGroupsToVQuery(vNotes, timeAxis);
            VoicevoxSynthParams vsParams = VoicevoxUtils.VoicevoxVoiceBase(vqMain, teacherID);

            List<Phonemes> list = vsParams.phonemes;
            foreach (var note in vqMain.notes) {
                if (note.vqnindex < 0) {
                    if (list.Count > 0) {
                        list.RemoveAt(0);
                    }
                    continue;
                }
                var noteGroup = phrase[note.vqnindex];
                int notePos = noteGroup[0].position;
                // Positions are relative to the start of the note.
                var phonemes = new List<Tuple<string, int>>();
                while (list.Count > 0) {
                    var current = list[0];
                    list.RemoveAt(0);
                    if (VoicevoxUtils.IsVowel(current.phoneme)) {
                        phonemes.Add(Tuple.Create(current.phoneme, 0));
                        break;
                    } else if (VoicevoxUtils.IsConsonant(current.phoneme)) {
                        double consonantMs = (current.frame_length / VoicevoxUtils.fps) * 1000;
                        int consonantStart = timeAxis.MsPosToTickPos(timeAxis.TickPosToMsPos(notePos) - consonantMs);
                        phonemes.Add(Tuple.Create(current.phoneme, consonantStart - notePos));
                    }
                }
                partResult[notePos] = phonemes;
            }
        }
    }
}

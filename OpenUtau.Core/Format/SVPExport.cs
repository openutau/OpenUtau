using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Format {
    /// <summary>
    /// Writes SynthV Studio projects (.svp). The output is the same flat JSON document
    /// <see cref="SVPImporter"/> reads: one object holding tempo/meter, the group library
    /// and the tracks, with every value expressed in blicks (705600000 per whole note).
    /// Version 153 is written so that Synthesizer V Studio 2 opens the project, and the
    /// mouthOpening curve is always present so the importer detects it as SV2.
    /// </summary>
    internal static class SVPWriter {
        // SVP version of Synthesizer V Studio 2 projects.
        const int kVersion = 153;
        const double kBlicksPerWholeNote = 705600000.0;
        // Abbreviation of the SV2 mouth opening curve in OpenUtau projects.
        const string MouthOpening = "opec";

        public static void Save(string filePath, UProject project) {
            try {
                var root = BuildProject(project);
                File.WriteAllText(filePath, Json.Serialize(root), new UTF8Encoding(false));
            } catch (Exception ex) {
                throw new FileFormatException($"Failed to save svp: {filePath}", ex);
            }
        }

        static double BlicksPerTick(UProject project) => kBlicksPerWholeNote / project.resolution;

        static JsonObject BuildProject(UProject project) {
            double bpt = BlicksPerTick(project);
            var timeAxis = new TimeAxis();
            timeAxis.BuildSegments(project);

            var meter = new JsonArray();
            foreach (var ts in project.timeSignatures) {
                meter.Add(new JsonObject {
                    ["index"] = ts.barPosition,
                    ["numerator"] = ts.beatPerBar,
                    ["denominator"] = ts.beatUnit,
                });
            }
            var tempo = new JsonArray();
            foreach (var t in project.tempos) {
                tempo.Add(new JsonObject {
                    ["position"] = (long)Math.Round(t.position * bpt),
                    ["bpm"] = t.bpm,
                });
            }

            var library = new JsonArray();
            var tracks = new JsonArray();
            for (int i = 0; i < project.tracks.Count; i++) {
                tracks.Add(BuildTrack(project, project.tracks[i], i, bpt, timeAxis, library));
            }

            return new JsonObject {
                ["version"] = kVersion,
                ["time"] = new JsonObject { ["meter"] = meter, ["tempo"] = tempo },
                ["library"] = library,
                ["tracks"] = tracks,
                ["renderConfig"] = new JsonObject {
                    ["destination"] = "",
                    ["filename"] = project.name ?? "untitled",
                    ["numChannels"] = 1,
                    ["aspirationFormat"] = "noAspiration",
                    ["bitDepth"] = 16,
                    ["sampleRate"] = 44100,
                    ["exportMixDown"] = true,
                    ["exportPitch"] = false,
                },
            };
        }

        static JsonObject BuildTrack(UProject project, UTrack track, int trackNo, double bpt, TimeAxis timeAxis, JsonArray library) {
            var parts = project.parts
                .Where(p => p.trackNo == trackNo)
                .OrderBy(p => p.position)
                .ToList();

            JsonObject mainGroup = null;
            JsonObject mainRef = null;
            var extraRefs = new JsonArray();

            foreach (var part in parts) {
                if (part is UVoicePart voicePart) {
                    string uuid = Guid.NewGuid().ToString();
                    var group = BuildGroup(project, voicePart, uuid, bpt, timeAxis);
                    var groupRef = BuildVoiceRef(track, voicePart, uuid, bpt);
                    if (mainGroup == null) {
                        mainGroup = group;
                        mainRef = groupRef;
                    } else {
                        // A track holds one inline group; every further part lives in the
                        // library and is reached through a reference, the way SynthV does it.
                        library.Add(group);
                        extraRefs.Add(groupRef);
                    }
                } else if (part is UWavePart wavePart) {
                    var audioRef = BuildAudioRef(wavePart, bpt);
                    if (mainRef == null) {
                        // An audio-only track still needs a group to hang the reference on.
                        mainGroup = new JsonObject {
                            ["name"] = wavePart.name ?? "",
                            ["uuid"] = audioRef["groupID"].GetValue<string>(),
                            ["parameters"] = BuildEmptyParameters(),
                            ["vocalModes"] = new JsonObject(),
                            ["notes"] = new JsonArray(),
                        };
                        mainRef = audioRef;
                    } else {
                        extraRefs.Add(audioRef);
                    }
                }
            }

            if (mainGroup == null) {
                mainGroup = new JsonObject {
                    ["name"] = track.TrackName ?? "",
                    ["uuid"] = Guid.NewGuid().ToString(),
                    ["parameters"] = BuildEmptyParameters(),
                    ["vocalModes"] = new JsonObject(),
                    ["notes"] = new JsonArray(),
                };
            }
            if (mainRef == null) {
                mainRef = BuildVoiceRef(track, null, mainGroup["uuid"].GetValue<string>(), bpt);
            }

            return new JsonObject {
                ["name"] = track.TrackName ?? "",
                ["dispColor"] = TrackColor(trackNo),
                ["dispOrder"] = trackNo,
                ["renderEnabled"] = true,
                ["mixer"] = new JsonObject {
                    ["gainDecibel"] = 0.0,
                    ["pan"] = 0.0,
                    ["mute"] = false,
                    ["solo"] = false,
                    ["display"] = true,
                },
                ["mainGroup"] = mainGroup,
                ["mainRef"] = mainRef,
                ["groups"] = extraRefs,
            };
        }

        static string TrackColor(int index) {
            // Same palette SynthV cycles through for new tracks.
            string[] colors = { "ff7db235", "ff5e7ce2", "ffd1655b", "ff8e6ec8", "ff3aa6a0", "ffd99b34" };
            return colors[index % colors.Length];
        }

        static JsonObject BuildGroup(UProject project, UVoicePart part, string uuid, double bpt, TimeAxis timeAxis) {
            var notes = new JsonArray();
            foreach (var note in part.notes.OrderBy(n => n.position)) {
                notes.Add(BuildNote(part, note, bpt, timeAxis));
            }
            return new JsonObject {
                ["name"] = part.name ?? "",
                ["uuid"] = uuid,
                ["parameters"] = BuildParameters(part, bpt),
                ["vocalModes"] = new JsonObject(),
                ["notes"] = notes,
            };
        }

        static JsonObject BuildNote(UVoicePart part, UNote note, double bpt, TimeAxis timeAxis) {
            double onsetMs = timeAxis.TickPosToMsPos(part.position + note.position);
            double noteSeconds = Math.Max(0.001, timeAxis.TickPosToMsPos(part.position + note.End) - onsetMs);

            (string lyrics, string phonemes) = SplitLyric(note.lyric);
            return new JsonObject {
                ["musicalType"] = "singing",
                ["onset"] = (long)Math.Round((part.position + note.position) * bpt),
                ["duration"] = (long)Math.Round(note.duration * bpt),
                ["lyrics"] = lyrics,
                ["phonemes"] = phonemes,
                ["accent"] = "",
                ["pitch"] = note.tone,
                ["detune"] = 0,
                ["instantMode"] = true,
                ["attributes"] = new JsonObject { ["evenSyllableDuration"] = true },
                ["systemAttributes"] = BuildSystemAttributes(note, noteSeconds),
                ["pitchTakes"] = DefaultTakes(),
                ["timbreTakes"] = DefaultTakes(),
            };
        }

        static JsonObject DefaultTakes() => new JsonObject {
            ["activeTakeId"] = 0,
            ["takes"] = new JsonArray(new JsonObject {
                ["id"] = 0,
                ["expr"] = 0.0,
                ["liked"] = false,
            }),
        };

        /// <summary>
        /// Pitch handles and vibrato, the inverse of what the importer reads back into
        /// note.pitch and note.vibrato.
        /// </summary>
        static JsonObject BuildSystemAttributes(UNote note, double noteSeconds) {
            var attributes = new JsonObject { ["evenSyllableDuration"] = true };

            // Handles are milliseconds from the note start; OpenUtau stores the offset
            // as the middle between the two handles.
            float offsetMs = 0f, leftMs = 40f, rightMs = 40f, leftY = 0f, rightY = 0f;
            if (note.pitch?.data != null && note.pitch.data.Count >= 2) {
                var first = note.pitch.data[0];
                var last = note.pitch.data[note.pitch.data.Count - 1];
                offsetMs = (first.X + last.X) * 0.5f;
                leftMs = offsetMs - first.X;
                rightMs = last.X - offsetMs;
                leftY = first.Y;
                rightY = last.Y;
            }
            attributes["tF0Offset"] = Math.Round(offsetMs / 1000.0, 4);
            attributes["tF0Left"] = Math.Round(leftMs / 1000.0, 4);
            attributes["tF0Right"] = Math.Round(rightMs / 1000.0, 4);
            attributes["dF0Left"] = Math.Round(leftY / 10.0, 4);
            attributes["dF0Right"] = Math.Round(rightY / 10.0, 4);

            attributes["dF0Vbr"] = 0.0;
            attributes["fF0Vbr"] = 5.5;
            attributes["tF0VbrStart"] = 0.0;
            if (note.vibrato != null && note.vibrato.depth > 0 && note.vibrato.length > 0) {
                attributes["dF0Vbr"] = Math.Round(note.vibrato.depth / 100.0, 4);
                attributes["fF0Vbr"] = note.vibrato.period > 0
                    ? Math.Round(1000.0 / note.vibrato.period, 4)
                    : 5.5;
                attributes["tF0VbrStart"] = Math.Round(noteSeconds * (1.0 - note.vibrato.length / 100.0), 4);
            }
            return attributes;
        }

        static readonly Regex lyricHintPattern = new Regex(@"^([^\[]*)\[([^\]]*)\]$");

        /// <summary>
        /// Splits an OpenUtau lyric into SynthV's lyrics and phonemes fields: "a [ka]"
        /// becomes "a" + "ka", a bare "[ka]" keeps "a" as the syllable, and the extender
        /// notes become "-".
        /// </summary>
        static (string lyrics, string phonemes) SplitLyric(string lyric) {
            if (string.IsNullOrWhiteSpace(lyric)) {
                return ("a", "");
            }
            if (lyric == "+~" || lyric == "+") {
                return ("-", "");
            }
            var match = lyricHintPattern.Match(lyric);
            if (match.Success) {
                string text = match.Groups[1].Value.Trim();
                return (string.IsNullOrEmpty(text) ? "a" : text, match.Groups[2].Value);
            }
            return (lyric, "");
        }

        static JsonObject BuildVoiceRef(UTrack track, UVoicePart part, string uuid, double bpt) {
            int startTick = part?.position ?? 0;
            int endTick = part != null ? part.position + part.Duration : startTick;
            string singerName = track.Singer?.Name ?? "";
            return new JsonObject {
                ["groupID"] = uuid,
                ["blickAbsoluteBegin"] = (long)Math.Round(startTick * bpt),
                ["blickAbsoluteEnd"] = (long)Math.Round(endTick * bpt),
                ["blickOffset"] = (long)Math.Round(startTick * bpt),
                ["pitchOffset"] = 0,
                ["isInstrumental"] = false,
                ["systemPitchDelta"] = EmptyCurve(),
                ["database"] = new JsonObject {
                    ["name"] = singerName,
                    ["language"] = "",
                    ["phoneset"] = "",
                    ["languageOverride"] = "",
                    ["phonesetOverride"] = "",
                    ["backendType"] = "",
                    ["version"] = "",
                },
                ["dictionary"] = "",
                ["voice"] = new JsonObject {
                    ["paramLoudness"] = 0.0,
                    ["paramTension"] = 0.0,
                    ["paramBreathiness"] = 0.0,
                    ["paramGender"] = 0.0,
                    ["vocalModeInherited"] = false,
                    ["vocalModePreset"] = "Customized",
                    ["vocalModeParams"] = new JsonObject(),
                },
                ["pitchTakes"] = DefaultTakes(),
                ["timbreTakes"] = DefaultTakes(),
            };
        }

        static JsonObject BuildAudioRef(UWavePart part, double bpt) {
            return new JsonObject {
                ["groupID"] = Guid.NewGuid().ToString(),
                ["blickAbsoluteBegin"] = (long)Math.Round(part.position * bpt),
                ["blickOffset"] = (long)Math.Round(part.position * bpt),
                ["pitchOffset"] = 0,
                ["isInstrumental"] = true,
                ["audio"] = new JsonObject {
                    ["filename"] = part.FilePath ?? "",
                    ["duration"] = Math.Round(part.fileDurationMs / 1000.0, 4),
                },
                ["systemPitchDelta"] = EmptyCurve(),
                ["voice"] = new JsonObject { ["vocalModeParams"] = new JsonObject() },
            };
        }

        static JsonObject BuildEmptyParameters() => BuildParameters(null, 1.0);

        static JsonObject BuildParameters(UVoicePart part, double bpt) {
            int partPos = part?.position ?? 0;
            return new JsonObject {
                // Semitones relative to the note pitch.
                ["pitchDelta"] = BuildCurve(part, Ustx.PITD, 1.0, bpt, partPos),
                ["vibratoEnv"] = EmptyCurve(),
                // loudness is -100..100 in SynthV, OpenUtau stores -1000..1000.
                ["loudness"] = BuildCurve(part, Ustx.DYN, 0.1, bpt, partPos),
                ["tension"] = BuildCurve(part, Ustx.TENC, 0.01, bpt, partPos),
                ["breathiness"] = BuildCurve(part, Ustx.BREC, 0.01, bpt, partPos),
                ["voicing"] = BuildCurve(part, Ustx.VOIC, 0.01, bpt, partPos),
                ["gender"] = BuildCurve(part, Ustx.GENC, 0.01, bpt, partPos),
                ["toneShift"] = BuildCurve(part, Ustx.SHFC, 0.01, bpt, partPos),
                // Only SV2 has this curve, its presence is what marks the file as SV2.
                ["mouthOpening"] = BuildCurve(part, MouthOpening, 0.01, bpt, partPos),
            };
        }

        static JsonObject EmptyCurve() => new JsonObject {
            ["mode"] = "cubic",
            ["points"] = new JsonArray(),
        };

        /// <summary>
        /// Writes an OpenUtau curve as a flat list of blick/value pairs. Curves are
        /// sampled every few ticks, so they are simplified first: a full resolution
        /// export of a long song otherwise reaches hundreds of thousands of points.
        /// </summary>
        static JsonObject BuildCurve(UVoicePart part, string abbr, double scale, double bpt, int partPos) {
            var curve = part?.curves?.FirstOrDefault(c => c.abbr == abbr);
            if (curve == null || curve.xs.Count <= 1 || curve.ys.All(y => y == 0)) {
                return EmptyCurve();
            }
            int start = 0, end = curve.xs.Count - 1;
            var indices = new List<int> { start, end };
            if (curve.descriptor != null) {
                double tolerance = Math.Min(5, (curve.descriptor.max - curve.descriptor.min) * 0.005);
                Simplify(curve, start, end, tolerance, indices);
                indices.Sort();
            } else {
                // Without a descriptor fall back to a fixed stride, which keeps the
                // shape but never blows the file up.
                for (int i = 0; i < curve.xs.Count; i += 5) {
                    indices.Add(i);
                }
                indices.Sort();
            }

            var points = new JsonArray();
            foreach (int i in indices) {
                points.Add((long)Math.Round((partPos + curve.xs[i]) * bpt));
                points.Add(Math.Round(curve.ys[i] * scale, 4));
            }
            return new JsonObject {
                ["mode"] = "cubic",
                ["points"] = points,
            };
        }

        static void Simplify(UCurve curve, int first, int last, double tolerance, List<int> toKeep) {
            if (last <= first) return;
            double maxHeight = 0;
            int maxIndex = -1;
            for (int i = first + 1; i < last; i++) {
                double height = PerpendicularDistance(
                    curve.xs[first], curve.ys[first], curve.xs[last], curve.ys[last], curve.xs[i], curve.ys[i]);
                if (height > maxHeight) {
                    maxHeight = height;
                    maxIndex = i;
                }
            }
            if (maxHeight > tolerance && maxIndex > 0) {
                toKeep.Add(maxIndex);
                Simplify(curve, first, maxIndex, tolerance, toKeep);
                Simplify(curve, maxIndex, last, tolerance, toKeep);
            }
        }

        static double PerpendicularDistance(int x, int y, int x1, int y1, int x2, int y2) {
            double area = 0.5 * Math.Abs(x1 * (y2 - y) + x2 * (y - y1) + x * (y1 - y2));
            double bottom = Math.Sqrt(Math.Pow(x1 - x2, 2) + Math.Pow(y1 - y2, 2));
            return bottom <= 0 ? 0 : area / bottom * 2;
        }
    }
}

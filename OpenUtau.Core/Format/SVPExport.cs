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
    ///
    /// Two dialects are supported:
    /// - <see cref="SvpFormat.Sv2"/>: version 153, the SynthV Studio 2 project format. It
    ///   writes the mouthOpening curve, which is what the importer keys on to detect SV2.
    /// - <see cref="SvpFormat.Sv1"/>: version 113, the SynthV Studio 1.x project format.
    ///   Fields introduced after 1.9 (mouthOpening, pitchControls, musicalType,
    ///   pitchTakes/timbreTakes, vocalModes, absolute blick ranges, exportPitch) are left
    ///   out so that any 1.x build can open the file.
    /// </summary>
    internal static class SVPWriter {
        internal enum SvpFormat {
            Sv1,
            Sv2,
        }

        // Project version of SynthV Studio 2.
        const int kVersionSv2 = 153;
        // Project version of SynthV Studio 1.x. 113 is a version number that already
        // existed early in the 1.x line: SynthV only treats it as an older project to
        // upgrade, while a larger number may well be rejected by old builds.
        const int kVersionSv1 = 113;
        const double kBlicksPerWholeNote = 705600000.0;
        // Abbreviation of the SV2 mouth opening curve in OpenUtau projects.
        const string MouthOpening = "opec";

        public static void Save(string filePath, UProject project, SvpFormat format) {
            try {
                var root = BuildProject(project, format);
                File.WriteAllText(filePath, Json.Serialize(root), new UTF8Encoding(false));
            } catch (Exception ex) {
                throw new FileFormatException($"Failed to save svp: {filePath}", ex);
            }
        }

        static int VersionOf(SvpFormat format) => format == SvpFormat.Sv2 ? kVersionSv2 : kVersionSv1;

        static double BlicksPerTick(UProject project) => kBlicksPerWholeNote / project.resolution;

        static JsonObject BuildProject(UProject project, SvpFormat format) {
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
                tracks.Add(BuildTrack(project, project.tracks[i], i, bpt, timeAxis, library, format));
            }

            var renderConfig = new JsonObject {
                ["destination"] = "",
                ["filename"] = project.name ?? "untitled",
                ["numChannels"] = 1,
                ["aspirationFormat"] = "noAspiration",
                ["bitDepth"] = 16,
                ["sampleRate"] = 44100,
                ["exportMixDown"] = true,
            };
            if (format == SvpFormat.Sv2) {
                // exportPitch is an SV2 only render option, so SV1 projects omit it.
                renderConfig["exportPitch"] = false;
            }

            return new JsonObject {
                ["version"] = VersionOf(format),
                ["time"] = new JsonObject { ["meter"] = meter, ["tempo"] = tempo },
                ["library"] = library,
                ["tracks"] = tracks,
                ["renderConfig"] = renderConfig,
            };
        }

        static JsonObject BuildTrack(UProject project, UTrack track, int trackNo, double bpt, TimeAxis timeAxis, JsonArray library, SvpFormat format) {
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
                    var group = BuildGroup(project, voicePart, uuid, bpt, timeAxis, format);
                    var groupRef = BuildVoiceRef(track, voicePart, uuid, bpt, format);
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
                    var audioRef = BuildAudioRef(wavePart, bpt, format);
                    if (mainRef == null) {
                        // An audio-only track still needs a group to hang the reference on.
                        mainGroup = new JsonObject {
                            ["name"] = wavePart.name ?? "",
                            ["uuid"] = audioRef["groupID"].GetValue<string>(),
                            ["parameters"] = BuildEmptyParameters(format),
                            ["notes"] = new JsonArray(),
                        };
                        if (format == SvpFormat.Sv2) {
                            mainGroup["vocalModes"] = new JsonObject();
                        }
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
                    ["parameters"] = BuildEmptyParameters(format),
                    ["notes"] = new JsonArray(),
                };
                if (format == SvpFormat.Sv2) {
                    mainGroup["vocalModes"] = new JsonObject();
                }
            }
            if (mainRef == null) {
                mainRef = BuildVoiceRef(track, null, mainGroup["uuid"].GetValue<string>(), bpt, format);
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

        static JsonObject BuildGroup(UProject project, UVoicePart part, string uuid, double bpt, TimeAxis timeAxis, SvpFormat format) {
            var notes = new JsonArray();
            foreach (var note in part.notes.OrderBy(n => n.position)) {
                notes.Add(BuildNote(part, note, bpt, timeAxis, format));
            }
            var group = new JsonObject {
                ["name"] = part.name ?? "",
                ["uuid"] = uuid,
                ["parameters"] = BuildParameters(part, bpt, format),
                ["notes"] = notes,
            };
            if (format == SvpFormat.Sv2) {
                // vocalModes (expressiveness / timbre modes) appeared after 1.9, so SV1 omits it.
                group["vocalModes"] = new JsonObject();
            }
            return group;
        }

        static JsonObject BuildNote(UVoicePart part, UNote note, double bpt, TimeAxis timeAxis, SvpFormat format) {
            // Note onsets and curve points are stored relative to the group reference's
            // blickOffset, which already carries part.position. Adding part.position here
            // would shift every part that does not start at tick 0 twice.
            double onsetMs = timeAxis.TickPosToMsPos(part.position + note.position);
            double noteSeconds = Math.Max(0.001,
                (timeAxis.TickPosToMsPos(part.position + note.End) - onsetMs) / 1000.0);

            (string lyrics, string phonemes) = SplitLyric(note.lyric);
            var json = new JsonObject();
            if (format == SvpFormat.Sv2) {
                // musicalType tells singing from instrumental notes; it is an SV2 note property.
                json["musicalType"] = "singing";
            }
            json["onset"] = (long)Math.Round(note.position * bpt);
            json["duration"] = (long)Math.Round(note.duration * bpt);
            json["lyrics"] = lyrics;
            json["phonemes"] = phonemes;
            json["accent"] = "";
            json["pitch"] = note.tone;
            json["detune"] = 0;
            json["instantMode"] = true;
            // Pitch handles, vibrato and the other note attributes live in "attributes"
            // (the SV1 layout, which the importer reads first); SV2 repeats them in
            // "systemAttributes".
            var attributes = BuildSystemAttributes(note, noteSeconds);
            json["attributes"] = attributes;
            if (format == SvpFormat.Sv2) {
                json["systemAttributes"] = attributes.DeepClone();
                // AI retakes are note data only SV2 writes, SV1 has no such fields.
                json["pitchTakes"] = DefaultTakes();
                json["timbreTakes"] = DefaultTakes();
            }
            return json;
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
                // tF0VbrStart is in seconds, like every other t* attribute.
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

        static JsonObject BuildVoiceRef(UTrack track, UVoicePart part, string uuid, double bpt, SvpFormat format) {
            int startTick = part?.position ?? 0;
            int endTick = part != null ? part.position + part.Duration : startTick;
            string singerName = track.Singer?.Name ?? "";
            var reference = new JsonObject {
                ["groupID"] = uuid,
            };
            if (format == SvpFormat.Sv2) {
                // SV2 records the absolute begin/end blicks; SV1 only has the relative offset.
                reference["blickAbsoluteBegin"] = (long)Math.Round(startTick * bpt);
                reference["blickAbsoluteEnd"] = (long)Math.Round(endTick * bpt);
            }
            reference["blickOffset"] = (long)Math.Round(startTick * bpt);
            reference["pitchOffset"] = 0;
            reference["isInstrumental"] = false;
            reference["systemPitchDelta"] = EmptyCurve();

            if (format == SvpFormat.Sv2) {
                reference["database"] = new JsonObject {
                    ["name"] = singerName,
                    ["language"] = "",
                    ["phoneset"] = "",
                    ["languageOverride"] = "",
                    ["phonesetOverride"] = "",
                    ["backendType"] = "",
                    ["version"] = "",
                };
            } else {
                // The SV1 database block only has name, language and phoneset.
                reference["database"] = new JsonObject {
                    ["name"] = singerName,
                    ["language"] = "",
                    ["phoneset"] = "",
                };
            }
            reference["dictionary"] = "";

            if (format == SvpFormat.Sv2) {
                reference["voice"] = new JsonObject {
                    ["paramLoudness"] = 0.0,
                    ["paramTension"] = 0.0,
                    ["paramBreathiness"] = 0.0,
                    ["paramGender"] = 0.0,
                    ["vocalModeInherited"] = false,
                    ["vocalModePreset"] = "Customized",
                    ["vocalModeParams"] = new JsonObject(),
                };
                reference["pitchTakes"] = DefaultTakes();
                reference["timbreTakes"] = DefaultTakes();
            } else {
                // The SV1 voice block only carries the four base parameters, no vocal modes.
                reference["voice"] = new JsonObject {
                    ["paramLoudness"] = 0.0,
                    ["paramTension"] = 0.0,
                    ["paramBreathiness"] = 0.0,
                    ["paramGender"] = 0.0,
                };
                // Real SV1 voice references carry an (empty) audio block as well.
                reference["audio"] = new JsonObject {
                    ["filename"] = "",
                    ["duration"] = 0.0,
                };
            }
            return reference;
        }

        static JsonObject BuildAudioRef(UWavePart part, double bpt, SvpFormat format) {
            var reference = new JsonObject {
                ["groupID"] = Guid.NewGuid().ToString(),
            };
            if (format == SvpFormat.Sv2) {
                reference["blickAbsoluteBegin"] = (long)Math.Round(part.position * bpt);
            }
            reference["blickOffset"] = (long)Math.Round(part.position * bpt);
            reference["pitchOffset"] = 0;
            reference["isInstrumental"] = true;
            reference["audio"] = new JsonObject {
                ["filename"] = part.FilePath ?? "",
                ["duration"] = Math.Round(part.fileDurationMs / 1000.0, 4),
            };
            reference["systemPitchDelta"] = EmptyCurve();
            if (format == SvpFormat.Sv2) {
                reference["voice"] = new JsonObject { ["vocalModeParams"] = new JsonObject() };
            } else {
                reference["voice"] = new JsonObject();
            }
            return reference;
        }

        static JsonObject BuildEmptyParameters(SvpFormat format) => BuildParameters(null, 1.0, format);

        static JsonObject BuildParameters(UVoicePart part, double bpt, SvpFormat format) {
            var parameters = new JsonObject {
                // Semitones relative to the note pitch.
                ["pitchDelta"] = BuildCurve(part, Ustx.PITD, 1.0, bpt),
                ["vibratoEnv"] = EmptyCurve(),
                // loudness is -100..100 in SynthV, OpenUtau stores -1000..1000.
                ["loudness"] = BuildCurve(part, Ustx.DYN, 0.1, bpt),
                ["tension"] = BuildCurve(part, Ustx.TENC, 0.01, bpt),
                ["breathiness"] = BuildCurve(part, Ustx.BREC, 0.01, bpt),
                ["voicing"] = BuildCurve(part, Ustx.VOIC, 0.01, bpt),
                ["gender"] = BuildCurve(part, Ustx.GENC, 0.01, bpt),
                ["toneShift"] = BuildCurve(part, Ustx.SHFC, 0.01, bpt),
            };
            if (format == SvpFormat.Sv2) {
                // Only SV2 has this curve, its presence is what marks the file as SV2.
                parameters["mouthOpening"] = BuildCurve(part, MouthOpening, 0.01, bpt);
            }
            // SV1 has no mouthOpening at all: writing it would make the importer treat the
            // file as SV2.
            return parameters;
        }

        static JsonObject EmptyCurve() => new JsonObject {
            ["mode"] = "cubic",
            ["points"] = new JsonArray(),
        };

        /// <summary>
        /// Writes an OpenUtau curve as a flat list of blick/value pairs. Like note onsets,
        /// the x values are relative to the group reference's blickOffset. Curves are
        /// sampled every few ticks, so they are simplified first: a full resolution export
        /// of a long song otherwise reaches hundreds of thousands of points.
        /// </summary>
        static JsonObject BuildCurve(UVoicePart part, string abbr, double scale, double bpt) {
            var curve = part?.curves?.FirstOrDefault(c => c.abbr == abbr);
            if (curve == null || curve.xs.Count <= 1 || curve.ys.All(y => y == 0)) {
                return EmptyCurve();
            }
            int start = 0, end = curve.xs.Count - 1;
            var indices = new List<int> { start, end };
            if (curve.descriptor != null) {
                double tolerance = Math.Min(5, (curve.descriptor.max - curve.descriptor.min) * 0.005);
                Simplify(curve, start, end, tolerance, indices);
            } else {
                // Without a descriptor fall back to a fixed stride, which keeps the
                // shape but never blows the file up. start and end are already kept.
                for (int i = start + 5; i < end; i += 5) {
                    indices.Add(i);
                }
            }
            indices.Sort();

            var points = new JsonArray();
            foreach (int i in indices) {
                points.Add((long)Math.Round(curve.xs[i] * bpt));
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
                    curve.xs[i], curve.ys[i], curve.xs[first], curve.ys[first], curve.xs[last], curve.ys[last]);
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

        /// <summary>
        /// Distance from the point (x, y) to the line through (x1, y1) and (x2, y2).
        /// </summary>
        static double PerpendicularDistance(int x, int y, int x1, int y1, int x2, int y2) {
            double area = Math.Abs((x2 - x1) * (y - y1) - (x - x1) * (y2 - y1));
            double bottom = Math.Sqrt(Math.Pow(x2 - x1, 2) + Math.Pow(y2 - y1, 2));
            return bottom <= 0 ? 0 : area / bottom;
        }
    }
}
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OpenUtau.Core.Render;
using Serilog;

/*
 * This source code is partially based on the VOICEVOX engine.
 * https://github.com/VOICEVOX/voicevox_engine/blob/master/LGPL_LICENSE
 */

namespace OpenUtau.Core.Voicevox {

    public class VoicevoxException : Exception {
        public VoicevoxException() { }
        public VoicevoxException(string message) : base(message) { }
        public VoicevoxException(string message, Exception innerException) : base(message, innerException) { }
    }

    public class VoicevoxResponseException : VoicevoxException {
        public VoicevoxResponseException(string message) : base(message) { }
    }

    public struct VoicevoxNote {
        public string lyric;
        public double positionMs;
        public double durationMs;
        public int tone;
    }

    public class Seeding {
        public int seed;
        public int offset;
    }

    public class Phonemes {
        public string phoneme;
        public int frame_length;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Seeding? seeding;

        public Phonemes Clone() {
            return new Phonemes {
                phoneme = this.phoneme,
                frame_length = this.frame_length,
                seeding = this.seeding == null ? null : new Seeding { seed = this.seeding.seed, offset = this.seeding.offset }
            };
        }
    }
    public class VoicevoxSynthParams {
        public List<double> f0 = new List<double>();
        public List<double> volume = new List<double>();
        //tension and Phonemes.seeding are null before engine 0.27.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<double>? tension;
        public List<Phonemes> phonemes = new List<Phonemes>();
        public double volumeScale = 1;
        public int outputSamplingRate = 24000;
        public bool outputStereo = false;

        public VoicevoxSynthParams Clone() {
            return new VoicevoxSynthParams() {
                f0 = new List<double>(this.f0),
                volume = new List<double>(this.volume),
                tension = this.tension == null ? null : new List<double>(this.tension),
                phonemes = this.phonemes.Select(p => p.Clone()).ToList(),
                volumeScale = this.volumeScale,
                outputSamplingRate = this.outputSamplingRate,
                outputStereo = this.outputStereo
            };
        }
    }

    public class VoicevoxQueryNotes {
        public int? key;
        public int frame_length;
        public string lyric;
        // Index for Phonemizer
        public int vqnindex;
        // Index for Slur
        public int slur_index;
        public override string ToString() {
            return $"vqnindex:{vqnindex}: lyric:{lyric}, key:{key}, frame_length:{frame_length}";
        }
    }

    public class VoicevoxQueryMain {
        public List<VoicevoxQueryNotes> notes = new List<VoicevoxQueryNotes>();
    }

    public class VoicevoxQueryParams {
        public VoicevoxQueryMain score = new VoicevoxQueryMain();
        public VoicevoxSynthParams frame_audio_query = new VoicevoxSynthParams();
    }

    public class Phoneme_list {
        public string[] vowels = "a i u e o A I U E O N pau cl".Split();
        public string[] consonants = "b by ch d dy f g gw gy h hy j k kw ky m my n ny p py r ry s sh t ts ty v w y z".Split();
        public Dictionary<string, string> kanas = new Dictionary<string, string>();
        public Dictionary<string, string> paus = new Dictionary<string, string>();
        public Phoneme_list() {
            var kanaGroups = new List<string[]> {
                "あ ぁ ば びゃ ゔゃ ヴャ ちゃ だ   でゃ ふぁ が ぐゎ ぐぁ ぎゃ は ひゃ じゃ ぢゃ か くゎ くぁ きゃ ま みゃ な にゃ ぱ ぴゃ ら りゃ さ   しゃ た   つぁ てゃ ゔぁ ヴァ わ   ゎ や  ゃ ざ".Split(),
                "い ぃ び びぃ           ち   でぃ      ふぃ ぎ ぐぃ      ぎぃ ひ      じ   ぢ   き くぃ      きぃ み みぃ に      ぴ ぴぃ り りぃ すぃ し   てぃ つぃ      ゔぃ ヴィ うぃ           ずぃ".Split(),
                "う ぅ ぶ びゅ ゔゅ ヴュ ちゅ どぅ でゅ ふ   ぐ ぐぅ      ぎゅ    ひゅ じゅ ぢゅ く くぅ      きゅ む みゅ ぬ にゅ ぷ ぴゅ る りゅ す   しゅ とぅ つ   てゅ ゔ   ヴ   うぅ    ゆ  ゅ ず".Split(),
                "え ぇ べ びぇ           ちぇ で   でぇ ふぇ げ ぐぇ      ぎぇ へ ひぇ じぇ ぢぇ け くぇ      きぇ め みぇ ね にぇ ぺ ぴぇ れ りぇ せ   しぇ て   つぇ てぇ ゔぇ ヴェ うぇ    いぇ   ぜ".Split(),
                "お ぉ ぼ びょ ゔょ ヴョ ちょ ど   でょ ふぉ ご ぐぉ      ぎょ ほ ひょ じょ ぢょ こ くぉ      きょ も みょ の にょ ぽ ぴょ ろ りょ そ   しょ と   つぉ てょ ゔぉ ヴォ うぉ を よ  ょ ぞ".Split(),
                "ん".Split(),
                "っ".Split()
            };

            foreach (var group in kanaGroups) {
                foreach (var kana in group) {
                    if (!kanas.ContainsKey(kana)) {
                        kanas.Add(kana.Normalize(), group[0].Normalize());
                    }
                }
            }
            string[] pauseGroups = "R pau AP SP".Split();

            foreach (string group in pauseGroups) {
                if (!paus.ContainsKey(group)) {
                    paus.Add(group.Normalize(), pauseGroups[0].Normalize());
                }
            }
        }
    }

    public class Dictionary_list {
        public Dictionary<string, string> dict = new Dictionary<string, string>();

        public void Loaddic(string location) {
            try {
                var parentDirectory = Directory.GetParent(location).ToString();
                var yamlPath = Path.Join(parentDirectory, "dictionary.yaml");
                if (File.Exists(yamlPath)) {
                    var yamlTxt = File.ReadAllText(yamlPath);
                    var yamlObj = Yaml.DefaultDeserializer.Deserialize<Dictionary<string, List<Dictionary<string, string>>>>(yamlTxt);
                    var list = yamlObj["list"];
                    dict = new Dictionary<string, string>();

                    foreach (var item in list) {
                        foreach (var pair in item) {
                            dict[pair.Key] = pair.Value;
                            //Lyrics are looked up as hiragana, so an entry spelled in katakana
                            //would stop matching; keep a hiragana alias next to the original.
                            string hiragana = VoicevoxUtils.ToHiragana(pair.Key);
                            if (hiragana != pair.Key && !dict.ContainsKey(hiragana)) {
                                dict[hiragana] = pair.Value;
                            }
                        }
                    }

                }
            } catch (Exception e) {
                Log.Error($"Failed to read dictionary file. : {e}");
            }
        }
        public string Lyrictodic(string lyric) {
            if (dict.TryGetValue(lyric, out var lyric_)) {
                if (string.IsNullOrEmpty(lyric_)) {
                    return "";
                }
                return lyric_;
            }
            return lyric;
        }

        public bool IsDic(string lyric) {
            return dict.ContainsKey(lyric);
        }
    }


    public static class VoicevoxUtils {
        //Lyrics already reported as unrecognized, so a phrase does not repeat the same warning.
        static readonly HashSet<string> unrecognizedLyrics = new HashSet<string>();
        // expression addr
        public const string VOLC = "volc";
        public const string REPM = "repm";
        public const string SMOC = "smoc";
        public const string SEED = "seed";
        public const string TEAC = "teac";
        // phoneme replace mode
        public const string REPLACE = "replace";
        public const string OVERWRITE = "overwrite";
        // VOICEVOX constants
        public const int headS = 1;
        public const int tailS = 1;
        public const double fps = 93.75;
        public const double frameMs = 1000d / fps;
        public static readonly int headFrames = ToFrame(headS * 1000);
        public static readonly int tailFrames = ToFrame(tailS * 1000);
        public const string defaultID = "6000";
        // Minimum number of frames the engine needs in order to synthesize a segment.
        public const int minFrames = 2;
        // -100..100 to the official editor's -3..3.
        public const double TensionScale = 0.03;
        // Phonemes and dictionaries
        public static Dictionary_list dic = new Dictionary_list();
        public static Phoneme_list phoneme_List = new Phoneme_list();

        public static bool InitializedSpeaker(string id, bool skipReinit = false) {
            var queryurl = new VoicevoxURL() { method = "GET", path = "/is_initialized_speaker", query = new Dictionary<string, string> { { "speaker", id } } };
            var response = VoicevoxClient.Inst.SendRequest(queryurl);
            var jObj = JsonObject.Parse(response.Item1) as JsonObject;
            if (IsErrorResponse(jObj) || !jObj.TryGetPropertyValue("json", out var initialized)) {
                Log.Error($"Response was incorrect. : {response.Item1}");
                return false;
            }
            if (initialized.GetValue<bool>()) {
                return true;
            }
            queryurl = new VoicevoxURL() { method = "POST", path = "/initialize_speaker", query = new Dictionary<string, string> { { "speaker", id }, { "skip_reinit", skipReinit.ToString() } } };
            response = VoicevoxClient.Inst.SendRequest(queryurl);
            //The body is empty on success.
            if (response.Item2.Length == 0) {
                return true;
            }
            Log.Error($"Failed to initialize speaker {id}. : {response.Item1}");
            return false;
        }

        //Errors come as either "detail" or "message".
        internal static bool IsErrorResponse(JsonObject? jObj) {
            return jObj == null || jObj.ContainsKey("detail") || jObj.ContainsKey("message");
        }

        //Depends only on the note itself, so editing a note keeps the seeds of the others.
        internal static int DeriveSeed(int source, int notePosition, int phonemeIndex) {
            unchecked {
                uint h = 0x9E3779B9;
                foreach (int v in new[] { source, notePosition, phonemeIndex }) {
                    h ^= (uint)v;
                    h = (h ^ (h >> 16)) * 0x85EBCA6B;
                    h = (h ^ (h >> 13)) * 0xC2B2AE35;
                    h ^= h >> 16;
                }
                return (int)h;
            }
        }

        //Returns the vqnindex for each phoneme. Every note ends with a vowel, pau or cl.
        internal static int[] MapPhonemesToNotes(VoicevoxQueryMain vqMain, IReadOnlyList<Phonemes> phonemes) {
            var result = new int[phonemes.Count];
            int n = 0;
            for (int i = 0; i < phonemes.Count; i++) {
                result[i] = n < vqMain.notes.Count ? vqMain.notes[n].vqnindex : -1;
                if (IsVowel(phonemes[i].phoneme)) {
                    n++;
                }
            }
            return result;
        }

        //keys are null for the head and tail pau.
        internal static void AssignSeeds(IReadOnlyList<Phonemes> phonemes, IReadOnlyList<(int source, int notePosition)?> keys) {
            int index = 0;
            for (int i = 0; i < phonemes.Count; i++) {
                if (keys[i] is (int source, int notePosition)) {
                    index = i > 0 && keys[i - 1]?.notePosition == notePosition ? index + 1 : 0;
                    phonemes[i].seeding = new Seeding { seed = DeriveSeed(source, notePosition, index) };
                } else {
                    phonemes[i].seeding = new Seeding { seed = DeriveSeed(0, i == 0 ? -1 : -2, 0) };
                }
            }
        }

        public static VoicevoxSynthParams VoicevoxVoiceBase(VoicevoxQueryMain vqMain, string id) {
            var queryurl = new VoicevoxURL() { method = "POST", path = "/sing_frame_audio_query", query = new Dictionary<string, string> { { "speaker", id } }, body = Json.Serialize(vqMain) };
            var response = VoicevoxClient.Inst.SendRequest(queryurl);
            var jObj = JsonObject.Parse(response.Item1) as JsonObject;
            if (IsErrorResponse(jObj)) {
                Log.Error($"Response was incorrect. : {jObj}");
                throw new VoicevoxResponseException($"Response was incorrect. : \n{jObj}\nScore:{string.Join(" ", vqMain.notes.Select(n => n.lyric))}");
            }
            return Json.Deserialize<VoicevoxSynthParams>(jObj);
        }

        public static void Loaddic(VoicevoxSinger singer) {
            dic.Loaddic(singer.Location);
        }

        private static readonly string[] plosives = {
            "p", "py",
            "t", "ty", "ts",
            "k", "ky", "kw",
            "ch"
        };

        //Takes a phoneme, or the romaji of a lyric, and reports whether it starts with a plosive.
        public static bool IsPlosive(string lyric) {
            if (string.IsNullOrEmpty(lyric)) {
                return false;
            }
            return plosives.Any(p => lyric.StartsWith(p));
        }

        //Converts an absolute position in ms to the nearest frame on the absolute frame grid.
        public static int ToFrame(double ms) {
            return (int)Math.Round((ms / 1000.0) * fps, MidpointRounding.AwayFromZero);
        }

        //Snaps an absolute position in ms to the frame grid.
        public static double SnapMs(double ms) {
            return ToFrame(ms) * 1000.0 / fps;
        }

        public static bool IsPhonemeNoteCountMatch(RenderPhrase phrase) {
            return phrase.phones.Length == phrase.notes.Where(note => !IsSyllableVowelExtensionNote(note.lyric)).Count() && phrase.phones.All(p => IsKana(p.phoneme));
        }

        //Returns the absolute range (ms) that the synthesized frames cover, excluding the head and tail pau.
        //Synthesis and Layout both go through this, so the audio and its layout cannot diverge.
        public static (double startMs, double endMs) GetSynthSpan(RenderPhrase phrase) {
            if (phrase.notes.Length > 0 && IsPhonemeNoteCountMatch(phrase)) {
                var last = phrase.notes[^1];
                return (phrase.notes[0].positionMs, last.positionMs + last.durationMs);
            }
            return (phrase.positionMs, phrase.endMs);
        }

        //Builds the layout of a phrase whose synthesized frames start at startMs and end at endMs.
        public static RenderResult ComputeLayout(double startMs, double endMs, double leadingMs) {
            const int AlignmentFrames = 1;

            double correctionMs = (headFrames + AlignmentFrames) * frameMs;
            double snappedStartMs = SnapMs(startMs);

            return new RenderResult() {
                leadingMs = leadingMs,
                positionMs = snappedStartMs - correctionMs,
                // Head pau + leading + synthesized frames + tail pau.
                estimatedLengthMs = correctionMs + leadingMs + (endMs - snappedStartMs) + tailFrames * frameMs,
            };
        }

        //Returns the end frame of a segment starting at startFrame.
        //Segments are chained through startFrame so rounding never accumulates,
        //and minLength keeps a segment long enough for the engine to synthesize it.
        public static int ToEndFrame(int startFrame, double endMs, bool isPlosive, int minLength) {
            double exactEnd = (endMs / 1000.0) * fps;
            int endFrame = isPlosive
                ? (int)Math.Ceiling(exactEnd)
                : (int)Math.Round(exactEnd, MidpointRounding.AwayFromZero);
            if (endFrame - startFrame < minLength) {
                endFrame = startFrame + minLength;
            }
            return endFrame;
        }

        public static VoicevoxQueryMain NoteGroupsToVQuery(VoicevoxNote[] vNotes, TimeAxis timeAxis, bool pitch_slur = false) {
            VoicevoxQueryMain vqMain = new VoicevoxQueryMain();
            try {
                vqMain.notes.Add(new VoicevoxQueryNotes() {
                    lyric = "",
                    frame_length = headFrames,
                    key = null,
                    vqnindex = -1
                });
                int slur_index = 0;
                VoicevoxNote lastNote = new VoicevoxNote();
                //Holds the end frame of the previous note so that notes stay contiguous.
                int cursor = vNotes.Length > 0
                    ? ToFrame(vNotes[0].positionMs)
                    : 0;
                for (int index = 0; index < vNotes.Length;) {
                    string lyric = dic.Lyrictodic(vNotes[index].lyric);
                    // When slurs are considered in pitch generation, vowel-stretched notes inherit the Kana of the previous note
                    if (IsSyllableVowelExtensionNote(vNotes[index].lyric) && pitch_slur) {
                        if (index > 0 && !String.IsNullOrEmpty(lastNote.lyric)) {
                            if (VoicevoxUtils.phoneme_List.kanas.TryGetValue(lastNote.lyric, out string str)) {
                                lyric = str;
                                slur_index++;
                            }
                        } else {
                            slur_index = 0;
                        }
                    } else {
                        slur_index = 0;
                        lastNote = vNotes[index];
                    }
                    //Usually synthesis adds the length of the slur to the previous note,
                    //so a merged note needs no minimum length of its own.
                    bool merge = IsSyllableVowelExtensionNote(vNotes[index].lyric) && !pitch_slur;
                    double endMs = vNotes[index].positionMs + vNotes[index].durationMs;

                    int startFrame = cursor;
                    int endFrame = ToEndFrame(
                        startFrame,
                        endMs,
                        IsPlosive(WanaKanaNet.WanaKana.ToRomaji(lyric)),
                        merge ? 0 : minFrames);

                    int length = endFrame - startFrame;
                    cursor = endFrame;

                    if (merge) {
                        vqMain.notes[^1].frame_length += length;
                        index++;
                        continue;
                    }

                    //Set tone to null if lyric is empty
                    int? tone = null;
                    if (!string.IsNullOrEmpty(lyric)) {
                        tone = vNotes[index].tone;
                    } else {
                        // Explicitly set to empty string.
                        lyric = "";
                    }
                    vqMain.notes.Add(new VoicevoxQueryNotes {
                        lyric = lyric,
                        frame_length = length,
                        key = tone,
                        vqnindex = index,
                        slur_index = slur_index
                    });
                    index++;
                }
                vqMain.notes.Add(new VoicevoxQueryNotes {
                    lyric = "",
                    frame_length = tailFrames,
                    key = null,
                    vqnindex = -1
                });
                int expectedFrames = (int)Math.Round( (vNotes.Sum(x => x.durationMs) / 1000.0) * VoicevoxUtils.fps, MidpointRounding.AwayFromZero);

                int actualFrames = vqMain.notes.Sum(x => x.frame_length) - vqMain.notes[0].frame_length - vqMain.notes[^1].frame_length;

                int diff = expectedFrames - actualFrames;
                if (diff != 0) {
                    bool applied = false;
                    for (int i = vqMain.notes.Count - 2; i >= 1; i--) {
                        if (vqMain.notes[i].frame_length + diff >= minFrames) {
                            vqMain.notes[i].frame_length += diff;
                            applied = true;
                            break;
                        }
                    }
                    if (!applied) {
                        Log.Warning($"No note could absorb a frame length difference of {diff}. The phrase may drift by {(diff / fps) * 1000d:F1}ms.");
                    }
                }
            } catch (Exception e) {
                Log.Error(e, $"VoicevoxQueryNotes setup error: {e.Message}");
            }
            return vqMain;
        }

        public static List<double> QueryToF0(VoicevoxQueryMain vqMain, VoicevoxSynthParams vsParams, string id) {
            VoicevoxQueryParams vqParams = new VoicevoxQueryParams() { score = vqMain, frame_audio_query = vsParams };
            var queryurl = new VoicevoxURL() { method = "POST", path = "/sing_frame_f0", query = new Dictionary<string, string> { { "speaker", id } }, body = Json.Serialize(vqParams) };
            var response = VoicevoxClient.Inst.SendRequest(queryurl);
            List<double> f0s = new List<double>();
            var jObj = JsonObject.Parse(response.Item1) as JsonObject;
            if (IsErrorResponse(jObj)) {
                Log.Error($"Response was incorrect. : {jObj}");
                throw new VoicevoxResponseException($"Response was incorrect. : \n{jObj}\nScore:{string.Join(" ", vqMain.notes.Select(n => n.lyric))}");
            } else {
                f0s = Json.Deserialize<List<double>>(jObj?["json"]);
            }
            return f0s;
        }

        public static List<double> QueryToVolume(VoicevoxQueryMain vqMain, VoicevoxSynthParams vsParams, string id) {
            VoicevoxQueryParams vqParams = new VoicevoxQueryParams() { score = vqMain, frame_audio_query = vsParams };
            var queryurl = new VoicevoxURL() { method = "POST", path = "/sing_frame_volume", query = new Dictionary<string, string> { { "speaker", id } }, body = Json.Serialize(vqParams) };
            var response = VoicevoxClient.Inst.SendRequest(queryurl);
            List<double> volumes = new List<double>();
            var jObj = JsonObject.Parse(response.Item1) as JsonObject;
            if (IsErrorResponse(jObj)) {
                Log.Error($"Response was incorrect. : {jObj}");
                throw new VoicevoxResponseException($"Response was incorrect. : \n{jObj}\nScore:{string.Join(" ", vqMain.notes.Select(n => n.lyric))}");
            } else {
                volumes = Json.Deserialize<List<double>>(jObj?["json"]);
            }
            return volumes;
        }

        public static void AdjustF0ForSlur(VoicevoxQueryMain vqMain, List<double> f0) {
            if (vqMain == null || vqMain.notes == null || f0 == null) {
                return;
            }

            int offset = 0;
            int? baseKey = null;
            foreach (var note in vqMain.notes) {
                int start = offset;
                int end = Math.Min(f0.Count, offset + note.frame_length);

                if (note.key.HasValue) {
                    if (note.slur_index == 0) {
                        baseKey = note.key;
                    } else if (note.slur_index > 0 && baseKey.HasValue) {
                        int delta = note.key.Value - baseKey.Value;
                        if (delta != 0) {
                            double factor = Math.Pow(2d, delta / 12d);
                            for (int i = start; i < end; i++) {
                                f0[i] *= factor;
                            }
                        }
                    }
                }

                offset += note.frame_length;
                if (offset >= f0.Count) {
                    break;
                }
            }
        }

        public static double[] SampleCurve(RenderPhrase phrase, float[] curve, List<Phonemes> phonemes, double offset, Func<double, double> convert) {
            const int interval = 5;
            int length = phonemes.Sum(p => p.frame_length);
            int head = phonemes[0].frame_length;
            int tail = phonemes[^1].frame_length;
            var result = new double[length];
            try {
                if (curve == null) {
                    return result;
                }
                double synthStartMs = SnapMs(GetSynthSpan(phrase).startMs);

                for (int i = 0; i < length - head - tail; i++) {
                    //Frame i is synthesized at snapped start frame + i, so sample at that time.
                    double posMs = synthStartMs - phrase.leadingMs + (i * frameMs) + offset;
                    int ticks = phrase.timeAxis.MsPosToTickPos(posMs) - (phrase.position - phrase.leading);
                    int index = Math.Max(0, (int)((double)ticks / interval));
                    if (index < curve.Length) {
                        result[i + head] = convert(curve[index]);
                    }
                }
                //Fill head and tail
                Array.Fill(result, convert(curve[0]), 0, head);
                Array.Fill(result, convert(curve[^1]), length - tail, tail);
            } catch (IndexOutOfRangeException e) {
                Log.Error($"SampleCurve (IndexOutOfRangeException): {e}");
            } catch (ArgumentException e) {
                Log.Error($"SampleCurve (ArgumentException): {e}");
            }
            return result;
        }
        /// <summary>
        /// Rewrites katakana as hiragana. The VOICEVOX lyric and dictionary tables hold hiragana
        /// spellings (plus a few katakana such as ヴァ as aliases), so katakana lyrics would
        /// otherwise miss the lookup and be dropped from the query.
        /// Half-width katakana (ｶ, ｳﾞ) is composed to its full-width form first. The ヷヸヹヺ
        /// letters are left as they are: they have no single hiragana counterpart (わ + ゛ would be
        /// two characters, which the engine does not take as one mora), so they still fall through
        /// to the warning.
        /// WanaKana.ToHiragana is deliberately not used here: it also rewrites the long vowel mark
        /// (らー -> らあ) and lowercases latin lyrics, both of which would change what is sung.
        /// </summary>
        public static string ToHiragana(string lyric) {
            if (string.IsNullOrEmpty(lyric)
                || !lyric.Any(c => (c >= 'ァ' && c <= 'ヺ') || (c >= 'ｦ' && c <= 'ﾟ'))) {
                return lyric;
            }
            string composed = lyric.Normalize(NormalizationForm.FormKC);
            var sb = new StringBuilder(composed.Length);
            foreach (var c in composed) {
                sb.Append(c >= 'ァ' && c <= 'ヶ' ? (char)(c - 0x60) : c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Normalizes a lyric for the VOICEVOX lyric and dictionary tables: NFC, then hiragana.
        /// </summary>
        public static string NormalizeLyric(string lyric) {
            if (string.IsNullOrEmpty(lyric)) {
                return lyric;
            }
            return ToHiragana(lyric.Normalize());
        }

        //Converts a note lyric to the kana sent to the engine. Empty means a rest.
        public static string ToQueryLyric(string noteLyric) {
            string normalized = NormalizeLyric(noteLyric);
            string lyric = normalized.Split(" ")[^1];
            if (IsSyllableVowelExtensionNote(lyric)) {
                return normalized;
            }
            if (IsPau(lyric)) {
                return string.Empty;
            }
            if (dic.IsDic(lyric)) {
                return dic.Lyrictodic(lyric);
            }
            if (IsKana(lyric)) {
                return lyric;
            }
            //A lyric the engine cannot use is dropped from the query, which turns into an
            //unexplainable silence. Say which one it was instead of leaving the user guessing.
            //The renderer and the phonemizer both ask for the same lyric, so warn once per lyric.
            lock (unrecognizedLyrics) {
                if (unrecognizedLyrics.Add(noteLyric)) {
                    Log.Warning($"VOICEVOX does not recognize lyric \"{noteLyric}\"; the note is rendered as silence.");
                }
            }
            return string.Empty;
        }

        public static bool IsKana(string s) {
            return phoneme_List.kanas.ContainsKey(s);
        }
        public static bool IsPau(string s) {
            return phoneme_List.paus.ContainsKey(s);
        }
        public static bool IsVowel(string s) {
            return phoneme_List.vowels.Contains(s);
        }
        public static bool IsConsonant(string s) {
            return phoneme_List.consonants.Contains(s);
        }

        public static bool TryGetPau(string s, out string str) {
            phoneme_List.paus.TryGetValue(s, out str);
            return phoneme_List.paus.ContainsKey(s);
        }

        public static string TeacherLabel((string name, Styles styles) teacher) {
            return $"{teacher.name}_{teacher.styles.name}_{teacher.styles.id}";
        }

        public static string getBaseSingerID(VoicevoxSinger singer, string? teacher = null) {
            if (singer.voicevoxConfig == null) {
                return defaultID;
            }
            if (singer.voicevoxConfig.base_singer_style == null) {
                return defaultID;
            }
            if (!string.IsNullOrEmpty(teacher)) {
                foreach (var s in singer.voicevoxConfig.base_singer_style) {
                    if (TeacherLabel(s) == teacher) {
                        return s.styles.id.ToString();
                    }
                }
                Log.Warning($"Teacher \"{teacher}\" is not available in the VOICEVOX engine. Using the default teacher.");
                return defaultID;
            }
            foreach (var s in singer.voicevoxConfig.base_singer_style) {
                if (s.name.Equals(singer.voicevoxConfig.base_singer_name)
                    && s.styles.name.Equals(singer.voicevoxConfig.base_singer_style_name)) {
                    return s.styles.id.ToString();
                }
            }
            return defaultID;
        }

        public static bool IsSyllableVowelExtensionNote(string lyric) {
            return lyric.StartsWith("+~") || lyric.StartsWith("+*") || lyric.StartsWith("+") || lyric.StartsWith("-");
        }
    }
}

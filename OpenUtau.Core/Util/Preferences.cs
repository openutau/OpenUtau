using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Core.Util {

    public static class Preferences {
        private static readonly object saveLock = new object();
        public static SerializablePreferences Default { get; private set; }

        static Preferences() {
            Load();
        }

        public static void Save() {
            lock (saveLock) {
                string path = PathManager.Inst.PrefsFilePath;
                string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
                try {
                    string json = Json.Serialize(Default, Json.WriteIndentedOptions);
                    File.WriteAllText(tmpPath, json, Encoding.UTF8);
                    File.Move(tmpPath, path, overwrite: true);
                } catch (Exception e) {
                    Log.Error(e, "Failed to save prefs.");
                    try {
                        if (File.Exists(tmpPath)) {
                            File.Delete(tmpPath);
                        }
                    } catch { }
                }
            }
        }

        public static void Reset() {
            Default = new SerializablePreferences();
            try
            {
                string exePath = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName);
                string shippedPrefsPath = Path.Combine(exePath, "prefs-default.json");
                if (File.Exists(shippedPrefsPath)) {
                    var shippedPrefs = Json.Deserialize<SerializablePreferences>(
                        File.ReadAllText(shippedPrefsPath, Encoding.UTF8));
                    if (shippedPrefs != null) {
                        Default = shippedPrefs;
                    }
                }
            } catch(Exception e){
                Log.Error(e, "failed to load prefs-default.json");
            }
            Save();
        }

        public static List<string> GetSingerSearchPaths() {
            return new List<string>(Default.SingerSearchPaths);
        }

        public static void SetSingerSearchPaths(List<string> paths) {
            Default.SingerSearchPaths = new List<string>(paths);
            Save();
        }

        public static void AddRecentFileIfEnabled(string filePath){
            //Users can choose adding .ust, .vsqx and .mid files to recent files or not
            string ext = Path.GetExtension(filePath);
            switch(ext){
                case ".ustx":
                    AddRecentFile(filePath);
                    break;
                case ".mid":
                case ".midi":
                    if(Preferences.Default.RememberMid){
                        AddRecentFile(filePath);
                    }
                    break;
                case ".ust":
                    if(Preferences.Default.RememberUst){
                        AddRecentFile(filePath);
                    }
                    break;
                case ".vsqx":
                    if(Preferences.Default.RememberVsqx){
                        AddRecentFile(filePath);
                    }
                    break;
                default:
                    break;
            }
        }

        private static void AddRecentFile(string filePath) {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) {
                return;
            }
            var recent = Default.RecentFiles;
            recent.RemoveAll(f => f == filePath);
            recent.Insert(0, filePath);
            recent.RemoveAll(f => string.IsNullOrEmpty(f)
                || !File.Exists(f)
                || f.Contains(PathManager.Inst.TemplatesPath));
            if (recent.Count > 16) {
                recent.RemoveRange(16, recent.Count - 16);
            }
            Save();
        }

        private static void Load() {
            try {
                if (File.Exists(PathManager.Inst.PrefsFilePath)) {
                    Default = Json.Deserialize<SerializablePreferences>(
                        File.ReadAllText(PathManager.Inst.PrefsFilePath, Encoding.UTF8));
                    if(Default == null) {
                        Reset();
                        return;
                    }

                    if (Default.UseWayland && !CheckForWayland()) {
                        Default.UseWayland = false;
                    }
                    if (!ValidString(new Action(() => CultureInfo.GetCultureInfo(Default.Language)))) Default.Language = string.Empty;
                    if (!ValidString(new Action(() => CultureInfo.GetCultureInfo(Default.SortingOrder)))) Default.SortingOrder = string.Empty;
                    if (Default.Beta) {
                        Default.Channel = "beta";
                        Default.Beta = false;
                    }
                    if (!new[] { "stable", "beta", "alpha" }.Contains(Default.Channel)) Default.Channel = "stable";
                    if (Default.DefaultRenderer == "Classic") Default.DefaultRenderer = Renderers.CLASSIC;
                    if (!Renderers.getRendererOptions().Contains(Default.DefaultRenderer)) Default.DefaultRenderer = string.Empty;
                    if (!Onnx.getRunnerOptions().Contains(Default.OnnxRunner)) Default.OnnxRunner = string.Empty;
                    Default.SanitizeOnnxWorkloads();
                    if (OS.IsWindows()) Default.WinePath = string.Empty;
                    if (Default.Theme != null) {
                        Default.ThemeName = Default.Theme switch {
                            1 => "Dark",
                            _ => "Light"
                        };
                        Default.Theme = null;
                    }
                    if (Default.PreferPortAudio != null) {
                        Default.AudioBackEnd = Default.PreferPortAudio switch {
                            false => 0,
                            true => 1
                        };
                        Default.PreferPortAudio = null;
                    }
                    if (Default.UiScale < 0.75 || Default.UiScale > 2.0) {
                        Default.UiScale = 1.0;
                    }
                    Default.MigrateRealTimePitchMode();
                    Default.RecentSingers = Default.RecentSingers?
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .ToList()
                        ?? new List<string>();
                    Default.FavoriteSingers = Default.FavoriteSingers?
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .ToList()
                        ?? new List<string>();
                } else {
                    Reset();
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to load prefs.");
                Default = new SerializablePreferences();
            }
        }

        private static bool ValidString(Action action) {
            try {
                action();
                return true;
            } catch {
                return false;
            }
        }

        public static bool CheckForWayland() {
            return Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") != null
                || Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland";
        }

        [Serializable]
        public class SerializablePreferences {
            public WindowSize MainWindowSize = new WindowSize();
            public WindowSize PianorollWindowSize = new WindowSize();
            public int UndoLimit = 100;
            public List<string> SingerSearchPaths = new List<string>();
            public string PlaybackDevice = string.Empty;
            public int PlaybackDeviceNumber;
            public int? PlaybackDeviceIndex;
            public bool ShowPrefs = true;
            public bool ShowTips = true;
            public string ThemeName = "Light";
            public string UiFontPath = string.Empty;
            public string UiFontFamily = string.Empty;
            public bool UseUiFontForNotes = false;
            public int DegreeStyle;
            /// <summary>Path of the image drawn behind the piano roll notes (empty = none).</summary>
            public string PianoRollBgImage = string.Empty;
            /// <summary>Opacity (0 to 1) of the piano roll background image.</summary>
            public double PianoRollBgOpacity = 0.35;
            public bool UseTrackColor = false;
            public bool ClearCacheOnQuit = false;
            public bool PreRender = true;
            public int NumRenderThreads = 2;
            public string DefaultRenderer = string.Empty;
            public int WorldlineR = 0;
            public string OnnxRunner = string.Empty;
            public int OnnxGpu = 0;
            /// <summary>Read from render threads: replace it with <see cref="SetOnnxWorkload"/>, never change it in place.</summary>
            public Dictionary<string, OnnxWorkloadConfig> OnnxWorkloads = new Dictionary<string, OnnxWorkloadConfig>();
            public float MergePhrasesSec = 0;
            /// <summary>
            /// GAME MIDI extractor backend preference: "onnx" (default) or "ggml".
            /// Affects which inference engine Game uses; see GameBackendFactory.
            /// </summary>
            public string GameBackend = "onnx";
            public double DiffSingerDepth = 1.0;
            public int DiffSingerSteps = 20;
            public int DiffSingerStepsVariance = 20;
            public int DiffSingerStepsPitch = 10;
            public bool DiffSingerTensorCache = true;
            public bool DiffSingerVarianceLocalPitchPatch = false;
            public bool DiffSingerLangCodeHide = false;
            /// <summary>
            /// Auto-merge nearby DiffSinger phrases (piano roll toggle). Off by
            /// default: it changes how the model segments a passage and is still
            /// being tuned.
            /// </summary>
            public bool DiffSingerMergeNearbyPhrases = false;
            public bool Metronome = false;
            public bool SkipRenderingMutedTracks = false;
            public string Language = string.Empty;
            public string? SortingOrder = null;
            public List<string> RecentFiles = new List<string>();
            public string SkipUpdate = string.Empty;
            public string AdditionalSingerPath = string.Empty;
            public bool InstallToAdditionalSingersPath = true;
            public bool LoadDeepFolderSinger = true;
            public bool PreferCommaSeparator = false;
            public bool ResamplerLogging = false;
            public List<string> RecentSingers = new List<string>();
            public List<string> FavoriteSingers = new List<string>();
            public Dictionary<string, string> SingerPhonemizers = new Dictionary<string, string>();
            public List<string> RecentPhonemizers = new List<string>();
            public uint AudioBackEnd = 0; // 0 = Automatic, 1 = MiniAudio, 2 = SDL
            public bool UseSystemDefaultAudioDevice = true;
            public double PlayPosMarkerMargin = 0.9;
            public int MetronomeVolume = 60;
            public int MetronomeHighFrequency = 2200;
            public int MetronomeLowFrequency = 1320;
            public int LockStartTime = 0;
            public int PlaybackAutoScroll = 2;
            public bool ReverseLogOrder = true;
            public bool ShowPortrait = true;
            public bool ShowIcon = true;
            public bool ShowGhostNotes = true;
            public bool NoteHoverGlow = true;
            public bool ReduceAnimations = false;
            public bool ShowPlaybackNoteHighlight = true;
            public bool ShowPlaybackNoteBounce = false;
            public EditTool EditTool = new EditTool();
            public bool PlayTone = true;
            public bool PlaySineWhenNoSinger = true;
            /// <summary>Legacy; migrated to <see cref="RealTimePitchMode"/> on load.</summary>
            public bool RealTimePitchGeneration = false;
            public int RealTimePitchMode = (int)LivePitchMode.Off;
            public bool ShowVibrato = true;
            public bool ShowPitch = true;
            public bool ShowFinalPitch = true;
            public bool ShowWaveform = true;
            public bool ShowPhoneme = true;
            public bool ShowExpressions = true;
            public bool ShowPhonemizerTags = true;
            public bool ShowNoteParams = true;
            public Dictionary<string, string> DefaultResamplers = new Dictionary<string, string>();
            public Dictionary<string, string> DefaultWavtools = new Dictionary<string, string>();
            public string LyricHelper = string.Empty;
            public bool LyricsHelperBrackets = false;
            public bool RenderStatusInTrackBar = true;
            public int OtoEditor = 0;
            public string VLabelerPath = string.Empty;
            public string SetParamPath = string.Empty;
            public bool Beta = false; // deprecated, migrated to Channel
            /// <summary>
            /// Release channel for the auto updater: "stable", "beta" or "alpha".
            /// </summary>
            public string Channel = "stable";
            public bool RememberMid = false;
            public bool RememberUst = true;
            public bool RememberVsqx = true;
            public string WinePath = string.Empty;
            public bool UseWayland = CheckForWayland();
            public bool DefaultSnapCurve = true;
            public string PhoneticAssistant = string.Empty;
            public string RecentOpenSingerDirectory = string.Empty;
            public string RecentOpenProjectDirectory = string.Empty;
            public bool LockUnselectedNotesPitch = true;
            public bool LockUnselectedNotesVibrato = true;
            public bool LockUnselectedNotesExpressions = true;
            public bool LyricLivePreview = true;
            public bool LyricApplySelectionOnly = true;
            public bool VoicebankPublishUseIgnore = true;
            public string VoicebankPublishIgnores = """
                #Adobe Audition
                *.pkf

                #UTAU Engines
                *.ctspec
                *.d4c
                *.dio
                *.frc
                *.frt
                #*.frq
                *.harvest
                *.lessaudio
                *.llsm
                *.mrq
                *.pitchtier
                *.pkf
                *.platinum
                *.pmk
                *.sc.npz
                *.star
                *.uspec
                *.vs4ufrq

                #UTAU related tools
                \$read
                *.setParam-Scache
                *.lbp
                *.lbp.caches/*

                #OpenUtau
                errors.txt
                """;
            public string RecoveryPath = string.Empty;
            public bool DetachPianoRoll = true;

            // ----- Mix FX (post-processing) -----
            // Per-track FX state lives in UTrack.MixFx and the project ustx.
            // Preferences only stores the global "apply on mixdown export" toggle
            // and the user preset library (named full-rack snapshots).
            public bool MixFxApplyOnExportMixdown = true;
            public List<MixFxUserPreset> MixFxUserPresets = new List<MixFxUserPreset>();

            /// <summary>Connect DAW plugin instances as soon as they are advertised.</summary>
            public bool DawAutoConnect = false;

            // Legacy
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public int? Theme;
            public bool? PreferPortAudio = false;
            public double UiScale = 1.0;

            public void MigrateRealTimePitchMode() {
                if (RealTimePitchGeneration && RealTimePitchMode == (int)LivePitchMode.Off) {
                    RealTimePitchMode = (int)LivePitchMode.Normal;
                }
                RealTimePitchGeneration = false;
                if (RealTimePitchMode < (int)LivePitchMode.Off
                    || RealTimePitchMode > (int)LivePitchMode.Fast) {
                    RealTimePitchMode = (int)LivePitchMode.Off;
                }
            }

            /// <summary>
            /// Drops unusable entries. A runner that isn't available now is kept: it may be back at the next
            /// launch, and <see cref="Onnx.ResolveTarget(string)"/> uses CPU until then.
            /// </summary>
            public void SanitizeOnnxWorkloads() {
                var sanitized = new Dictionary<string, OnnxWorkloadConfig>();
                foreach (var kvp in OnnxWorkloads ?? new Dictionary<string, OnnxWorkloadConfig>()) {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value != null) {
                        sanitized[kvp.Key.Trim()] = kvp.Value;
                    }
                }
                OnnxWorkloads = sanitized;
            }

            public void SetOnnxWorkload(string workloadId, OnnxWorkloadConfig config) {
                OnnxWorkloads = new Dictionary<string, OnnxWorkloadConfig>(
                    OnnxWorkloads ?? new Dictionary<string, OnnxWorkloadConfig>()) {
                    [workloadId] = config,
                };
            }
        }

        [Serializable]
        public class OnnxWorkloadConfig {
            public bool Enabled = false;
            public string Runner = string.Empty;
            public int DeviceId = 0;
        }

        /// <summary>
        /// Named full-rack FX snapshot (EQ + Comp + Reverb together).
        /// Persisted in Preferences so users can save and recall their own presets.
        /// </summary>
        public class MixFxUserPreset {
            public string Name { get; set; } = string.Empty;
            public Ustx.UMixFx Fx { get; set; } = new Ustx.UMixFx();
        }
    }
}

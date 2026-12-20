using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    public enum ProjectFormats { Unknown, Vsq3, Vsq4, Ust, Ustx, Midi, Ufdata, Musicxml, Svp, Vvproj };

    public static class Formats {
        const string ustMatch = "[#SETTING]";
        const string ustxMatchJson = "\"ustxVersion\":";
        const string ustxMatchYaml = "ustx_version:";
        const string vsq3Match = VSQx.vsq3NameSpace;
        const string vsq4Match = VSQx.vsq4NameSpace;
        const string midiMatch = "MThd";
        const string ufdataMatch = "\"formatVersion\":";
        const string musicxmlMatch = "score-partwise";
        const string svpVersion = "\"version\":";
        const string svpdata = "\"database\":";
        const string svp2 = "\"mouthOpening\":";
        // VOICEVOX 工程以 appVersion 打头，talk/song 两个子树是自己的结构。
        const string vvprojMatch = "\"appVersion\":";

        public static ProjectFormats DetectProjectFormat(string file) {
            var lines = new List<string>();
            using (var reader = new StreamReader(file)) {
                for (int i = 0; i < 10 && !reader.EndOfStream; ++i) {
                    lines.Add(reader.ReadLine());
                }
            }
            string contents = string.Join("\n", lines);
            if (contents.Contains(ustMatch)) {
                return ProjectFormats.Ust;
            } else if (contents.Contains(ustxMatchJson) || contents.Contains(ustxMatchYaml)) {
                return ProjectFormats.Ustx;
            } else if (contents.Contains(vsq3Match)) {
                return ProjectFormats.Vsq3;
            } else if (contents.Contains(vsq4Match)) {
                return ProjectFormats.Vsq4;
            } else if (contents.Contains(midiMatch)) {
                return ProjectFormats.Midi;
            } else if (contents.Contains(ufdataMatch)) {
                return ProjectFormats.Ufdata;
            } else if (contents.Contains(musicxmlMatch)) {
                return ProjectFormats.Musicxml;
            } else if (contents.Contains(vvprojMatch)) {
                return ProjectFormats.Vvproj;
            } else if (contents.Contains(svp2)) {
                return ProjectFormats.Svp;
            } else if (contents.Contains(svpVersion) || contents.Contains(svpdata)) {
                return ProjectFormats.Svp;
            } else {
                return ProjectFormats.Unknown;
            }
        }

        /// <summary>
        /// Read a project from files, as they have it: <see cref="LoadProjectNotification"/> cleans it up
        /// when it becomes the open project.
        /// </summary>
        /// <param name="files">Names of the files to be loaded</param>
        public static ProjectDoc? ReadProject(string[] files) {
            if (files.Length < 1) {
                return null;
            }
            ProjectFormats format = DetectProjectFormat(files[0]);
            UProject? project = null;
            var lines = new List<string>();
            using (var reader = new StreamReader(files[0])) {
                for (int i = 0; i < 10 && !reader.EndOfStream; ++i) {
                    lines.Add(reader.ReadLine());
                }
            }
            string contents = string.Join("\n", lines);
            switch (format) {
                case ProjectFormats.Ustx:
                    project = Ustx.Load(files[0]);
                    break;
                case ProjectFormats.Vsq3:
                case ProjectFormats.Vsq4:
                    project = VSQx.Load(files[0]);
                    break;
                case ProjectFormats.Ust:
                    project = Ust.Load(files);
                    break;
                case ProjectFormats.Midi:
                    project = MidiWriter.LoadProject(files[0]);
                    break;
                case ProjectFormats.Ufdata:
                    project = Ufdata.Load(files[0]);
                    break;
                case ProjectFormats.Musicxml:
                    project = MusicXML.LoadProject(files[0]);
                    break;
                case ProjectFormats.Vvproj:
                    project = Vvproj.Load(files[0]);
                    break;
                case ProjectFormats.Svp:
                    if (contents.Contains(svp2)) {
                        project = SVP2.Load(files[0]);
                    } else {
                        project = SVP.Load(files[0]);
                    }
                    break;
                default:
                    throw new FileFormatException("Unknown file format");
            }
            return project != null ? MutableProjectBridge.FromMutable(project) : null;
        }

        /// <summary>
        /// Returns true when <paramref name="file"/> is a <c>.ustx</c> project with a valid
        /// <c>.ustx.history</c> sidecar containing uncommitted changes.
        /// </summary>
        public static bool HasUncommittedHistory(string file) {
            if (string.IsNullOrEmpty(file) || !file.EndsWith(".ustx", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            return ProjectWalSession.InspectForUstx(file).Status == WalValidationStatus.ValidNeedsRecovery;
        }

        /// <summary>
        /// Load project from files, attaching any valid <c>.ustx.history</c> undo/redo history.
        /// When <paramref name="recoverUncommittedHistory"/> is true and uncommitted edits exist
        /// in the history file, restores the WAL HEAD state instead of the saved <c>.ustx</c>.
        /// </summary>
        public static void LoadProject(string[] files, bool recoverUncommittedHistory = false) {
            if (files == null || files.Length < 1) {
                return;
            }
            if (files.Length == 1
                && files[0].EndsWith(".ustx", StringComparison.OrdinalIgnoreCase)
                && File.Exists(files[0])) {
                DocManager.Inst.FlushWalForReload(files[0]);
                var inspection = ProjectWalSession.InspectForUstx(files[0]);
                if (inspection.Wal != null) {
                    switch (inspection.Status) {
                        case WalValidationStatus.ValidNeedsRecovery:
                            if (recoverUncommittedHistory) {
                                var recoveredDoc = Ustx.DeserializeDoc(
                                    inspection.Wal.ReconstructYaml(inspection.Wal.HeadEntryId),
                                    files[0],
                                    saved: true);
                                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(recoveredDoc));
                                DocManager.Inst.AttachWalHistory(
                                    inspection.Wal,
                                    files[0],
                                    inspection.HistoryPath,
                                    recovered: true);
                                return;
                            } else {
                                // User chose to open the saved .ustx and discard uncommitted WAL edits.
                                var savedDoc = ReadProject(files);
                                if (savedDoc != null) {
                                    DocManager.Inst.ExecuteCmd(new LoadProjectNotification(savedDoc));
                                    ProjectWalSession.DiscardUncommittedOnDisk(
                                        Execution.AppSession.Current.Lanes.Save,
                                        inspection.HistoryPath,
                                        inspection.Wal);
                                    if (inspection.Wal.LastCheckpoint != null) {
                                        var updatedWal = ProjectWalFormat.TryReadFile(inspection.HistoryPath);
                                        if (updatedWal != null) {
                                            DocManager.Inst.AttachWalHistory(
                                                updatedWal,
                                                files[0],
                                                inspection.HistoryPath,
                                                recovered: false);
                                        }
                                    }
                                }
                                return;
                            }
                        case WalValidationStatus.ValidClean: {
                            var cleanDoc = ReadProject(files);
                            if (cleanDoc != null) {
                                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(cleanDoc));
                                DocManager.Inst.AttachWalHistory(
                                    inspection.Wal,
                                    files[0],
                                    inspection.HistoryPath,
                                    recovered: false);
                            }
                            return;
                        }
                        case WalValidationStatus.ValidCrashAfterSave: {
                            var savedDoc = ReadProject(files);
                            if (savedDoc != null) {
                                byte[] diskHash = inspection.DiskSha256 ?? ProjectWalFormat.ComputeFileSha256(files[0]);
                                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(savedDoc));
                                DocManager.Inst.AttachWalHistory(
                                    inspection.Wal,
                                    files[0],
                                    inspection.HistoryPath,
                                    recovered: false,
                                    missingCheckpointHash: diskHash);
                            }
                            return;
                        }
                    }
                }
            }
            var project = ReadProject(files);
            if (project != null) {
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            }
        }

        /// <summary>
        /// Load a template file as a new unsaved project, with new ids for everything in it.
        /// </summary>
        public static void LoadTemplate(string file) {
            var project = ReadProject(new[] { file });
            if (project != null) {
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(
                    ProjectDocReducers.RegenerateIds(project) with { Saved = false, FilePath = string.Empty }));
            }
        }


        /// <summary>
        /// Read multiple projects for importing tracks
        /// </summary>
        /// <param name="files">Names of the files to be loaded</param>
        /// <returns></returns>
        public static ProjectDoc[] ReadProjects(string[] files) {
            if (files == null || files.Length < 1) {
                return Array.Empty<ProjectDoc>();
            }
            return files
                .Select(file => ReadProject(new string[] { file }))
                .Where(p => p != null)
                .Cast<ProjectDoc>()
                .ToArray();
        }

        /// <summary>
        /// Load project from a recovery target: either a <c>.ustx</c> with uncommitted
        /// <c>.ustx.history</c> or an untitled <c>.ustx.history</c> in Backups.
        /// Returns true when recovery succeeded and a project was loaded.
        /// </summary>
        public static bool RecoveryProject(string[] files) {
            if (files == null || files.Length == 0 || string.IsNullOrWhiteSpace(files[0])) {
                return false;
            }
            string path = files[0];
            if (path.EndsWith(ProjectWalFormat.FileSuffix, StringComparison.OrdinalIgnoreCase)) {
                var wal = ProjectWalFormat.TryReadFile(path);
                if (wal != null && wal.Entries.ContainsKey(wal.HeadEntryId)) {
                    var doc = Ustx.DeserializeDoc(
                        wal.ReconstructYaml(wal.HeadEntryId),
                        filePath: string.Empty,
                        saved: false);
                    DocManager.Inst.ExecuteCmd(new LoadProjectNotification(doc));
                    DocManager.Inst.AttachWalHistory(wal, ustxPath: null, path, recovered: true);
                    return true;
                }
                return false;
            }
            if (HasUncommittedHistory(path)) {
                LoadProject(new[] { path }, recoverUncommittedHistory: true);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Adds the tracks of the loaded projects to the open one as a single undoable edit
        /// so the open project's history session and undo stack remain intact.
        /// </summary>
        /// <param name="importTempo">If set to true, the tempo of the first loaded project will be used</param>
        public static void ImportTracks(ProjectDoc[] loadedProjects, bool importTempo = true) {
            if (loadedProjects == null || loadedProjects.Length < 1) {
                return;
            }
            var merged = ProjectDocReducers.NormalizeLoaded(
                ProjectDocReducers.ImportTracks(DocManager.Inst.ProjectDoc, loadedProjects, importTempo));
            DocManager.Inst.ExecuteDocEdit(
                _ => merged,
                nameKey: "menu.file.importtracks",
                notification: new LoadProjectNotification(merged));
        }
    }
}

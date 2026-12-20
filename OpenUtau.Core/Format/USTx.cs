using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Format {
    public class Ustx {
        public static readonly Version kUstxVersion = new Version(0, 10);

        public const string DYN = "dyn";
        public const string PITD = "pitd";
        public const string CLR = "clr";
        public const string ENG = "eng";
        public const string VEL = "vel";
        public const string VOL = "vol";
        public const string ATK = "atk";
        public const string DEC = "dec";
        public const string GEN = "gen";
        public const string GENC = "genc";
        public const string BRE = "bre";
        public const string BREC = "brec";
        public const string LPF = "lpf";
        public const string NORM = "norm";
        public const string MOD = "mod";
        public const string MODP = "mod+";
        public const string ALT = "alt";
        public const string DIR = "dir";
        public const string SHFT = "shft";
        public const string SHFC = "shfc";
        public const string TENC = "tenc";
        public const string VOIC = "voic";
        public const string CLRY = "clry";
        public const string XSY = "xsy";
        public const string GRWC = "grwc";
        public const string RPIT = "rpit";
        public const string PITO = "pito";

        public static readonly string[] required = { DYN, PITD, CLR, ENG, VEL, VOL, ATK, DEC };

        public static void AddDefaultExpressions(UProject project) {
            project.RegisterExpression(new UExpressionDescriptor("dynamics (curve)", DYN, -240, 120, 0) { type = UExpressionType.Curve });
            project.RegisterExpression(new UExpressionDescriptor("pitch deviation (curve)", PITD, -1200, 1200, 0) { type = UExpressionType.Curve });
            project.RegisterExpression(new UExpressionDescriptor("voice color", CLR, false, new string[0]));
            project.RegisterExpression(new UExpressionDescriptor("resampler engine", ENG, false, new string[] { "", WorldlineResampler.name }));
            project.RegisterExpression(new UExpressionDescriptor("velocity", VEL, 0, 200, 100));
            project.RegisterExpression(new UExpressionDescriptor("volume", VOL, 0, 200, 100));
            project.RegisterExpression(new UExpressionDescriptor("attack", ATK, 0, 200, 100));
            project.RegisterExpression(new UExpressionDescriptor("decay", DEC, 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("gender", GEN, -100, 100, 0, "g"));
            project.RegisterExpression(new UExpressionDescriptor("gender (curve)", GENC, -100, 100, 0) { type = UExpressionType.Curve });
            project.RegisterExpression(new UExpressionDescriptor("breath", BRE, 0, 100, 0, "B"));
            project.RegisterExpression(new UExpressionDescriptor("breathiness (curve)", BREC, -100, 100, 0) { type = UExpressionType.Curve });
            project.RegisterExpression(new UExpressionDescriptor("lowpass", LPF, 0, 100, 0, "H"));
            project.RegisterExpression(new UExpressionDescriptor("normalize", NORM, 0, 100, 86, "P"));
            project.RegisterExpression(new UExpressionDescriptor("modulation", MOD, 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("modulation plus", MODP, 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("alternate", ALT, 0, 16, 0));
            project.RegisterExpression(new UExpressionDescriptor("direct", DIR, false, new string[] { "off", "on" }));
            project.RegisterExpression(new UExpressionDescriptor("tone shift", SHFT, -36, 36, 0));
            project.RegisterExpression(new UExpressionDescriptor("tone shift (curve)", SHFC, -1200, 1200, 0) { type = UExpressionType.Curve });
            project.RegisterExpression(new UExpressionDescriptor("tension (curve)", TENC, -100, 100, 0) { type = UExpressionType.Curve });
            project.RegisterExpression(new UExpressionDescriptor("voicing (curve)", VOIC, 0, 100, 100) { type = UExpressionType.Curve });
            project.RegisterExpression(new UExpressionDescriptor("voice color y", CLRY, false, new string[0]));
            project.RegisterExpression(new UExpressionDescriptor("cross synthesis (curve)", XSY, 0, 100, 0) { type = UExpressionType.Curve });
            project.RegisterExpression(new UExpressionDescriptor("growl (curve)", GRWC, 0, 100, 0) { type = UExpressionType.Curve });
            // Absolute pitches in cents, for expression graphs: the pitch the DiffSinger pitch model rendered, and
            // the user's own pitch override.
            project.RegisterExpression(new UExpressionDescriptor("rendered pitch (masked curve)", RPIT, 2400, 10800, 6000) { type = UExpressionType.MaskedCurve });
            project.RegisterExpression(new UExpressionDescriptor("pitch override (masked curve)", PITO, 2400, 10800, 6000) { type = UExpressionType.MaskedCurve });

            string message = string.Empty;
            if (ValidateExpression(project, "g", GEN)) {
                message += $"\ng flag -> gender";
            }
            if (ValidateExpression(project, "B", BRE)) {
                message += $"\nB flag -> {BRE}";
            }
            if (ValidateExpression(project, "H", LPF)) {
                message += $"\nH flag-> {LPF}";
            }
            if (ValidateExpression(project, "P", NORM)) {
                message += $"\nP flag-> normalize";
            }
            if (message != string.Empty) {
                var e = new MessageCustomizableException("Expressions have been merged due to duplicate flags", $"<translate:errors.expression.marge>:{message}", new Exception(), false);
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        private static readonly Lazy<ImmutableArray<KeyValuePair<string, Doc.ExpressionDescriptorDoc>>> defaultExpressionDocs =
            new Lazy<ImmutableArray<KeyValuePair<string, Doc.ExpressionDescriptorDoc>>>(() => {
                var temp = new UProject();
                AddDefaultExpressions(temp);
                return temp.expressions
                    .Select(kv => new KeyValuePair<string, Doc.ExpressionDescriptorDoc>(
                        kv.Key, Doc.MutableProjectBridge.FromMutable(kv.Value)))
                    .ToImmutableArray();
            });

        public static ImmutableArray<KeyValuePair<string, Doc.ExpressionDescriptorDoc>> MergeDefaultExpressions(
                IReadOnlyList<Doc.ExpressionDescriptorDoc> descriptors) {
            var map = new Dictionary<string, Doc.ExpressionDescriptorDoc>(descriptors.Count + 32);
            var order = new List<string>(descriptors.Count + 32);
            for (int i = 0; i < descriptors.Count; i++) {
                var d = descriptors[i];
                if (!map.ContainsKey(d.Abbr)) {
                    order.Add(d.Abbr);
                }
                map[d.Abbr] = d;
            }
            foreach (var kv in defaultExpressionDocs.Value) {
                if (!map.ContainsKey(kv.Key)) {
                    order.Add(kv.Key);
                    map[kv.Key] = kv.Value;
                }
            }
            var builder = ImmutableArray.CreateBuilder<KeyValuePair<string, Doc.ExpressionDescriptorDoc>>(order.Count);
            for (int i = 0; i < order.Count; i++) {
                builder.Add(new KeyValuePair<string, Doc.ExpressionDescriptorDoc>(order[i], map[order[i]]));
            }
            return builder.MoveToImmutable();
        }
        private static bool ValidateExpression(UProject project, string flag, string abbr) {
            if (project.expressions.Any(e => e.Value.flag == flag && e.Value.abbr != abbr)) {
                var oldExp = project.expressions.First(e => e.Value.flag == flag && e.Value.abbr != abbr);
                project.MargeExpression(oldExp.Value.abbr, abbr);
                return true;
            }
            return false;
        }

        public static UProject Create() {
            UProject project = new UProject() { Saved = false };
            AddDefaultExpressions(project);
            return project;
        }

        public static void Save(string filePath, UProject project) {
            project.ustxVersion = kUstxVersion;
            project.FilePath = filePath;
            Save(filePath, Doc.MutableProjectBridge.FromMutable(project));
            project.Saved = true;
        }

        private static readonly ConcurrentDictionary<string, object> savePathLocks =
            new ConcurrentDictionary<string, object>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        /// <summary>
        /// Serializes an immutable <see cref="Doc.ProjectDoc"/> snapshot atomically via a unique
        /// temporary file, serialized per target path so saving never mutates the live project
        /// or corrupts existing files.
        /// </summary>
        public static void Save(string filePath, Doc.ProjectDoc doc) {
            SaveAndHash(filePath, doc);
        }

        /// <summary>
        /// Writes <paramref name="doc"/> atomically as UTF-8 YAML and returns the exact serialized
        /// bytes and their SHA-256 hash so the session history file can record a checkpoint without
        /// serializing the document a second time.
        /// </summary>
        public static (byte[] Utf8Bytes, byte[] Sha256) SaveAndHash(string filePath, Doc.ProjectDoc doc) {
            string yaml = Serialize(doc, filePath);
            byte[] utf8Bytes = Encoding.UTF8.GetBytes(yaml);
            byte[] sha256 = Doc.ProjectWalFormat.ComputeSha256(utf8Bytes);
            WriteAtomic(filePath, utf8Bytes);
            return (utf8Bytes, sha256);
        }

        /// <summary>
        /// Writes <paramref name="doc"/> as <paramref name="dialect"/>, so a release that only reads
        /// that dialect can open the file, and returns what the export had to drop to get there.
        /// </summary>
        public static IReadOnlyList<string> SaveCompatible(string filePath, Doc.ProjectDoc doc, UstxDialect dialect) {
            string yaml = Serialize(doc, filePath, dialect, out var dropped);
            WriteAtomic(filePath, Encoding.UTF8.GetBytes(yaml));
            return dropped;
        }

        private static void WriteAtomic(string filePath, byte[] utf8Bytes) {
            string normalizedPath = Path.GetFullPath(filePath);
            var pathLock = savePathLocks.GetOrAdd(normalizedPath, static _ => new object());
            lock (pathLock) {
                string tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
                try {
                    File.WriteAllBytes(tmpPath, utf8Bytes);
                    File.Move(tmpPath, filePath, overwrite: true);
                } catch {
                    try {
                        if (File.Exists(tmpPath)) {
                            File.Delete(tmpPath);
                        }
                    } catch { }
                    throw;
                }
            }
        }

        /// <summary>
        /// The <c>.ustx</c> YAML of <paramref name="doc"/>, with wave paths relative to the project's
        /// folder, or to <paramref name="filePath"/>'s when the project has no file yet.
        /// </summary>
        public static string Serialize(Doc.ProjectDoc doc, string filePath) {
            var snapshot = Doc.MutableProjectBridge.ToMutable(doc);
            snapshot.ustxVersion = kUstxVersion;
            MakeWavePathsRelative(snapshot, filePath);
            return Yaml.DefaultSerializer.Serialize(snapshot);
        }

        /// <summary>
        /// The <c>.ustx</c> YAML of <paramref name="doc"/> rewritten as <paramref name="dialect"/>,
        /// plus the list of what had to be dropped because that dialect cannot hold it.
        /// </summary>
        public static string Serialize(Doc.ProjectDoc doc, string filePath, UstxDialect dialect, out IReadOnlyList<string> dropped) {
            var snapshot = Doc.MutableProjectBridge.ToMutable(doc);
            snapshot.ustxVersion = dialect.Version;
            dropped = UstxCompat.Downgrade(snapshot, dialect);
            MakeWavePathsRelative(snapshot, filePath);
            return Yaml.DefaultSerializer.Serialize(snapshot);
        }

        private static void MakeWavePathsRelative(UProject snapshot, string filePath) {
            string? projectDir = Path.GetDirectoryName(string.IsNullOrEmpty(snapshot.FilePath) ? filePath : snapshot.FilePath);
            if (snapshot.waveParts != null) {
                foreach (var wp in snapshot.waveParts) {
                    if (!string.IsNullOrEmpty(wp.FilePath)) {
                        wp.relativePath = !string.IsNullOrEmpty(projectDir)
                            ? Path.GetRelativePath(projectDir, wp.FilePath)
                            : wp.FilePath;
                    }
                }
            }
        }

        public sealed class SaveProjectWorkUnit : Execution.IWorkUnit<(string FilePath, Doc.ProjectDoc Doc)> {
            public static SaveProjectWorkUnit Shared { get; } = new SaveProjectWorkUnit();
            public Execution.WorkLaneId Lane => Execution.WorkLaneId.Save;

            public ValueTask RunAsync((string FilePath, Doc.ProjectDoc Doc) input, CancellationToken ct = default) {
                ct.ThrowIfCancellationRequested();
                Save(input.FilePath, input.Doc);
                return ValueTask.CompletedTask;
            }
        }

        public sealed class SaveProjectAndHashWorkUnit : Execution.IWorkUnit<(string FilePath, Doc.ProjectDoc Doc), (byte[] Utf8Bytes, byte[] Sha256)> {
            public static SaveProjectAndHashWorkUnit Shared { get; } = new SaveProjectAndHashWorkUnit();
            public Execution.WorkLaneId Lane => Execution.WorkLaneId.Save;

            public ValueTask<(byte[] Utf8Bytes, byte[] Sha256)> RunAsync((string FilePath, Doc.ProjectDoc Doc) input, CancellationToken ct = default) {
                ct.ThrowIfCancellationRequested();
                return ValueTask.FromResult(SaveAndHash(input.FilePath, input.Doc));
            }
        }

        public static Doc.ProjectDoc DeserializeDoc(string yaml, string filePath, bool saved = true) {
            var project = Deserialize(yaml, filePath);
            project.Saved = saved;
            if (!saved && string.IsNullOrEmpty(filePath)) {
                project.FilePath = string.Empty;
            }
            return Doc.MutableProjectBridge.FromMutable(project);
        }

        public static UProject Load(string filePath) {
            return Deserialize(File.ReadAllText(filePath, Encoding.UTF8), filePath);
        }

        /// <summary>
        /// Reads <c>.ustx</c> YAML, upgrading it from older versions. Wave paths are relative to
        /// <paramref name="filePath"/>'s folder.
        /// </summary>
        public static UProject Deserialize(string yaml, string filePath) {
            UProject project = Yaml.DefaultDeserializer.Deserialize<UProject>(yaml);
            AddDefaultExpressions(project);
            project.FilePath = filePath;
            project.Saved = true;
            project.parts.AddRange(project.voiceParts ?? new List<UVoicePart>());
            project.voiceParts = null;
            foreach (var wave in project.waveParts ?? new List<UWavePart>()) {
                if (!string.IsNullOrEmpty(wave.relativePath)) {
                    wave.FilePath = Path.IsPathRooted(wave.relativePath)
                        ? wave.relativePath
                        : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(filePath) ?? string.Empty, wave.relativePath));
                }
                wave.fileDurationMs = Wave.GetDurationMs(wave.FilePath, wave.fileDurationMs);
                project.parts.Add(wave);
            }
            project.waveParts = null;
            ExpressionGraph.ExpressionGraphProgram.LogProblems(project);
            if (project.ustxVersion > kUstxVersion) {
                throw new MessageCustomizableException($"Project file is newer than software: {filePath}", $"<translate:errors.failed.opennewerproject>:\n{filePath}", new FileFormatException("Project file is newer than software."));
            }
            if (project.ustxVersion < kUstxVersion) {
                Log.Information($"Upgrading project from {project.ustxVersion} to {kUstxVersion}");
            }
            if (project.ustxVersion < new Version(0, 4)) {
                if (project.expressions.TryGetValue("acc", out var exp) && exp.name == "accent") {
                    project.expressions.Remove("acc");
                    exp.abbr = ATK;
                    exp.name = "attack";
                    project.expressions[ATK] = exp;
                    project.parts
                        .Where(part => part is UVoicePart)
                        .Select(part => part as UVoicePart)
                        .SelectMany(part => part.notes)
                        .SelectMany(note => note.phonemeExpressions)
                        .Where(exp => exp.abbr == "acc")
                        .ToList()
                        .ForEach(exp => exp.abbr = ATK);
                }
            }
            if (project.ustxVersion < new Version(0, 5)) {
                project.parts
                    .Where(part => part is UVoicePart)
                    .Select(part => part as UVoicePart)
                    .SelectMany(part => part.notes)
                    .Where(note => note.lyric.StartsWith("..."))
                    .ToList()
                    .ForEach(note => note.lyric = note.lyric.Replace("...", "+"));
            }
            if (project.ustxVersion < new Version(0, 6)) {
#pragma warning disable CS0612 // Type or member is obsolete
                project.timeSignatures = new List<UTimeSignature> { new UTimeSignature(0, project.beatPerBar, project.beatUnit) };
                project.tempos = new List<UTempo> { new UTempo(0, project.bpm) };
#pragma warning restore CS0612 // Type or member is obsolete
            }
            if (project.ustxVersion < new Version(0, 7)) {
                var expSelectors = new UProject().expSelectors;
                if (project.expSelectors.Length < expSelectors.Length) {
                    for (int i = 0; i < project.expSelectors.Length; i++) {
                        expSelectors[i] = project.expSelectors[i];
                    }
                    project.expSelectors = expSelectors;
                }
            }
            project.ustxVersion = kUstxVersion;
            return project;
        }
    }
}

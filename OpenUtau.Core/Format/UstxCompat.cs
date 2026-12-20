using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    /// <summary>
    /// A dialect of the ustx format, i.e. what a given OpenUtau release is able to read.
    ///
    /// The format only ever grows, and a release refuses a project whose <c>ustx_version</c>
    /// is newer than its own, so a project saved by a newer build cannot be opened by an older
    /// one. Exporting a dialect drops what the target release cannot represent and pins
    /// <c>ustx_version</c> to that release's number, the same way
    /// <see cref="SVP.SaveSv1"/> writes the SynthV 1.x dialect.
    /// </summary>
    public sealed class UstxDialect {
        public UstxDialect(string name, string description, Version version, bool supportsMaskedCurves, bool supportsExpressionGraphs) {
            Name = name;
            Description = description;
            Version = version;
            SupportsMaskedCurves = supportsMaskedCurves;
            SupportsExpressionGraphs = supportsExpressionGraphs;
        }

        /// <summary>Short name of the dialect, shown in menus and notifications.</summary>
        public string Name { get; }
        /// <summary>What the dialect keeps and what it drops, shown when the export drops something.</summary>
        public string Description { get; }
        public Version Version { get; }
        /// <summary>Masked curves and expression graphs both arrived with ustx 0.10.</summary>
        public bool SupportsMaskedCurves { get; }
        public bool SupportsExpressionGraphs { get; }

        /// <summary>Everything this build writes, i.e. a plain save.</summary>
        public static readonly UstxDialect Latest =
            new UstxDialect("0.10", "ustx 0.10", new Version(0, 10), true, true);

        /// <summary>
        /// The newest dialect that OpenUtau releases before 0.10 can still open. Masked curves
        /// and expression graphs did not exist yet, so they are dropped on export.
        /// </summary>
        public static readonly UstxDialect UpTo09 =
            new UstxDialect("0.9", "ustx 0.9", new Version(0, 9), false, false);

        public override string ToString() => Name;
    }

    /// <summary>
    /// Downgrades a project snapshot to a dialect, recording everything it had to drop so the
    /// caller can tell the user what the exported file will not contain.
    /// </summary>
    public static class UstxCompat {
        /// <summary>
        /// Rewrites <paramref name="project"/> in place as <paramref name="dialect"/> and returns
        /// a human readable list of what was dropped to get there. Nothing outside the project's
        /// own data is touched: the caller is expected to pass a snapshot, not the live project.
        /// </summary>
        public static IReadOnlyList<string> Downgrade(UProject project, UstxDialect dialect) {
            var dropped = new List<string>();

            if (!dialect.SupportsMaskedCurves) {
                // Masked curve descriptors carry an expression type the older release's enum does
                // not know, which makes the whole file fail to deserialize, so both the descriptor
                // and every value stored against it have to go.
                var maskedAbbrs = new HashSet<string>(StringComparer.Ordinal);
                foreach (var kv in project.expressions) {
                    if (kv.Value.type == UExpressionType.MaskedCurve) {
                        maskedAbbrs.Add(kv.Key);
                    }
                }
                if (maskedAbbrs.Count > 0) {
                    foreach (var abbr in maskedAbbrs) {
                        project.expressions.Remove(abbr);
                    }
                    // The built-in masked expressions are empty until the user draws in them, and an
                    // older release recreates nothing there, so dropping them loses nothing worth a
                    // notification. Anything else about them is counted below.
                    var custom = maskedAbbrs
                        .Where(abbr => abbr != Format.Ustx.RPIT && abbr != Format.Ustx.PITO)
                        .OrderBy(abbr => abbr, StringComparer.Ordinal)
                        .ToList();
                    if (custom.Count > 0) {
                        dropped.Add($"masked curve expressions: {string.Join(", ", custom)}");
                    }

                    int curves = 0;
                    int maskedCurves = 0;
                    int values = 0;
                    foreach (var part in project.parts) {
                        if (part is UVoicePart voicePart) {
                            curves += voicePart.curves.RemoveAll(curve => maskedAbbrs.Contains(curve.abbr));
                            maskedCurves += voicePart.maskedCurves.RemoveAll(curve => maskedAbbrs.Contains(curve.abbr));
                            foreach (var note in voicePart.notes) {
                                values += note.phonemeExpressions.RemoveAll(exp => maskedAbbrs.Contains(exp.abbr));
                            }
                        }
                    }
                    if (curves > 0) {
                        dropped.Add($"{curves} curve(s) on parts");
                    }
                    if (maskedCurves > 0) {
                        dropped.Add($"{maskedCurves} masked curve(s) on parts");
                    }
                    if (values > 0) {
                        dropped.Add($"{values} masked curve value(s) on notes");
                    }

                    if (project.expSelectors.Any(abbr => maskedAbbrs.Contains(abbr))) {
                        project.expSelectors = project.expSelectors
                            .Where(abbr => !maskedAbbrs.Contains(abbr))
                            .ToArray();
                        int last = Math.Max(0, project.expSelectors.Length - 1);
                        project.expPrimary = Math.Clamp(project.expPrimary, 0, last);
                        project.expSecondary = Math.Clamp(project.expSecondary, 0, last);
                    }
                }
            }

            if (!dialect.SupportsExpressionGraphs
                && ((project.expressionGraphs?.Count ?? 0) > 0 || (project.defaultExpressionGraphs?.Count ?? 0) > 0)) {
                int graphs = project.expressionGraphs?.Count ?? 0;
                int defaults = project.defaultExpressionGraphs?.Count ?? 0;
                dropped.Add($"{graphs} expression graph(s) and {defaults} default graph binding(s)");
                project.expressionGraphs = null;
                project.defaultExpressionGraphs = null;
            }

            project.ustxVersion = dialect.Version;
            return dropped;
        }
    }
}

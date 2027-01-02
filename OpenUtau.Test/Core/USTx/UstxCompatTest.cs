using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Format;
using Xunit;

namespace OpenUtau.Core.Ustx {
    public class UstxCompatTest {
        /// <summary>
        /// A project that uses everything ustx 0.10 added: a masked curve descriptor, masked curve
        /// values on a part, a masked curve value on a note, and expression graphs.
        /// </summary>
        static UProject CreateProjectWithMaskedCurves() {
            var project = Format.Ustx.Create();
            var masked = project.expressions.First(kv => kv.Value.type == UExpressionType.MaskedCurve);
            var curve = project.expressions[Format.Ustx.DYN];

            var note = UNote.Create();
            note.position = 0;
            note.duration = 240;
            note.lyric = "a";
            note.phonemeExpressions.Add(new UExpression(masked.Value) { index = 0, value = 6000 });

            var part = new UVoicePart { name = "Part 1", duration = 480 };
            part.notes.Add(note);
            part.curves.Add(new UCurve(curve));
            part.maskedCurves.Add(new UMaskedCurve(masked.Key));

            project.parts.Add(part);
            project.expressionGraphs = new List<UExpressionGraph> { new UExpressionGraph { id = "graph" } };
            project.defaultExpressionGraphs = new Dictionary<string, string> { [Format.Ustx.DYN] = "graph" };
            return project;
        }

        [Fact]
        public void DowngradeTo09DropsMaskedCurvesAndGraphs() {
            var project = CreateProjectWithMaskedCurves();

            var dropped = UstxCompat.Downgrade(project, UstxDialect.UpTo09);

            Assert.Equal(UstxDialect.UpTo09.Version, project.ustxVersion);
            Assert.DoesNotContain(project.expressions.Values, descriptor => descriptor.type == UExpressionType.MaskedCurve);
            var part = Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            Assert.Empty(part.maskedCurves);
            Assert.Single(part.curves);
            Assert.Equal(Format.Ustx.DYN, part.curves[0].abbr);
            var note = Assert.Single(part.notes);
            Assert.Empty(note.phonemeExpressions);
            Assert.Null(project.expressionGraphs);
            Assert.Null(project.defaultExpressionGraphs);
            Assert.NotEmpty(dropped);
        }

        [Fact]
        public void DowngradeTo09SerializesWithoutMaskedCurves() {
            var project = CreateProjectWithMaskedCurves();
            UstxCompat.Downgrade(project, UstxDialect.UpTo09);

            string yaml = Yaml.DefaultSerializer.Serialize(project);

            // An older release parses the expression type as an enum, so the bare word must be gone,
            // not just the values.
            Assert.DoesNotContain("masked_curve", yaml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("expression_graphs", yaml, StringComparison.OrdinalIgnoreCase);
            var reloaded = Yaml.DefaultDeserializer.Deserialize<UProject>(yaml);
            Assert.Equal(UstxDialect.UpTo09.Version, reloaded.ustxVersion);
        }

        [Fact]
        public void DowngradeToLatestKeepsEverything() {
            var project = CreateProjectWithMaskedCurves();

            var dropped = UstxCompat.Downgrade(project, UstxDialect.Latest);

            Assert.Empty(dropped);
            Assert.Contains(project.expressions.Values, descriptor => descriptor.type == UExpressionType.MaskedCurve);
            Assert.NotNull(project.expressionGraphs);
            Assert.NotNull(project.defaultExpressionGraphs);
            Assert.Equal(UstxDialect.Latest.Version, project.ustxVersion);
            Assert.Single(project.parts.OfType<UVoicePart>().Single().maskedCurves);
        }

        [Fact]
        public void DowngradeTo09OnAPlainProjectDropsNothingWorthTelling() {
            var project = Format.Ustx.Create();

            var dropped = UstxCompat.Downgrade(project, UstxDialect.UpTo09);

            // The built-in masked expressions are dropped, but they hold nothing yet.
            Assert.Empty(dropped);
            Assert.DoesNotContain(project.expressions.Values, descriptor => descriptor.type == UExpressionType.MaskedCurve);
            Assert.Equal(UstxDialect.UpTo09.Version, project.ustxVersion);
        }
    }
}

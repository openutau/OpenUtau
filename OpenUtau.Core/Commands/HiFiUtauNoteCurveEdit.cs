using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public static class HiFiUtauNoteCurveEdit {
        public static float GetStartValue(UNote note, int start, UCurve? curve, UExpressionDescriptor descriptor) {
            if (curve != null && curve.xs.Count > 0 && curve.xs[0] <= start && start <= curve.xs[^1]) {
                return curve.Sample(start);
            }
            return note.phonemeExpressions.FirstOrDefault(e => e.abbr == descriptor.abbr && e.index == 0)?.value
                ?? descriptor.CustomDefaultValue;
        }

        public static List<UCommand> CreateCommands(UProject project, UTrack track, UVoicePart part,
                UExpressionDescriptor descriptor, IEnumerable<(UNote note, int start, int end)> selection, float? value) {
            string abbr = descriptor.abbr;
            float offset = SetGlobalCurveCommand.GetGlobalOffset(part, abbr, descriptor);
            float target = Math.Clamp((value ?? descriptor.CustomDefaultValue) - offset, descriptor.min, descriptor.max);
            var ranges = selection.OrderBy(r => r.start).ThenBy(r => r.note.position).ToArray();
            var curve = part.curves.FirstOrDefault(c => c.abbr == abbr);
            var edited = curve?.Clone();
            var commands = new List<UCommand>();
            var uniformValues = new List<(UNote note, float? value)>();
            for (int i = 0; i < ranges.Length;) {
                var first = ranges[i];
                int end = first.end;
                int next = i + 1;
                while (next < ranges.Length && ranges[next].start <= end) {
                    end = Math.Max(end, ranges[next++].end);
                }
                // One translation for the whole phrase, including slopes that cross note boundaries.
                float delta = target - GetStartValue(first.note, first.start, curve, descriptor);
                edited?.ShiftExistingRange(first.start, end, delta);
                for (; i < next; i++) {
                    var note = ranges[i].note;
                    if (!value.HasValue) {
                        uniformValues.Add((note, null));
                        continue;
                    }
                    var values = note.GetExpressionNoteHas(project, track, abbr);
                    if (values.Length == 0) {
                        values = [note.phonemeExpressions.FirstOrDefault(e => e.abbr == abbr && e.index == 0)?.value];
                    }
                    for (int j = 0; j < values.Length; j++) {
                        float shifted = Math.Clamp((values[j] ?? descriptor.CustomDefaultValue) + delta,
                            descriptor.min, descriptor.max);
                        values[j] = shifted == descriptor.CustomDefaultValue ? null : shifted;
                    }
                    if (values.All(v => v == values[0])) {
                        uniformValues.Add((note, values[0]));
                    } else {
                        commands.Add(new SetNoteExpressionCommand(project, track, part, note, abbr, values));
                    }
                }
            }
            if (curve != null && edited != null && (!curve.xs.SequenceEqual(edited.xs) || !curve.ys.SequenceEqual(edited.ys))) {
                commands.Insert(0, new MergedSetCurveCommand(project, part, abbr,
                    curve.xs.ToArray(), curve.ys.ToArray(), edited.xs.ToArray(), edited.ys.ToArray()));
            }
            foreach (var group in uniformValues.GroupBy(item => item.value)) {
                commands.Add(new SetNotesSameExpressionCommand(project, track, part, group.Select(item => item.note), abbr, group.Key));
            }
            return commands;
        }
    }
}

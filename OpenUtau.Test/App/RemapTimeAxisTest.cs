#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App {
    /// <summary>
    /// Tests for the tempo remap helpers backing MainWindowViewModel.RemapTimeAxis (#2647):
    /// "Adjust Tempo (Preserve Timing)" must move expression curve samples together with the
    /// notes, keeping their absolute position in ms, and must preserve the masked curve's
    /// grid/run invariants.
    /// </summary>
    public class RemapTimeAxisTest {
        /// <summary>A standalone time axis with a single constant tempo at tick 0 (resolution 480).</summary>
        private static TimeAxis MakeAxis(double bpm) {
            var project = new UProject();
            project.tempos[0].bpm = bpm;
            project.timeAxis.BuildSegments(project);
            return project.timeAxis;
        }

        /// <summary>The remapped position must land within one tick of the same absolute time (ms).</summary>
        private static void AssertSameMs(TimeAxis old, TimeAxis @new, int oldTick, int newTick) {
            Assert.True(Math.Abs(old.TickPosToMsPos(oldTick) - @new.TickPosToMsPos(newTick)) <= 1.0,
                $"ms mismatch between tick {oldTick} (old) and tick {newTick} (new)");
        }

        [Fact]
        public void RemapCurveXs_DoublesTicks_WhenTempoDoubles() {
            var old = MakeAxis(120);
            var @new = MakeAxis(240);
            var xs = new[] { 0, 5, 240, 480, 960 };
            var remapped = MainWindowViewModel.RemapCurveXs(xs, 0, 0, old, @new);
            Assert.Equal(new[] { 0, 10, 480, 960, 1920 }, remapped);
            foreach (var pair in xs.Zip(remapped)) {
                AssertSameMs(old, @new, pair.First, pair.Second);
            }
        }

        [Fact]
        public void RemapCurveXs_IdentityAxis_LeavesSamplesUnchanged() {
            var axis = MakeAxis(120);
            var xs = new[] { 0, 5, 100, 485 };
            Assert.Equal(xs, MainWindowViewModel.RemapCurveXs(xs, 0, 0, axis, axis));
        }

        [Fact]
        public void RemapCurveXs_AccountsForPartStartOffset() {
            var old = MakeAxis(120);
            var @new = MakeAxis(240);
            // A part sitting at tick 480 on the old axis starts at tick 960 on the new one.
            // Sample at part-relative 5 (absolute 485, 505.21ms) lands at absolute 970 => relative 10;
            // sample at part-relative 480 (absolute 960, exactly 1s) lands at absolute 1920 => relative 960.
            var remapped = MainWindowViewModel.RemapCurveXs(new[] { 5, 480 }, 480, 960, old, @new);
            Assert.Equal(new[] { 10, 960 }, remapped);
            AssertSameMs(old, @new, 485, 970);
            AssertSameMs(old, @new, 960, 1920);
        }

        [Fact]
        public void RemapMaskedCurve_PreservesValuesAndGridInvariant() {
            var old = MakeAxis(120);
            var @new = MakeAxis(100);
            var curve = new MaskedCurveDoc("dyn", ImmutableArray.Create(
                new MaskedRunDoc(0, ImmutableArray.Create(0f, 50f, 100f)), // ticks 0, 5, 10
                new MaskedRunDoc(100, ImmutableArray.Create(20f))));        // tick 100
            var remapped = MainWindowViewModel.RemapMaskedCurve(curve, 0, 0, old, @new);
            // 120 -> 100 bpm stretches ticks by 1.2x; remapped samples stay on the 5-tick grid.
            foreach (var run in remapped.Runs) {
                Assert.Equal(0, run.X % CurveDoc.Interval);
            }
            // Old ticks 0/5/10 -> new 0/5/10 (5.21ms*0.8 -> 4.17 snapped to 5, 10.42ms*0.8 -> 8.33 snapped to 10),
            // old tick 100 -> new 85 (104.17ms*0.8 -> 83.33 snapped to 85). Values are carried over verbatim.
            Assert.Equal(new[] { 0, 85 }, remapped.Runs.Select(r => r.X).ToArray());
            Assert.Equal(new[] { 0f, 50f, 100f }, remapped.Runs[0].Ys.ToArray());
            Assert.Equal(new[] { 20f }, remapped.Runs[1].Ys.ToArray());
            Assert.True(remapped.TrySample(5, out var v5) && v5 == 50f);
            Assert.True(remapped.TrySample(10, out var v10) && v10 == 100f);
            Assert.True(remapped.TrySample(85, out var v85) && v85 == 20f);
        }

        [Fact]
        public void RemapMaskedCurve_IdentityAxis_LeavesRunsUnchanged() {
            var axis = MakeAxis(120);
            var curve = new MaskedCurveDoc("dyn", ImmutableArray.Create(
                new MaskedRunDoc(0, ImmutableArray.Create(0f, 50f)),
                new MaskedRunDoc(100, ImmutableArray.Create(20f))));
            var remapped = MainWindowViewModel.RemapMaskedCurve(curve, 0, 0, axis, axis);
            // MaskedRunDoc has no value equality for its ImmutableArray Ys; compare structurally.
            Assert.Equal(curve.Runs.Length, remapped.Runs.Length);
            for (int i = 0; i < curve.Runs.Length; i++) {
                Assert.Equal(curve.Runs[i].X, remapped.Runs[i].X);
                Assert.Equal(curve.Runs[i].Ys.ToArray(), remapped.Runs[i].Ys.ToArray());
            }
        }
    }
}
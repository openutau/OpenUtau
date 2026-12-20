using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class PreferencesOnnxTest {
        [Fact]
        public void RenderingTabShowsDefaultAndRegisteredOnnxWorkloadsInSingleRows() {
            HeadlessUi.Run(() => {
                MainWindowTest.InitCore();
                HeadlessUi.Errors.Clear();

                // The view model saves every change, on macOS and Linux to the user's own file.
                string prefsPath = PathManager.Inst.PrefsFilePath;
                byte[]? origFile = File.Exists(prefsPath) ? File.ReadAllBytes(prefsPath) : null;
                bool origRestartPending = PreferencesViewModel.OnnxRestartPending;
                PreferencesViewModel.OnnxRestartPending = false;
                string origRunner = Preferences.Default.OnnxRunner;
                int origGpu = Preferences.Default.OnnxGpu;
                var origWorkloads = Preferences.Default.OnnxWorkloads;

                Preferences.Default.OnnxRunner = Onnx.CpuRunner;
                Preferences.Default.OnnxGpu = 0;
                // A saved runner this machine doesn't have.
                Preferences.Default.OnnxWorkloads = new Dictionary<string, Preferences.OnnxWorkloadConfig> {
                    ["some"] = new Preferences.OnnxWorkloadConfig { Enabled = true, Runner = "CoreML", DeviceId = 1 },
                };

                var vm = new PreferencesViewModel();
                var dialog = new PreferencesDialog { DataContext = vm };
                try {
                    dialog.Show();
                    var drawer = dialog.FindControl<ListBox>("DrawerList");
                    Assert.NotNull(drawer);
                    drawer!.SelectedIndex = 4; // Rendering tab
                    HeadlessUi.Flush();

                    Assert.True(vm.OnnxWorkloadRows.Count >= 11);
                    var defaultRow = vm.OnnxWorkloadRows[0];
                    Assert.True(defaultRow.IsDefault);
                    Assert.True(defaultRow.IsControlsEnabled);

                    var hnsepRow = vm.OnnxWorkloadRows.First(r => r.WorkloadId == "hnsep");
                    var rmvpeRow = vm.OnnxWorkloadRows.First(r => r.WorkloadId == "rmvpe");
                    var vogenRow = vm.OnnxWorkloadRows.First(r => r.WorkloadId == "vogen");

                    Assert.False(hnsepRow.IsOverrideEnabled);
                    Assert.False(hnsepRow.IsControlsEnabled);
                    // DefaultToCpu workloads start with switch Off and default to CPU.
                    Assert.False(rmvpeRow.IsOverrideEnabled);
                    Assert.False(rmvpeRow.IsControlsEnabled);
                    Assert.Equal(Onnx.CpuRunner, rmvpeRow.SelectedRunner);
                    Assert.False(vogenRow.IsOverrideEnabled);
                    Assert.False(vogenRow.IsControlsEnabled);
                    Assert.Equal(Onnx.CpuRunner, vogenRow.SelectedRunner);

                    // Opening the dialog changes nothing. Changing a workload or default row highlights the restart notice.
                    Assert.False(vm.OnnxSettingsChanged);
                    var runners = defaultRow.RunnerOptions;
                    if (runners.Count > 1) {
                        string gpuRunner = runners.First(r => r != Onnx.CpuRunner);
                        defaultRow.SelectedRunner = gpuRunner;
                        HeadlessUi.Flush();

                        // Standard Off row mirrors Default; DefaultToCpu Off row stays on CPU.
                        Assert.Equal(gpuRunner, hnsepRow.SelectedRunner);
                        Assert.Equal(Onnx.CpuRunner, rmvpeRow.SelectedRunner);
                        Assert.False(rmvpeRow.IsOverrideEnabled);
                        Assert.True(vm.OnnxSettingsChanged);

                        // Turning RMVPE On lets it override to GPU; turning it Off reverts to CPU.
                        rmvpeRow.IsOverrideEnabled = true;
                        rmvpeRow.SelectedRunner = gpuRunner;
                        HeadlessUi.Flush();
                        Assert.Equal(gpuRunner, rmvpeRow.SelectedRunner);
                        Assert.True(Preferences.Default.OnnxWorkloads.TryGetValue("rmvpe", out var rmvpeOn));
                        Assert.True(rmvpeOn!.Enabled);
                        Assert.Equal(gpuRunner, rmvpeOn.Runner);

                        rmvpeRow.IsOverrideEnabled = false;
                        HeadlessUi.Flush();
                        Assert.Equal(Onnx.CpuRunner, rmvpeRow.SelectedRunner);
                        Assert.False(Preferences.Default.OnnxWorkloads["rmvpe"].Enabled);
                    } else {
                        hnsepRow.IsOverrideEnabled = true;
                        HeadlessUi.Flush();
                        Assert.True(hnsepRow.IsControlsEnabled);
                        Assert.True(vm.OnnxSettingsChanged);
                    }

                    // Verify the restart TextBlock has the "changed" class applied.
                    var changedRestartNotice = dialog.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .FirstOrDefault(t => t.Classes.Contains("restart") && t.Classes.Contains("changed"));
                    Assert.NotNull(changedRestartNotice);

                    // An unavailable runner shows as CPU, and switching the row off and on keeps it saved.
                    var someRow = vm.OnnxWorkloadRows.First(r => r.WorkloadId == "some");
                    Assert.Equal(Onnx.CpuRunner, someRow.SelectedRunner);
                    someRow.IsOverrideEnabled = false;
                    someRow.IsOverrideEnabled = true;
                    HeadlessUi.Flush();
                    Assert.Equal(Onnx.CpuRunner, someRow.SelectedRunner);
                    Assert.Equal("CoreML", Preferences.Default.OnnxWorkloads["some"].Runner);
                    Assert.Equal(1, Preferences.Default.OnnxWorkloads["some"].DeviceId);

                    HeadlessUi.SaveScreenshot(dialog, "PreferencesOnnxRendering");

                    var errors = HeadlessUi.Errors.Snapshot();
                    Assert.True(errors.Count == 0, "Errors reported:\n" + string.Join("\n", errors));
                } finally {
                    dialog.Close();
                    Preferences.Default.OnnxRunner = origRunner;
                    Preferences.Default.OnnxGpu = origGpu;
                    Preferences.Default.OnnxWorkloads = origWorkloads;
                    PreferencesViewModel.OnnxRestartPending = origRestartPending;
                    if (origFile != null) {
                        File.WriteAllBytes(prefsPath, origFile);
                    } else {
                        File.Delete(prefsPath);
                    }
                }
            });
        }

        [Fact]
        public void RowsFollowDefaultAndKeepTheirOwnGpuOverride() {
            // Made-up backends and devices, so this runs the same on machines without a GPU.
            HeadlessUi.Run(() => {
                string prefsPath = PathManager.Inst.PrefsFilePath;
                byte[]? origFile = File.Exists(prefsPath) ? File.ReadAllBytes(prefsPath) : null;
                string origRunner = Preferences.Default.OnnxRunner;
                int origGpu = Preferences.Default.OnnxGpu;
                var origWorkloads = Preferences.Default.OnnxWorkloads;
                try {
                    Preferences.Default.OnnxRunner = Onnx.CpuRunner;
                    Preferences.Default.OnnxGpu = 0;
                    Preferences.Default.OnnxWorkloads = new Dictionary<string, Preferences.OnnxWorkloadConfig>();
                    var runners = new[] { Onnx.CpuRunner, Onnx.CudaRunner };
                    var gpus = new[] { new GpuInfo { deviceId = 0 }, new GpuInfo { deviceId = 1 } };
                    IReadOnlyList<GpuInfo> GetDevices(string runner) =>
                        runner == Onnx.CudaRunner ? gpus : Array.Empty<GpuInfo>();
                    var defaultRow = OnnxWorkloadRowViewModel.CreateDefault(runners, GetDevices, null);
                    var row = OnnxWorkloadRowViewModel.CreateWorkload(
                        new OnnxWorkloadDescriptor("test.gpu", "Test"), runners, GetDevices, defaultRow, null);
                    var cpuRow = OnnxWorkloadRowViewModel.CreateWorkload(
                        new OnnxWorkloadDescriptor("test.cpu", "Test CPU", DefaultToCpu: true), runners, GetDevices, defaultRow, null);

                    defaultRow.SelectedRunner = Onnx.CudaRunner;
                    defaultRow.SelectedDevice = gpus[1];
                    row.SyncFromDefault(defaultRow);
                    cpuRow.SyncFromDefault(defaultRow);
                    Assert.Equal(Onnx.CudaRunner, Preferences.Default.OnnxRunner);
                    Assert.Equal(1, Preferences.Default.OnnxGpu);
                    Assert.Equal((Onnx.CudaRunner, gpus[1]), (row.SelectedRunner, row.SelectedDevice));
                    Assert.Equal((Onnx.CpuRunner, (GpuInfo?)null), (cpuRow.SelectedRunner, cpuRow.SelectedDevice));
                    Assert.Empty(Preferences.Default.OnnxWorkloads);

                    // An override starts from the Default row, and survives being switched off and on.
                    row.IsOverrideEnabled = true;
                    Assert.Equal(gpus[1], row.SelectedDevice);
                    row.SelectedDevice = gpus[0];
                    row.IsOverrideEnabled = false;
                    Assert.Equal(gpus[1], row.SelectedDevice);
                    row.IsOverrideEnabled = true;
                    Assert.Equal((Onnx.CudaRunner, gpus[0]), (row.SelectedRunner, row.SelectedDevice));
                    var saved = Preferences.Default.OnnxWorkloads["test.gpu"];
                    Assert.Equal((true, Onnx.CudaRunner, 0), (saved.Enabled, saved.Runner, saved.DeviceId));
                } finally {
                    Preferences.Default.OnnxRunner = origRunner;
                    Preferences.Default.OnnxGpu = origGpu;
                    Preferences.Default.OnnxWorkloads = origWorkloads;
                    if (origFile != null) {
                        File.WriteAllBytes(prefsPath, origFile);
                    } else {
                        File.Delete(prefsPath);
                    }
                }
            });
        }
    }
}

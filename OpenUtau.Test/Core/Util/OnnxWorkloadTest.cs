using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace OpenUtau.Core.Util {
    [Collection("OnnxWorkloadRegistry")]
    public class OnnxWorkloadTest : IDisposable {
        public OnnxWorkloadTest() {
            OnnxWorkloadRegistry.ResetForTesting();
        }

        public void Dispose() {
            OnnxWorkloadRegistry.ResetForTesting();
        }

        private static IReadOnlyList<GpuInfo> MakeDevices(params int[] ids) {
            return ids.Select(id => new GpuInfo { deviceId = id, description = $"GPU {id}" }).ToList();
        }

        [Fact]
        public void CoreAssemblyAutoRegistersExpectedWorkloadsInAlphabeticalOrder() {
            var workloads = OnnxWorkloadRegistry.GetAll();
            var ids = workloads.Select(w => w.Id).ToArray();

            string[] expectedIds = {
                "diffsinger.acoustic",
                "diffsinger.pitch",
                "diffsinger.variance",
                "diffsinger.vocoder",
                "game",
                "hifisampler",
                "hnsep",
                "rmvpe",
                "some",
                "vogen",
            };
            foreach (var expected in expectedIds) {
                Assert.Contains(expected, ids);
            }

            // Sorted alphabetically by FallbackName (then Id).
            var sortedNames = workloads
                .OrderBy(w => w.FallbackName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(w => w.Id, StringComparer.Ordinal)
                .Select(w => w.Id)
                .ToArray();
            Assert.Equal(sortedNames, ids);

            Assert.True(OnnxWorkloadRegistry.TryGet("rmvpe", out var rmvpe));
            Assert.True(rmvpe!.DefaultToCpu);

            Assert.True(OnnxWorkloadRegistry.TryGet("vogen", out var vogen));
            Assert.True(vogen!.DefaultToCpu);

            Assert.True(OnnxWorkloadRegistry.TryGet("hifisampler", out var hifi));
            Assert.False(hifi!.DefaultToCpu);
            Assert.True(hifi.AllowSpinning);

            Assert.True(OnnxWorkloadRegistry.TryGet("diffsinger.acoustic", out var dsAcoustic));
            Assert.False(dsAcoustic!.DefaultToCpu);
        }

        [Fact]
        public void ImperativeRegistrationIsIdempotentAndRaisesEventOnce() {
            OnnxWorkloadRegistry.ResetForTesting(skipCoreAutoScan: true);
            int eventCount = 0;
            void Handler() => eventCount++;
            OnnxWorkloadRegistry.WorkloadsChanged += Handler;
            try {
                var first = OnnxWorkloadRegistry.Register(new OnnxWorkloadDescriptor(
                    Id: "plugin.custom",
                    FallbackName: "Custom Plugin",
                    DefaultToCpu: true));
                var duplicate = OnnxWorkloadRegistry.Register(new OnnxWorkloadDescriptor(
                    Id: "plugin.custom",
                    FallbackName: "Different Name",
                    DefaultToCpu: false));

                Assert.Equal(1, eventCount);
                Assert.Equal("Custom Plugin", first.FallbackName);
                Assert.Equal(first, duplicate);
                Assert.Single(OnnxWorkloadRegistry.GetAll());
            } finally {
                OnnxWorkloadRegistry.WorkloadsChanged -= Handler;
            }
        }

        [Fact]
        public void GetOrAutoRegisterCreatesFallbackDescriptorWithDefaultToCpu() {
            OnnxWorkloadRegistry.ResetForTesting(skipCoreAutoScan: true);
            var desc = OnnxWorkloadRegistry.GetOrAutoRegister("adhoc.model", defaultToCpu: true);

            Assert.Equal("adhoc.model", desc.Id);
            Assert.Equal("adhoc.model", desc.FallbackName);
            Assert.True(desc.DefaultToCpu);
            Assert.True(OnnxWorkloadRegistry.TryGet("adhoc.model", out var fetched));
            Assert.Equal(desc, fetched);
        }

        [Fact]
        public void ResolveTargetFollowsDefaultWhenUnconfiguredOrDisabled() {
            var runners = new[] { Onnx.CpuRunner, Onnx.DirectMlRunner };
            IReadOnlyList<GpuInfo> GetDevices(string r) =>
                r == Onnx.DirectMlRunner ? MakeDevices(0, 2) : Array.Empty<GpuInfo>();
            var standard = new OnnxWorkloadDescriptor("hnsep", "HNSEP", DefaultToCpu: false);

            // Unconfigured inherits Default.
            var unconfigured = Onnx.ResolveTarget(
                runners, GetDevices, Onnx.DirectMlRunner, 2,
                new Dictionary<string, Preferences.OnnxWorkloadConfig>(),
                "hnsep", standard);
            Assert.Equal(new OnnxResolvedTarget(Onnx.DirectMlRunner, 2), unconfigured);

            // Explicitly disabled inherits Default even if saved Runner differs.
            var disabled = Onnx.ResolveTarget(
                runners, GetDevices, Onnx.DirectMlRunner, 2,
                new Dictionary<string, Preferences.OnnxWorkloadConfig> {
                    ["hnsep"] = new Preferences.OnnxWorkloadConfig {
                        Enabled = false,
                        Runner = Onnx.CpuRunner,
                        DeviceId = 0,
                    },
                },
                "hnsep", standard);
            Assert.Equal(new OnnxResolvedTarget(Onnx.DirectMlRunner, 2), disabled);
        }

        [Fact]
        public void ResolveTargetHonorsEnabledOverrideAndDeviceFallback() {
            var runners = new[] { Onnx.CpuRunner, Onnx.CudaRunner };
            IReadOnlyList<GpuInfo> GetDevices(string r) =>
                r == Onnx.CudaRunner ? MakeDevices(0, 1) : Array.Empty<GpuInfo>();
            var standard = new OnnxWorkloadDescriptor("diffsinger.vocoder", "DiffSinger Vocoder");

            // Default is CPU, workload overrides to CUDA device 1.
            var overridden = Onnx.ResolveTarget(
                runners, GetDevices, Onnx.CpuRunner, 0,
                new Dictionary<string, Preferences.OnnxWorkloadConfig> {
                    ["diffsinger.vocoder"] = new Preferences.OnnxWorkloadConfig {
                        Enabled = true,
                        Runner = Onnx.CudaRunner,
                        DeviceId = 1,
                    },
                },
                "diffsinger.vocoder", standard);
            Assert.Equal(new OnnxResolvedTarget(Onnx.CudaRunner, 1), overridden);

            // Non-existent device ID falls back to first available device.
            var fallbackDevice = Onnx.ResolveTarget(
                runners, GetDevices, Onnx.CpuRunner, 0,
                new Dictionary<string, Preferences.OnnxWorkloadConfig> {
                    ["diffsinger.vocoder"] = new Preferences.OnnxWorkloadConfig {
                        Enabled = true,
                        Runner = Onnx.CudaRunner,
                        DeviceId = 99,
                    },
                },
                "diffsinger.vocoder", standard);
            Assert.Equal(new OnnxResolvedTarget(Onnx.CudaRunner, 0), fallbackDevice);

            // Dropped/unavailable runner falls back to CPU.
            var droppedRunner = Onnx.ResolveTarget(
                runners, GetDevices, Onnx.CpuRunner, 0,
                new Dictionary<string, Preferences.OnnxWorkloadConfig> {
                    ["diffsinger.vocoder"] = new Preferences.OnnxWorkloadConfig {
                        Enabled = true,
                        Runner = "CoreML",
                        DeviceId = 1,
                    },
                },
                "diffsinger.vocoder", standard);
            Assert.Equal(new OnnxResolvedTarget(Onnx.CpuRunner, 0), droppedRunner);
        }

        [Fact]
        public void ResolveTargetHonorsDefaultToCpuWhenOffAndAllowsOverrideWhenOn() {
            var runners = new[] { Onnx.CpuRunner, Onnx.DirectMlRunner };
            IReadOnlyList<GpuInfo> GetDevices(string r) =>
                r == Onnx.DirectMlRunner ? MakeDevices(0, 1) : Array.Empty<GpuInfo>();
            var cpuDefault = new OnnxWorkloadDescriptor("rmvpe", "RMVPE", DefaultToCpu: true);

            // Unconfigured stays on CPU even when Default row is DirectML.
            var unconfigured = Onnx.ResolveTarget(
                runners, GetDevices, Onnx.DirectMlRunner, 1,
                new Dictionary<string, Preferences.OnnxWorkloadConfig>(),
                "rmvpe", cpuDefault);
            Assert.Equal(new OnnxResolvedTarget(Onnx.CpuRunner, 0), unconfigured);

            // Switch Off (Enabled = false) still resolves to CPU even if Default row is DirectML
            // and a previous GPU override was saved.
            var switchOff = Onnx.ResolveTarget(
                runners, GetDevices, Onnx.DirectMlRunner, 1,
                new Dictionary<string, Preferences.OnnxWorkloadConfig> {
                    ["rmvpe"] = new Preferences.OnnxWorkloadConfig {
                        Enabled = false,
                        Runner = Onnx.DirectMlRunner,
                        DeviceId = 1,
                    },
                },
                "rmvpe", cpuDefault);
            Assert.Equal(new OnnxResolvedTarget(Onnx.CpuRunner, 0), switchOff);

            // Switch On (Enabled = true) uses the chosen GPU override.
            var gpuOverride = Onnx.ResolveTarget(
                runners, GetDevices, Onnx.CpuRunner, 0,
                new Dictionary<string, Preferences.OnnxWorkloadConfig> {
                    ["rmvpe"] = new Preferences.OnnxWorkloadConfig {
                        Enabled = true,
                        Runner = Onnx.DirectMlRunner,
                        DeviceId = 1,
                    },
                },
                "rmvpe", cpuDefault);
            Assert.Equal(new OnnxResolvedTarget(Onnx.DirectMlRunner, 1), gpuOverride);
        }

        [Theory]
        [InlineData(Onnx.CpuRunner, false)]
        [InlineData(Onnx.NnapiRunner, false)]
        [InlineData(Onnx.DirectMlRunner, true)]
        [InlineData(Onnx.CudaRunner, true)]
        [InlineData(Onnx.WebGpuRunner, true)]
        public void BackendSupportsDeviceSelectionMatchesExpected(string runner, bool expected) {
            Assert.Equal(expected, Onnx.BackendSupportsDeviceSelection(runner));
        }

        [Fact]
        public void PreferencesRoundTripAndSanitizationPreserveCompatibility() {
            // Legacy JSON without OnnxWorkloads deserializes cleanly.
            var legacy = Json.Deserialize<Preferences.SerializablePreferences>(
                """{"OnnxRunner":"DirectML","OnnxGpu":1}""");
            Assert.NotNull(legacy);
            Assert.Equal("DirectML", legacy!.OnnxRunner);
            Assert.Equal(1, legacy.OnnxGpu);
            Assert.NotNull(legacy.OnnxWorkloads);
            Assert.Empty(legacy.OnnxWorkloads);

            // Round-trip with both enabled and disabled overrides + unknown plugin workload.
            legacy.OnnxWorkloads["rmvpe"] = new Preferences.OnnxWorkloadConfig {
                Enabled = false,
                Runner = Onnx.CpuRunner,
                DeviceId = 0,
            };
            legacy.OnnxWorkloads["plugin.future"] = new Preferences.OnnxWorkloadConfig {
                Enabled = true,
                Runner = "CoreML",
                DeviceId = 2,
            };
            string json = Json.Serialize(legacy, Json.WriteIndentedOptions);
            var reloaded = Json.Deserialize<Preferences.SerializablePreferences>(json);
            Assert.NotNull(reloaded);
            Assert.Equal(2, reloaded!.OnnxWorkloads.Count);

            // Sanitization drops broken entries, but keeps unknown plugin IDs and runners that aren't available now.
            reloaded.OnnxWorkloads["broken"] = null!;
            reloaded.SanitizeOnnxWorkloads();
            Assert.False(reloaded.OnnxWorkloads.ContainsKey("broken"));
            Assert.True(reloaded.OnnxWorkloads["plugin.future"].Enabled);
            Assert.Equal("CoreML", reloaded.OnnxWorkloads["plugin.future"].Runner);
            Assert.Equal(2, reloaded.OnnxWorkloads["plugin.future"].DeviceId);
            Assert.False(reloaded.OnnxWorkloads["rmvpe"].Enabled);

            // Render threads may be looping over the dictionary, so setting an entry replaces it.
            var before = reloaded.OnnxWorkloads;
            reloaded.SetOnnxWorkload("hnsep", new Preferences.OnnxWorkloadConfig { Enabled = true });
            Assert.False(before.ContainsKey("hnsep"));
            Assert.True(reloaded.OnnxWorkloads["hnsep"].Enabled);
            Assert.Equal(3, reloaded.OnnxWorkloads.Count);
        }
    }
}

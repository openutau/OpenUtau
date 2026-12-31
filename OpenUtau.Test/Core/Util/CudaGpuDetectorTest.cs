using System.Collections.Generic;
using System.Linq;
#if ONNXRUNTIME_CUDA_LEGACY
using System.Runtime.InteropServices;
using System.Threading.Tasks;
#endif
using Xunit;

namespace OpenUtau.Core.Util {
    public class CudaGpuDetectorTest {
        [Theory]
        [InlineData(12080, true)]
        [InlineData(12090, true)]
        [InlineData(13000, true)]
        [InlineData(12070, false)]
        [InlineData(12000, false)]
        [InlineData(11080, false)]
        public void DriverMustSupportCuda128(int version, bool expected) {
            Assert.Equal(expected, CudaGpuDetector.IsDriverVersionSupported(version, 12, 8));
        }

        [Fact]
        public void DriverCheckDefaultsToCuda12() {
            Assert.True(CudaGpuDetector.IsDriverVersionSupported(12000, 12, 0));
            Assert.False(CudaGpuDetector.IsDriverVersionSupported(11080, 12, 0));
        }

        static List<GpuInfo> Devices(params int[] ids) {
            var list = new List<GpuInfo>();
            foreach (var id in ids) {
                list.Add(new GpuInfo { deviceId = id });
            }
            return list;
        }

        [Fact]
        public void KnownDeviceIsKept() {
            Assert.Equal(1, CudaGpuDetector.ResolveDeviceId(Devices(0, 1), 1));
        }

        [Fact]
        public void DirectMlAdapterIndexFallsBackToTheFirstCudaDevice() {
            Assert.Equal(0, CudaGpuDetector.ResolveDeviceId(Devices(0), 1));
        }

#if !ONNXRUNTIME_CUDA_LEGACY
        [Fact]
        public void QueriesAnswerFromTheSingleProbe() {
            // Whatever this machine has, the answers must come from the one snapshot rather than
            // from a fresh native call per question.
            var probe = CudaGpuDetector.Status;
            Assert.Same(probe, CudaGpuDetector.Status);
            Assert.Equal(probe.DriverPresent, CudaGpuDetector.IsCudaAvailable(0, 0));
            Assert.Equal(probe.DriverPresent, CudaGpuDetector.IsCudaAvailable(12, 8));
            Assert.Equal(
                probe.CuDnnPresent && probe.CuDnnVersion / 1000 >= 9,
                CudaGpuDetector.IsCuDnnAvailable());
        }

        [Fact]
        public void DeviceListIsHandedOutAsACopy() {
            var devices = CudaGpuDetector.GetCudaDevices();
            Assert.NotSame(CudaGpuDetector.Status.Devices, devices);
            Assert.Equal(
                CudaGpuDetector.Status.Devices.Select(device => device.deviceId),
                devices.Select(device => device.deviceId));
        }
#endif

        [Fact]
        public void NoDevicesKeepsThePreferenceNonNegative() {
            Assert.Equal(0, CudaGpuDetector.ResolveDeviceId(Devices(), -1));
            Assert.Equal(2, CudaGpuDetector.ResolveDeviceId(Devices(), 2));
        }

#if ONNXRUNTIME_CUDA_LEGACY
        [Theory]
        [InlineData(11080, 11, 8, true)]
        [InlineData(11070, 11, 8, false)]
        [InlineData(12080, 12, 8, true)]
        [InlineData(12070, 12, 8, false)]
        public void RuntimeMustMeetRequiredMinimum(int version, int minMajor, int minMinor, bool expected) {
            Assert.Equal(expected, CudaGpuDetector.IsCudaRuntimeVersionSupported(version, minMajor, minMinor));
        }

        [Theory]
        [InlineData(6, 0, 6, 0, true)]
        [InlineData(6, 1, 6, 0, true)]
        [InlineData(6, 1, 7, 5, false)]
        [InlineData(7, 5, 7, 5, true)]
        [InlineData(8, 0, 7, 5, true)]
        public void DeviceMustMeetSelectedProviderMinimum(
            int major, int minor, int minMajor, int minMinor, bool expected) {
            Assert.Equal(expected, CudaGpuDetector.IsComputeCapabilitySupported(
                major, minor, minMajor, minMinor));
        }

        [Fact]
        public void BuildUsesExpectedLegacyRequirements() {
            Assert.Equal((11, 8), CudaGpuDetector.WindowsCudaRuntimeMinimum);
            Assert.Equal((5, 2), CudaGpuDetector.WindowsComputeCapabilityMinimum);
            Assert.True(CudaGpuDetector.IsSupportedWindowsComputeCapability(5, 2));
            Assert.False(CudaGpuDetector.IsSupportedWindowsComputeCapability(5, 0));
            Assert.True(CudaGpuDetector.IsSupportedWindowsComputeCapability(8, 9));
            // Hopper and Blackwell have no kernel in the ORT 1.15.1 binary.
            Assert.False(CudaGpuDetector.IsSupportedWindowsComputeCapability(9, 0));
            Assert.False(CudaGpuDetector.IsSupportedWindowsComputeCapability(12, 0));
        }

        [Fact]
        public void CoreLoaderProbeReturnsStableStatus() {
            OnnxCoreLoader.Initialize();
            var results = Task.WhenAll(
                Enumerable.Range(0, 4)
                    .Select(_ => Task.Run(() => OnnxCoreLoader.CudaStatus)))
                .GetAwaiter().GetResult();
            Assert.All(results, status => Assert.Same(OnnxCoreLoader.CudaStatus, status));
        }

        [Fact]
        public void UpdaterRidMatchesLegacyVariant() {
            if (!OS.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) {
                return;
            }
            Assert.Equal("win-x64-cuda-legacy", OS.GetUpdaterRid());
        }
#endif
    }
}

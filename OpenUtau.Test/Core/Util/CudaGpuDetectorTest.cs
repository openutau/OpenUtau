using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;

namespace OpenUtau.Core.Util {
    public class CudaGpuDetectorTest {
        [Theory]
        [InlineData(11000, 11, 0, true)]
        [InlineData(11080, 11, 0, true)]
        [InlineData(12000, 11, 8, true)]
        [InlineData(11070, 11, 8, false)]
        [InlineData(12080, 12, 8, true)]
        [InlineData(12090, 12, 8, true)]
        [InlineData(13000, 12, 8, true)]
        [InlineData(12070, 12, 8, false)]
        [InlineData(12000, 12, 8, false)]
        [InlineData(11080, 12, 8, false)]
        public void DriverMustMeetRequestedMinimum(int version, int minMajor, int minMinor, bool expected) {
            Assert.Equal(expected, CudaGpuDetector.IsDriverVersionSupported(version, minMajor, minMinor));
        }

        [Fact]
        public void DriverCheckDefaultsToCuda12() {
            Assert.True(CudaGpuDetector.IsDriverVersionSupported(12000, 12, 0));
            Assert.False(CudaGpuDetector.IsDriverVersionSupported(11080, 12, 0));
        }

        [Theory]
        [InlineData(11080, 11, 8, true)]
        [InlineData(11070, 11, 8, false)]
        [InlineData(12080, 12, 8, true)]
        [InlineData(12070, 12, 8, false)]
        public void RuntimeMustMeetSelectedProviderMinimum(int version, int minMajor, int minMinor, bool expected) {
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

#if ONNXRUNTIME_CUDA
        [Fact]
        public void BuildUsesExpectedWindowsCudaRequirements() {
#if ONNXRUNTIME_CUDA_LEGACY
            Assert.Equal((11, 8), CudaGpuDetector.WindowsCudaRuntimeMinimum);
            Assert.Equal((5, 2), CudaGpuDetector.WindowsComputeCapabilityMinimum);
            Assert.True(CudaGpuDetector.IsSupportedWindowsComputeCapability(5, 2));
            Assert.False(CudaGpuDetector.IsSupportedWindowsComputeCapability(5, 0));
            Assert.True(CudaGpuDetector.IsSupportedWindowsComputeCapability(8, 9));
            // Hopper and Blackwell have no kernel in the ORT 1.15.1 binary.
            Assert.False(CudaGpuDetector.IsSupportedWindowsComputeCapability(9, 0));
            Assert.False(CudaGpuDetector.IsSupportedWindowsComputeCapability(12, 0));
#elif ONNXRUNTIME_CUDA
            Assert.Equal((12, 8), CudaGpuDetector.WindowsCudaRuntimeMinimum);
            Assert.Equal((7, 5), CudaGpuDetector.WindowsComputeCapabilityMinimum);
            Assert.False(CudaGpuDetector.IsSupportedWindowsComputeCapability(6, 1));
            Assert.True(CudaGpuDetector.IsSupportedWindowsComputeCapability(7, 5));
            Assert.True(CudaGpuDetector.IsSupportedWindowsComputeCapability(12, 0));
#endif
        }
#endif

        [Fact]
        public void CoreLoaderProbeMatchesBuildAndReturnsStableStatus() {
            OnnxCoreLoader.Initialize();
#if ONNXRUNTIME_CUDA_LEGACY
            Assert.True(OnnxCoreLoader.IsLegacyCudaBuild);
#else
            Assert.False(OnnxCoreLoader.IsLegacyCudaBuild);
            Assert.False(OnnxCoreLoader.CudaStatus.IsAvailable);
#endif
            var results = Task.WhenAll(
                Enumerable.Range(0, 4)
                    .Select(_ => Task.Run(() => OnnxCoreLoader.CudaStatus)))
                .GetAwaiter().GetResult();
            Assert.All(results, status => Assert.Same(OnnxCoreLoader.CudaStatus, status));
        }

        [Fact]
        public void UpdaterRidMatchesCudaVariant() {
            if (!OS.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) {
                return;
            }
#if ONNXRUNTIME_CUDA_LEGACY
            Assert.Equal("win-x64-cuda-legacy", OS.GetUpdaterRid());
#elif ONNXRUNTIME_CUDA
            Assert.Equal("win-x64-cuda", OS.GetUpdaterRid());
#else
            Assert.Equal("win-x64", OS.GetUpdaterRid());
#endif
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

        [Fact]
        public void NoDevicesKeepsThePreferenceNonNegative() {
            Assert.Equal(0, CudaGpuDetector.ResolveDeviceId(Devices(), -1));
            Assert.Equal(2, CudaGpuDetector.ResolveDeviceId(Devices(), 2));
        }
    }
}

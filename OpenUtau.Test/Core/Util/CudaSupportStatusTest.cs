using System;
using OpenUtau.Core;
using Xunit;

namespace OpenUtau.Core.Util {
    public class CudaSupportStatusTest {
        // The thresholds are build constants (the CUDA build ships the CUDA 11.8 /
        // cuDNN 8 generation, the DirectML build documents the CUDA 12.8 / cuDNN 9
        // requirements), so every assertion derives from them and holds in both
        // configurations.
        private static readonly int DriverAtMin =
            CudaGpuDetector.WindowsMinCudaRuntimeMajor * 1000 + CudaGpuDetector.WindowsMinCudaRuntimeMinor * 10;
        private static readonly int DriverBelowMin =
            (CudaGpuDetector.WindowsMinCudaRuntimeMajor - 1) * 1000 + 80;
        private static readonly long CuDnnAtMin = CudaGpuDetector.WindowsMinCuDnnMajor * 1000;
        private static readonly long CuDnnBelowMin = (CudaGpuDetector.WindowsMinCuDnnMajor - 1) * 1000;
        private static readonly string MissingLibrary =
            CudaGpuDetector.WindowsRuntimeLibraries[0];

        private static CudaSupportStatus Assess(
            int? driverVersion, int? runtimeVersion, long? cuDnnVersion,
            string[] missingLibraries, (int major, int minor) device) {
            return CudaSupportStatus.AssessWindowsRequirements(
                driverVersion,
                runtimeVersion,
                cuDnnVersion,
                missingLibraries,
                new[] { new CudaDeviceCapabilities(0, "Test GPU", device.major, device.minor) });
        }

        [Fact]
        public void MinimallyValidEnvironmentIsAvailable() {
            var status = Assess(
                DriverAtMin, DriverAtMin, CuDnnAtMin,
                Array.Empty<string>(),
                (CudaGpuDetector.WindowsMinComputeCapabilityMajor, CudaGpuDetector.WindowsMinComputeCapabilityMinor));

            Assert.True(status.IsAvailable);
            Assert.Contains("CUDA is available", status.GetSummary());
            Assert.Contains(
                $"driver CUDA support {CudaGpuDetector.WindowsMinCudaRuntimeMajor}.{CudaGpuDetector.WindowsMinCudaRuntimeMinor}",
                status.GetSummary());
        }

        [Fact]
        public void BelowMinimumDriverRuntimeCuDnnAndDeviceAreRejected() {
            var status = Assess(
                DriverBelowMin, DriverBelowMin, CuDnnBelowMin,
                new[] { MissingLibrary },
                (CudaGpuDetector.WindowsMinComputeCapabilityMajor - 1, 8));

            Assert.Contains(status.Issues, issue => issue.Reason == CudaUnavailableReason.DriverTooOld);
            Assert.Contains(status.Issues, issue => issue.Reason == CudaUnavailableReason.RuntimeLibraryMissing);
            Assert.Contains(status.Issues, issue => issue.Reason == CudaUnavailableReason.RuntimeTooOld);
            Assert.Contains(status.Issues, issue => issue.Reason == CudaUnavailableReason.CuDnnTooOld);
            Assert.Contains(status.Issues, issue => issue.Reason == CudaUnavailableReason.NoSupportedDevices);
            Assert.Contains(MissingLibrary, status.GetSummary());
        }

        [Fact]
        public void MissingRuntimeQueryIsReported() {
            var status = CudaSupportStatus.AssessWindowsRequirements(
                DriverAtMin, null, CuDnnAtMin,
                Array.Empty<string>(),
                new[] { new CudaDeviceCapabilities(0, "Test GPU", CudaGpuDetector.WindowsMinComputeCapabilityMajor, CudaGpuDetector.WindowsMinComputeCapabilityMinor) });

            Assert.Contains(status.Issues, issue => issue.Reason == CudaUnavailableReason.RuntimeUnavailable);
        }
    }
}

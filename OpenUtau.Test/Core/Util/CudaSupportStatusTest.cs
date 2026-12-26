using System;
using OpenUtau.Core;
using Xunit;

namespace OpenUtau.Core.Util {
    public class CudaSupportStatusTest {
        // The thresholds are build constants (the legacy CUDA build ships the CUDA 11.8 /
        // cuDNN 8 generation, the modern CUDA and DirectML builds document the CUDA 12.8 /
        // cuDNN 9 requirements), so every assertion derives from them and holds in every
        // configuration.
        private static readonly int DriverAtMin =
            CudaGpuDetector.WindowsMinCudaRuntimeMajor * 1000 + CudaGpuDetector.WindowsMinCudaRuntimeMinor * 10;
        private static readonly int DriverBelowMin =
            (CudaGpuDetector.WindowsMinCudaRuntimeMajor - 1) * 1000 + 80;
        // cuDNN 8 reports major*1000+minor*100+patch, cuDNN 9 reports major*10000+...
        private static long RawCuDnn(int major, int minor = 0) =>
            major >= 9 ? major * 10000L + minor * 100 : major * 1000L + minor * 100;
        private static readonly long CuDnnAtMin = RawCuDnn(CudaGpuDetector.WindowsMinCuDnnMajor);
        private static readonly long CuDnnBelowMin = RawCuDnn(CudaGpuDetector.WindowsMinCuDnnMajor - 1);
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

        [Theory]
        [InlineData(8000L, 8)]
        [InlineData(8907L, 8)]
        [InlineData(90000L, 9)]
        [InlineData(90100L, 9)]
        public void CuDnnMajorParsingHandlesCuDnn8And9Encodings(long raw, int expected) {
            Assert.Equal(expected, CudaGpuDetector.GetCuDnnMajorVersion(raw));
        }

        [Fact]
        public void UnavailableStatusReportsTheSingleProvidedReason() {
            var status = CudaSupportStatus.Unavailable(
                CudaUnavailableReason.CoreFilesMissing, "not part of this build");

            Assert.False(status.IsAvailable);
            Assert.Single(status.Issues);
            Assert.Equal(CudaUnavailableReason.CoreFilesMissing, status.Issues[0].Reason);
        }
    }
}

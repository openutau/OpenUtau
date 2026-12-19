using System;
using OpenUtau.Core;
using Xunit;

namespace OpenUtau.Core.Util {
    public class CudaSupportStatusTest {
        private static CudaSupportStatus Assess(long cuDnnVersion, int computeMajor, int computeMinor) =>
            CudaSupportStatus.AssessWindowsRequirements(
                12080,
                12080,
                cuDnnVersion,
                Array.Empty<string>(),
                new[] { new CudaDeviceCapabilities(0, "Test GPU", computeMajor, computeMinor) });

        [Fact]
        public void SupportsPascalAndCuda128WithCuDnn9() {
            var status = Assess(90100, 6, 1);

            Assert.True(status.IsAvailable);
            Assert.Contains("cuDNN 9.1.0", status.GetSummary());
        }

        [Fact]
        public void RejectsMaxwellAndCuDnn8() {
            var oldCuDnn = Assess(8907, 6, 1);
            var maxwell = Assess(90100, 5, 2);

            Assert.Contains(oldCuDnn.Issues, issue => issue.Reason == CudaUnavailableReason.CuDnnTooOld);
            Assert.Contains(maxwell.Issues, issue => issue.Reason == CudaUnavailableReason.NoSupportedDevices);
        }

        [Fact]
        public void ReportsMissingRuntimeAndInsufficientDriver() {
            var status = CudaSupportStatus.AssessWindowsRequirements(
                12070,
                12070,
                90100,
                new[] { "cudart64_12.dll" },
                new[] { new CudaDeviceCapabilities(0, "Test GPU", 6, 0) });

            Assert.Contains(status.Issues, issue => issue.Reason == CudaUnavailableReason.DriverTooOld);
            Assert.Contains(status.Issues, issue => issue.Reason == CudaUnavailableReason.RuntimeLibraryMissing);
            Assert.Contains("cudart64_12.dll", status.GetSummary());
        }

        [Theory]
        [InlineData("Auto", true, OnnxCoreKind.CUDA)]
        [InlineData("Auto", false, OnnxCoreKind.DirectML)]
        [InlineData("CUDA", false, OnnxCoreKind.DirectML)]
        [InlineData("DirectML", true, OnnxCoreKind.DirectML)]
        [InlineData("CPU", true, OnnxCoreKind.DirectML)]
        public void ResolvesRequestedCore(string runner, bool cudaAvailable, OnnxCoreKind expected) {
            Assert.Equal(expected, OnnxCoreLoader.ResolveCore(runner, cudaAvailable));
        }
    }
}

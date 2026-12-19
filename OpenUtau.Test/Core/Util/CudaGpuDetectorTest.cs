using System.Collections.Generic;
using Xunit;

namespace OpenUtau.Core.Util {
    public class CudaGpuDetectorTest {
        [Theory]
        [InlineData(11080, 11, 8, true)]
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

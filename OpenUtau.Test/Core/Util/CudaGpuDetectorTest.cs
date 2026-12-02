using System.Collections.Generic;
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

        [Fact]
        public void NoDevicesKeepsThePreferenceNonNegative() {
            Assert.Equal(0, CudaGpuDetector.ResolveDeviceId(Devices(), -1));
            Assert.Equal(2, CudaGpuDetector.ResolveDeviceId(Devices(), 2));
        }
    }
}

using System.Runtime.InteropServices;
using Xunit;

namespace OpenUtau.Core.Util {
    public class OSUpdaterRidTest {
        [Fact]
        public void WindowsX64UpdaterRidMatchesTheBuild() {
            if (!OS.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) {
                return;
            }
#if ONNXRUNTIME_CUDA
            Assert.Equal("win-x64-cuda", OS.GetUpdaterRid());
#else
            Assert.Equal("win-x64", OS.GetUpdaterRid());
#endif
        }
    }
}

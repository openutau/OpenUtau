using System.Runtime.InteropServices;
using Xunit;

namespace OpenUtau.Core.Util {
    public class OSUpdaterRidTest {
        [Fact]
        public void WindowsX64UsesTheUnifiedUpdaterRid() {
            if (!OS.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) {
                return;
            }

            Assert.Equal("win-x64", OS.GetUpdaterRid());
        }
    }
}

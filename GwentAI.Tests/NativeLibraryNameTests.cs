using GwentAI.Native;
using Xunit;

namespace GwentAI.Tests
{
    // The file NativeEngine.Load opens, per platform. cargo names the crate's cdylib
    // libgwent_engine.so on Linux, libgwent_engine.dylib on macOS and gwent_engine.dll on
    // Windows (no lib prefix); scripts/local_session.py NATIVE_LIBRARY and the optional engine build
    // use the same three names. Issue #42.
    public class NativeLibraryNameTests
    {
        [Fact]
        public void LinuxAndMacOsKeepTheirNames()
        {
            Assert.Equal("libgwent_engine.so", NativeLibraryName.For(false, false));
            Assert.Equal("libgwent_engine.dylib", NativeLibraryName.For(false, true));
        }

        [Fact]
        public void WindowsLoadsTheDllCargoBuilds()
        {
            Assert.Equal("gwent_engine.dll", NativeLibraryName.For(true, false));
        }
    }
}

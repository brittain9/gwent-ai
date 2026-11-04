namespace GwentAI.Native
{
    // The engine library's file name, as cargo names the crate's cdylib on each platform. Pure
    // data (no engine call), so the unit tests reach it. scripts/local_session.py NATIVE_LIBRARY
    // and the optional engine build use the same three names.
    public static class NativeLibraryName
    {
        public static string For(bool windows, bool macOS)
        {
            if (windows)
            {
                return "gwent_engine.dll";
            }
            return macOS ? "libgwent_engine.dylib" : "libgwent_engine.so";
        }
    }
}

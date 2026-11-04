using System;
using System.IO;
using System.Security.Cryptography;

namespace GwentAI.Native
{
    // A model the host holds in memory (an embedded net, a parsed evaluator) as the file the
    // engine reads by path (GwSearchAgent). The name is the content's hash, so a path never
    // holds two contents and the engine's cache by path is sound; a writer from another
    // process makes the file whole before it takes its name.
    public static class NativeFiles
    {
        public const string DirectoryVariable = "GWENT_NATIVE_FILES";

        public static string Write(byte[] bytes, string extension)
        {
            string directory = Environment.GetEnvironmentVariable(DirectoryVariable);
            if (string.IsNullOrEmpty(directory))
            {
                directory = Path.Combine(Path.GetTempPath(), "gwent-native-files-" + Environment.UserName);
            }
            Directory.CreateDirectory(directory);
            string name = BitConverter.ToString(MD5.Create().ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            string path = Path.Combine(directory, name + extension);
            if (File.Exists(path))
            {
                return path;
            }
            // Whole before it takes its name; a content-named file is never deleted or replaced,
            // since another process may be reading it. If the name is taken by now, the content is
            // the same and ours is dropped.
            string temporary = path + "." + System.Diagnostics.Process.GetCurrentProcess().Id + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            try
            {
                File.Move(temporary, path);
            }
            catch (IOException)
            {
                File.Delete(temporary);
                if (!File.Exists(path))
                {
                    throw;
                }
            }
            return path;
        }
    }
}

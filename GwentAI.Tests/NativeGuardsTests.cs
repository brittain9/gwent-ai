using System;
using System.IO;
using System.Linq;
using GwentAI.Native;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // Review F1 to F3 of stage C (native-search-review-2026-10-19.md).
    public class NativeGuardsTests
    {
        [Fact]
        public void OnlyTheExactAbiIsAccepted()
        {
            Assert.True(NativeSearchAbi.Accepts(8));
            Assert.False(NativeSearchAbi.Accepts(7));
            Assert.False(NativeSearchAbi.Accepts(9));
            Assert.Equal(8u, NativeSearchAbi.Version);
        }

        [Fact]
        public void ExactCopiesAreRefusedByTheSettingOrTheVariable()
        {
            Assert.Contains(":cx", NativeRefusal.CloneExact(true, null));
            Assert.Contains("GWENT_CLONE_EXACT", NativeRefusal.CloneExact(false, "1"));
            Assert.Null(NativeRefusal.CloneExact(false, null));
            Assert.Null(NativeRefusal.CloneExact(false, "0"));
        }

        [Fact]
        public void ThePriorNumbersTheEngineRejectsAreRefused()
        {
            Assert.Null(NativeRefusal.SearchNumbers(1, 8));
            Assert.Null(NativeRefusal.SearchNumbers(6.7, 0));
            Assert.Contains("temperature", NativeRefusal.SearchNumbers(0, 8));
            Assert.Contains("temperature", NativeRefusal.SearchNumbers(-1, 8));
            Assert.Contains("samples", NativeRefusal.SearchNumbers(1, -1));
        }

        [Fact]
        public void AContentNamedFileIsNeverReplacedOrDeleted()
        {
            string directory = Path.Combine(Path.GetTempPath(), "native-files-test-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable(NativeFiles.DirectoryVariable, directory);
            try
            {
                byte[] bytes = { 1, 2, 3, 4, 5 };
                string first = NativeFiles.Write(bytes, ".pnet");
                // A reader holds the file open: a delete-then-move would fail or break it.
                using (FileStream reader = File.OpenRead(first))
                {
                    DateTime created = File.GetCreationTimeUtc(first);
                    string again = NativeFiles.Write(bytes, ".pnet");
                    Assert.Equal(first, again);
                    Assert.Equal(created, File.GetCreationTimeUtc(first));
                    Assert.Equal(5, reader.Length);
                }
                Assert.Equal(bytes, File.ReadAllBytes(first));
                Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
                Assert.NotEqual(first, NativeFiles.Write(new byte[] { 9 }, ".pnet"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(NativeFiles.DirectoryVariable, null);
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void ALosingWriterDropsItsTemporaryFile()
        {
            string directory = Path.Combine(Path.GetTempPath(), "native-files-test-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable(NativeFiles.DirectoryVariable, directory);
            try
            {
                byte[] bytes = { 7, 7, 7 };
                string path = NativeFiles.Write(bytes, ".json");
                string[] before = Directory.GetFiles(directory);
                Assert.Single(before);
                Assert.Equal(path, before.Single());
            }
            finally
            {
                Environment.SetEnvironmentVariable(NativeFiles.DirectoryVariable, null);
                Directory.Delete(directory, true);
            }
        }
    }
}

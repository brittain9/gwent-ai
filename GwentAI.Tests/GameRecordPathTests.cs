using System;
using System.IO;
using GwentHost;
using Xunit;

namespace GwentAI.Tests
{
    // A search-dump row names its game record by `folder` (from the repository) and `game` (the file name):
    // the repository's folder/game must open the record with no search (GwentHost/GameRecordPath.cs).
    public class GameRecordPathTests : IDisposable
    {
        private readonly string m_Repository = Path.Combine(Path.GetTempPath(), "game-record-path-" + Guid.NewGuid().ToString("N"), "repo");

        public void Dispose()
        {
            string root = Path.GetDirectoryName(m_Repository);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }

        private string Record(params string[] parts)
        {
            string path = Path.Combine(m_Repository, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "{}");
            return path;
        }

        [Fact]
        public void AHumanGameIsNamedFromTheRepository()
        {
            string file = Record("data", "human-games", "20261002-212045-945029828.json");
            Assert.Equal("data/human-games", GameRecordPath.Folder(file));
        }

        [Fact]
        public void AGameNamesItsSessionUnderTheGamesDirectory()
        {
            string file = Record("data", "recorded-games", "example-session", "20261005-031918-1806700617.json");
            Assert.Equal("data/recorded-games/example-session", GameRecordPath.Folder(file));
        }

        [Fact]
        public void TheRowOpensItsRecordByPathAlone()
        {
            string human = Record("data", "human-games", "a.json");
            string session = Record("data", "recorded-games", "s1", "a.json");
            // Two directories share the file name: the folder tells them apart.
            foreach (string file in new[] { human, session })
            {
                string reopened = Path.Combine(GameRecordPath.Repository(Path.GetDirectoryName(file)), GameRecordPath.Folder(file), "a.json");
                Assert.Equal(file, reopened);
                Assert.True(File.Exists(reopened));
            }
        }

        [Fact]
        public void TheRepositoryOfAGamesDirectoryDoesNotDependOnATrailingSeparator()
        {
            Record("data", "recorded-games", "s1", "a.json");
            string directory = Path.Combine(m_Repository, "data", "recorded-games");
            Assert.Equal(m_Repository, GameRecordPath.Repository(directory));
            Assert.Equal(m_Repository, GameRecordPath.Repository(directory + Path.DirectorySeparatorChar));
        }

        [Fact]
        public void TheNearestDataDirectoryAboveTheRecordIsTheOne()
        {
            string nested = Path.Combine(m_Repository, "data", "checkout");
            string file = Path.Combine(nested, "data", "human-games", "a.json");
            Assert.Equal("data/human-games", GameRecordPath.Folder(file));
            Assert.Equal(nested, GameRecordPath.Repository(Path.GetDirectoryName(file)));
        }

        [Fact]
        public void ADirectoryOutsideDataIsRefused()
        {
            string file = Record("games", "a.json");
            Assert.Throws<ArgumentException>(() => GameRecordPath.Folder(file));
            Assert.Throws<ArgumentException>(() => GameRecordPath.Repository(Path.GetDirectoryName(file)));
        }
    }
}

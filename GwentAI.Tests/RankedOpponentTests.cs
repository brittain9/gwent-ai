using System;
using System.IO;
using GwentAI.Practice;
using Newtonsoft.Json;
using Xunit;

namespace GwentAI.Tests
{
    public sealed class RankedOpponentTests
    {
        [Theory]
        [InlineData(1, "rookie", 32, 8)]
        [InlineData(5, "rookie", 32, 8)]
        [InlineData(6, "club", 128, 32)]
        [InlineData(10, "club", 128, 32)]
        [InlineData(11, "veteran", 256, 64)]
        [InlineData(15, "veteran", 256, 64)]
        [InlineData(16, "elite", 1024, 256)]
        [InlineData(21, "elite", 1024, 256)]
        public void TheDisplayedRankSetsTheOpponentBandAndSearchCaps(int rank, string band, int iterations, int mulliganCap)
        {
            RankedOpponent opponent = RankedOpponent.ForRank(rank);

            Assert.Equal(band, opponent.Name);
            Assert.Equal(iterations, opponent.Iterations);
            Assert.Equal(mulliganCap, (int)(opponent.Iterations * RankedOpponent.MulliganScale));
        }

        [Fact]
        public void RankedUsesEligibleDecksForItsOwnBandIndependentlyOfPractice()
        {
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string layers = Path.Combine(directory, "layers.txt");
                File.WriteAllText(layers, "{\"shares\":{\"meta\":1},\"prior\":[\"meta\"],\"aiDecks\":[\"normal only\"]}");
                WriteDeck(directory, "stock starter", "low", source: "client asset example");
                WriteDeck(directory, "club deck", "netdeck");
                WriteDeck(directory, "veteran deck", "meta", "Tier 3");
                WriteDeck(directory, "elite deck", "meta", "Tier 1");
                WriteDeck(directory, "normal only", "meta", "Tier 1");
                WriteDeck(directory, "own deck", "meta", "Tier 1", owner: "player");
                var approved = Roster.RankedDeckNames("{\"folds\":{\"1\":[\"club deck\",\"veteran deck\"],\"2\":[\"elite deck\",\"own deck\"]}}");
                Roster roster = Roster.Load(directory, layers);
                Random random = new Random(1234);

                Assert.Equal("stock starter", roster.DrawRanked(random, "Player", RankedOpponent.ForRank(1), approved).Name);
                Assert.Equal("club deck", roster.DrawRanked(random, "Player", RankedOpponent.ForRank(6), approved).Name);
                Assert.Equal("veteran deck", roster.DrawRanked(random, "Player", RankedOpponent.ForRank(11), approved).Name);
                Assert.Equal("normal only", roster.Draw(random, "Player").Name);
                for (int i = 0; i < 10; i++)
                {
                    Assert.Equal("elite deck", roster.DrawRanked(random, "Player", RankedOpponent.ForRank(21), approved).Name);
                }
                Assert.Null(roster.Draw(random, "Player"));
                Assert.Collection(roster.RankedPrior("Player", approved), deck => Assert.Equal("elite deck", deck.Name),
                    deck => Assert.Equal("veteran deck", deck.Name));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static void WriteDeck(string directory, string name, string kind, string tier = null, string source = null, string owner = null)
        {
            string deck = JsonConvert.SerializeObject(new { name, kind, tier, source, owner, faction = "Monsters" });
            File.WriteAllText(Path.Combine(directory, name + ".json"), deck);
        }
    }
}

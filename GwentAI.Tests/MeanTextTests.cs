using System;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // RootStat.MeanText: a root mean as the decision records print it, the
    // same text on Mono and .NET.
    public class MeanTextTests
    {
        private static RootStat Stat(int visits, double reward)
        {
            return new RootStat { Key = "k", Visits = visits, Reward = reward };
        }

        [Fact]
        public void MidpointsRoundAwayFromZeroAsMonoPrintsThem()
        {
            // .NET's own F3 on the double gives "0.312"; Mono gives "0.313".
            Assert.Equal("0.313", Stat(16, 5).MeanText());
            Assert.Equal("-0.313", Stat(16, -5).MeanText());
        }

        [Fact]
        public void PrintsThreeDecimals()
        {
            Assert.Equal("0.000", Stat(0, 0).MeanText());
            Assert.Equal("1.000", Stat(3, 3).MeanText());
            Assert.Equal("0.667", Stat(3, 2).MeanText());
        }

        // The text the three call sites printed before they shared it.
        [Fact]
        public void MatchesTheRecordsTextOverManyMeans()
        {
            Random random = new Random(7);
            for (int i = 0; i < 10000; i++)
            {
                RootStat stat = Stat(random.Next(1, 5000), random.NextDouble() * 2 - 1);
                stat.Reward *= stat.Visits;
                Assert.Equal($"{Math.Round((decimal)stat.Mean, 3, MidpointRounding.AwayFromZero):F3}", stat.MeanText());
            }
        }
    }
}

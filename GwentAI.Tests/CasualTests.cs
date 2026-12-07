using System;
using System.Linq;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // Casual mode against our AI (Casual, CasualMatch): the matchmaking wait,
    // the per-frame rule for a waiting search, and the record's kind.
    public class CasualTests
    {
        [Fact]
        public void TheWaitStaysInsideItsBoundsForEveryDraw()
        {
            Random random = new Random(11);
            for (int i = 0; i < 20000; i++)
            {
                double seconds = Casual.SearchSeconds(random.NextDouble(), random.NextDouble());
                Assert.InRange(seconds, Casual.MinSearchSeconds, Casual.MaxSearchSeconds);
            }
            // The extremes of the uniforms, including a u1 of 0 (log of 1).
            foreach (double u1 in new[] { 0.0, 1e-12, 0.5, 1 - 1e-12 })
            {
                foreach (double u2 in new[] { 0.0, 0.25, 0.5, 0.999999 })
                {
                    double seconds = Casual.SearchSeconds(u1, u2);
                    Assert.False(double.IsNaN(seconds));
                    Assert.InRange(seconds, Casual.MinSearchSeconds, Casual.MaxSearchSeconds);
                }
            }
        }

        // A human-like queue: most waits are a few seconds, few are long.
        [Fact]
        public void MostWaitsAreShortAndSomeAreLonger()
        {
            Random random = new Random(5);
            double[] waits = Enumerable.Range(0, 20000).Select(_ => Casual.SearchSeconds(random.NextDouble(), random.NextDouble())).OrderBy(s => s).ToArray();
            double median = waits[waits.Length / 2];
            double ninetieth = waits[waits.Length * 9 / 10];
            Assert.InRange(median, 5, 10);
            Assert.InRange(ninetieth, 10, 18);
            Assert.True(waits.Count(s => s > 12) > waits.Length / 20, "some waits are long");
        }

        [Fact]
        public void ACancelledOrLeftSearchStartsNothing()
        {
            // Cancel moves the matchmaking state out of Initializing, even after the wait.
            Assert.Equal(Casual.Step.Drop, Casual.Next(initializing: false, active: true, elapsedSeconds: 30, waitSeconds: 5));
            // Leaving match setup leaves the state while it is still Initializing.
            Assert.Equal(Casual.Step.Drop, Casual.Next(initializing: true, active: false, elapsedSeconds: 30, waitSeconds: 5));
            Assert.Equal(Casual.Step.Drop, Casual.Next(initializing: false, active: false, elapsedSeconds: 1, waitSeconds: 5));
        }

        [Fact]
        public void ALiveSearchWaitsThenStarts()
        {
            Assert.Equal(Casual.Step.Wait, Casual.Next(true, true, 4.99, 5));
            Assert.Equal(Casual.Step.Start, Casual.Next(true, true, 5, 5));
            Assert.Equal(Casual.Step.Start, Casual.Next(true, true, 60, 5));
        }

        [Fact]
        public void TheRecordKindNamesTheMode()
        {
            Assert.Equal("practice", Casual.RecordKind(arena: false, casual: false));
            Assert.Equal("casual", Casual.RecordKind(arena: false, casual: true));
            Assert.Equal("arena", Casual.RecordKind(arena: true, casual: false));
            // Never both; if it ever were, the arena's drafted decks decide the game.
            Assert.Equal("arena", Casual.RecordKind(arena: true, casual: true));
        }

        [Theory]
        [InlineData("ranked", false, true, true)]
        [InlineData("ranked", true, false, false)]
        [InlineData("quick", false, true, false)]
        [InlineData("quick", true, false, true)]
        [InlineData("arena", true, true, false)]
        [InlineData("friend", true, true, false)]
        [InlineData("pro_ladder", true, true, false)]
        public void EachLocalQueueRequiresItsOwnMode(string gameType, bool casual, bool ranked, bool local)
        {
            Assert.Equal(local, Casual.IsLocalQueue(gameType, casual, ranked));
        }

        [Fact]
        public void RankedHasItsOwnRecordKind()
        {
            Assert.Equal("ranked", Casual.RecordKind(arena: false, casual: true, ranked: true));
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using GwentAI.Practice;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace GwentAI.Tests
{
    // The draft-aware arena belief (ArenaDraftSampler): an opponent's unseen
    // cards guessed the way he picked them, over the committed ratings.
    public class ArenaBeliefTests
    {
        private readonly ITestOutputHelper m_Output;
        private static readonly string s_Json = SyntheticArena.Json();
        private static readonly JArray s_Cards = (JArray)JObject.Parse(s_Json)["cards"];
        private static readonly ArenaDraft.Pools s_Pools = new ArenaDraft.Pools(Tier("gold"), Tier("silver"), Tier("bronze"), Tier("leader"));
        private static readonly ArenaRatings s_Ratings = ArenaRatings.Parse(s_Json);

        public ArenaBeliefTests(ITestOutputHelper output)
        {
            m_Output = output;
        }

        private static List<int> Tier(string tier) => s_Cards.Where(card => (string)card["tier"] == tier).Select(card => (int)card["id"]).ToList();

        private static ArenaDraftSampler Scored() => new ArenaDraftSampler(s_Pools, new ScoredPicker(s_Ratings, s_Pools));

        private static int Count(Dictionary<int, int> deck, List<int> pool) => deck.Where(entry => pool.Contains(entry.Key)).Sum(entry => entry.Value);

        private static Dictionary<int, int> Seen(params int[] ids) => ids.ToDictionary(id => id, id => 1);

        [Fact]
        public void ASampledDeckHoldsEverySeenCardAndTheArenaTierMix()
        {
            ArenaDraftSampler sampler = Scored();
            Random random = new Random(7);
            for (int round = 0; round < 50; round++)
            {
                Dictionary<int, int> seen = Seen(s_Pools.Golds[round], s_Pools.Golds[round + 1], s_Pools.Silvers[round], s_Pools.Bronzes[round], s_Pools.Bronzes[round + 50], s_Pools.Bronzes[round + 51]);
                Dictionary<int, int> deck = sampler.Sample(seen, random);
                Assert.All(seen.Keys, id => Assert.True(deck.ContainsKey(id), $"seen card {id} missing"));
                Assert.Equal(new[] { 9, 8, 9 }, new[] { Count(deck, s_Pools.Golds), Count(deck, s_Pools.Silvers), Count(deck, s_Pools.Bronzes) });
                Assert.All(deck.Values, copies => Assert.Equal(1, copies));
            }
        }

        [Fact]
        public void NothingSeenStillDraftsALegalDeck()
        {
            Dictionary<int, int> deck = Scored().Sample(new Dictionary<int, int>(), new Random(1));
            Assert.Equal(26, deck.Count);
            Assert.Equal(new[] { 9, 8, 9 }, new[] { Count(deck, s_Pools.Golds), Count(deck, s_Pools.Silvers), Count(deck, s_Pools.Bronzes) });
        }

        [Fact]
        public void ACardOutsideThePoolsStaysInTheDeckAndOutOfTheDraft()
        {
            Dictionary<int, int> deck = Scored().Sample(Seen(s_Pools.Golds[0], 999999), new Random(3));
            Assert.True(deck.ContainsKey(999999));
            Assert.Equal(26, deck.Count - 1);
        }

        [Fact]
        public void TooManySeenCardsOfATierAllStay()
        {
            Dictionary<int, int> seen = Seen(s_Pools.Golds.Take(11).ToArray());
            Dictionary<int, int> deck = Scored().Sample(seen, new Random(4));
            Assert.All(seen.Keys, id => Assert.True(deck.ContainsKey(id)));
            Assert.Equal(new[] { 11, 8, 9 }, new[] { Count(deck, s_Pools.Golds), Count(deck, s_Pools.Silvers), Count(deck, s_Pools.Bronzes) });
            Assert.Equal(28, deck.Values.Sum());
        }

        [Fact]
        public void AFixedSeedGivesAFixedPoolOfDecksThatHoldTheSeenCards()
        {
            ArenaDraftSampler sampler = Scored();
            Dictionary<int, int> seen = Seen(s_Pools.Golds[5], s_Pools.Bronzes[9]);
            List<Dictionary<int, int>> first = sampler.Pool(seen, 42, 64), second = sampler.Pool(seen, 42, 64), other = sampler.Pool(seen, 43, 64);
            Assert.Equal(64, first.Count);
            Assert.Equal(first.Select(deck => string.Join(",", deck.Keys.OrderBy(id => id))), second.Select(deck => string.Join(",", deck.Keys.OrderBy(id => id))));
            Assert.NotEqual(first.Select(deck => string.Join(",", deck.Keys.OrderBy(id => id))), other.Select(deck => string.Join(",", deck.Keys.OrderBy(id => id))));
            Assert.All(first, deck => Assert.True(deck.ContainsKey(seen.Keys.First()) && deck.ContainsKey(seen.Keys.Last())));
            Assert.True(first.Select(deck => string.Join(",", deck.Keys.OrderBy(id => id))).Distinct().Count() > 32);
        }

        [Fact]
        public void TheSameStreamDrawPicksTheSameDeckAndLeavesThePoolUntouched()
        {
            ArenaDraftSampler sampler = Scored();
            List<Dictionary<int, int>> pool = sampler.Pool(Seen(s_Pools.Golds[1]), 7, 64);
            Assert.Same(ArenaDraftSampler.Draw(pool, new Random(99)), ArenaDraftSampler.Draw(pool, new Random(99)));
            Assert.Equal(new Random(5).Next(64), pool.IndexOf(ArenaDraftSampler.Draw(pool, new Random(5))));
            Assert.Equal(64, pool.Count);
        }

        [Fact]
        public void ASeedGivesOneSample()
        {
            Dictionary<int, int> seen = Seen(s_Pools.Golds[5], s_Pools.Bronzes[9]);
            Assert.Equal(Scored().Sample(seen, new Random(11)).OrderBy(entry => entry.Key), Scored().Sample(seen, new Random(11)).OrderBy(entry => entry.Key));
        }

        // The finding: a uniform fill fits a random drafter; a scored drafter's
        // deck rates higher. The draft belief's samples must too.
        [Fact]
        public void SampledDecksRateAboveTheUniformFill()
        {
            ArenaDraftSampler scored = Scored(), uniform = new ArenaDraftSampler(s_Pools, new ArenaDraft.RandomPicker(new Random(5)));
            Dictionary<int, int> seen = Seen(s_Pools.Golds[3], s_Pools.Silvers[4], s_Pools.Bronzes[5]);
            double Mean(ArenaDraftSampler sampler, int seed)
            {
                Random random = new Random(seed);
                return Enumerable.Range(0, 200).Average(_ => sampler.Sample(seen, random).Keys.Sum(id => s_Ratings.Cards[id].Score));
            }
            double drafted = Mean(scored, 1), flat = Mean(uniform, 1);
            m_Output.WriteLine($"mean deck score: draft belief {drafted:F1}, uniform fill {flat:F1}");
            Assert.True(drafted > flat + 5, $"{drafted} vs {flat}");
        }

        // The tempered drafter (:adtT). Temperature 0 is today's :adraft draw
        // for draw, so the flag-off sampler is unchanged.
        [Fact]
        public void TemperatureZeroIsTheScoredSamplerDrawForDraw()
        {
            Dictionary<int, int> seen = Seen(s_Pools.Golds[5], s_Pools.Silvers[2], s_Pools.Bronzes[9]);
            ArenaDraftSampler zero = new ArenaDraftSampler(s_Pools, new ScoredPicker(s_Ratings, s_Pools), 0);
            Assert.Equal(Scored().Pool(seen, 21, 16).Select(deck => string.Join(",", deck.Keys.OrderBy(id => id))),
                         zero.Pool(seen, 21, 16).Select(deck => string.Join(",", deck.Keys.OrderBy(id => id))));
        }

        // Between the uniform fill (a random drafter) and the scored drafter,
        // ordered by temperature, every sample legal and holding the seen cards.
        [Fact]
        public void TheTemperatureMovesTheDecksFromTheScoredDrafterTowardTheUniformFill()
        {
            Dictionary<int, int> seen = Seen(s_Pools.Golds[3], s_Pools.Silvers[4], s_Pools.Bronzes[5]);
            double Mean(ArenaDraftSampler sampler)
            {
                Random random = new Random(1);
                return Enumerable.Range(0, 200).Average(_ =>
                {
                    Dictionary<int, int> deck = sampler.Sample(seen, random);
                    Assert.All(seen.Keys, id => Assert.True(deck.ContainsKey(id)));
                    Assert.Equal(new[] { 9, 8, 9 }, new[] { Count(deck, s_Pools.Golds), Count(deck, s_Pools.Silvers), Count(deck, s_Pools.Bronzes) });
                    return deck.Keys.Sum(id => s_Ratings.Cards[id].Score);
                });
            }
            ArenaDraftSampler Tempered(double t) => new ArenaDraftSampler(s_Pools, new ScoredPicker(s_Ratings, s_Pools), t);
            double scored = Mean(Scored()), human = Mean(Tempered(3.6)), hot = Mean(Tempered(1000));
            double flat = Mean(new ArenaDraftSampler(s_Pools, new ArenaDraft.RandomPicker(new Random(5))));
            m_Output.WriteLine($"mean deck score: scored {scored:F1}, T 3.6 {human:F1}, T 1000 {hot:F1}, uniform fill {flat:F1}");
            Assert.True(scored > human + 5, $"{scored} vs {human}");
            Assert.True(human > hot + 5, $"{human} vs {hot}");
            Assert.True(Math.Abs(hot - flat) < 5, $"{hot} vs {flat}");
        }

        [Fact]
        public void ATemperedSeedGivesOneSample()
        {
            ArenaDraftSampler sampler = new ArenaDraftSampler(s_Pools, new ScoredPicker(s_Ratings, s_Pools), 3.6);
            Dictionary<int, int> seen = Seen(s_Pools.Golds[5], s_Pools.Bronzes[9]);
            Assert.Equal(sampler.Sample(seen, new Random(11)).OrderBy(entry => entry.Key), sampler.Sample(seen, new Random(11)).OrderBy(entry => entry.Key));
        }

        [Theory]
        [InlineData(-1.0)]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        public void ATemperatureBelowZeroOrNotANumberIsRefused(double temperature)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ArenaDraftSampler(s_Pools, new ScoredPicker(s_Ratings, s_Pools), temperature));
        }

        // The softmax draw: chance exp(v / T) over the sum, by cumulative weight.
        [Fact]
        public void TheSoftmaxDrawFollowsItsWeights()
        {
            double[] values = { 0, Math.Log(3), 0 };
            Assert.Equal(0, ArenaDraftSampler.TemperedPicker.Draw(values, 1, 0.0));
            Assert.Equal(0, ArenaDraftSampler.TemperedPicker.Draw(values, 1, 0.19));
            Assert.Equal(1, ArenaDraftSampler.TemperedPicker.Draw(values, 1, 0.21));
            Assert.Equal(1, ArenaDraftSampler.TemperedPicker.Draw(values, 1, 0.79));
            Assert.Equal(2, ArenaDraftSampler.TemperedPicker.Draw(values, 1, 0.81));
            Assert.Equal(2, ArenaDraftSampler.TemperedPicker.Draw(values, 1, 0.999999));
            Assert.Equal(1, ArenaDraftSampler.TemperedPicker.Draw(new double[] { 0, 50, 0 }, 0.01, 0.5));
        }

    }
}

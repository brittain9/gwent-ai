using System;
using System.Linq;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // Tiers (GWENT_AI_TIER): without the variable nothing changes; each tier's
    // budget on Practice's; the personality each tier wears.
    [Collection("environment")]
    public class TiersTests
    {
        // Practice's budget at the 20 s base clock, its cap and its extension.
        private static readonly TierBudget Practice = new TierBudget { ThinkMs = 20000, Iterations = 50000, Extend = 1.5, RootSample = 0 };

        [Fact]
        public void WithoutTheVariableNothingChanges()
        {
            Assert.Null(Tiers.Parse(null));
            Assert.Null(Tiers.Parse(""));
            Assert.Null(Tiers.Parse("  "));
            Assert.Equal(Practice, Tiers.Apply(null, Practice));
            Assert.Equal("hard", Tiers.RecordName(null));
        }

        [Fact]
        public void HardIsTodaysFormUnchanged()
        {
            Assert.Equal(Practice, Tiers.Apply(Tiers.Hard, Practice));
            TierBudget other = new TierBudget { ThinkMs = 10000, Iterations = 7, Extend = 2, RootSample = 0 };
            Assert.Equal(other, Tiers.Apply(Tiers.Hard, other));
        }

        [Fact]
        public void TheNamesParseAndAnUnknownOneIsRefused()
        {
            Assert.Equal(new[] { "easy", "normal", "hard", "impossible" }, Tiers.All.Select(tier => tier.Name));
            foreach (Tier tier in Tiers.All)
            {
                Assert.Same(tier, Tiers.Parse(tier.Name));
                Assert.Same(tier, Tiers.Parse(" " + tier.Name.ToUpperInvariant() + " "));
            }
            ArgumentException refused = Assert.Throws<ArgumentException>(() => Tiers.Parse("medium"));
            Assert.Contains("easy, normal, hard, impossible", refused.Message);
        }

        // The budgets the client integration states, at the 20 s base clock.
        [Fact]
        public void EachTierHasItsBudget()
        {
            TierBudget easy = Tiers.Apply(Tiers.Easy, Practice);
            Assert.Equal(new TierBudget { ThinkMs = 3000, Iterations = 200, Extend = 1.5, RootSample = 1 }, easy);
            TierBudget normal = Tiers.Apply(Tiers.Normal, Practice);
            Assert.Equal(new TierBudget { ThinkMs = 6000, Iterations = 500, Extend = 1.5, RootSample = 0 }, normal);
            TierBudget impossible = Tiers.Apply(Tiers.Impossible, Practice);
            Assert.Equal(new TierBudget { ThinkMs = 25000, Iterations = 100000, Extend = 1.2, RootSample = 0 }, impossible);
            // Open plays stay within 30 s at the base clock; settled ones stop from half the budget.
            Assert.Equal(30000, impossible.ThinkMs * impossible.Extend, 6);
            Assert.True(Tiers.Impossible.NativeWorkers);
            Assert.False(Tiers.Hard.NativeWorkers);
        }

        // The tiers are ordered: more search from Easy to Impossible, and only Easy samples.
        [Fact]
        public void TheTiersAreOrdered()
        {
            TierBudget[] budgets = Tiers.All.Select(tier => Tiers.Apply(tier, Practice)).ToArray();
            for (int i = 1; i < budgets.Length; i++)
            {
                Assert.True(budgets[i].Iterations >= budgets[i - 1].Iterations);
                Assert.True(budgets[i].ThinkMs >= budgets[i - 1].ThinkMs);
            }
            Assert.Equal(new[] { true, false, false, false }, Tiers.All.Select(tier => tier.RootSample > 0));
        }

        // The clock follows Practice's: a 10 s base gives Normal 3 s, at the
        // start (GWENT_AI_THINK_MS) and when the settings page moves the base.
        [Fact]
        public void TheClockScalesWithPracticesBase()
        {
            TierBudget tenSeconds = new TierBudget { ThinkMs = 10000, Iterations = 50000, Extend = 1.5 };
            Assert.Equal(3000, Tiers.Apply(Tiers.Normal, tenSeconds).ThinkMs);
            Assert.Equal(12500, Tiers.Apply(Tiers.Impossible, tenSeconds).ThinkMs);
            Assert.Equal(3000, Tiers.Clock(Tiers.Normal, 10000));
            Assert.Equal(10000, Tiers.Clock(Tiers.Hard, 10000));
            Assert.Equal(10000, Tiers.Clock(null, 10000));
        }

        [Fact]
        public void EachTierWearsItsOwnPersonalityUnlessOneIsSet()
        {
            Assert.Equal(new[] { "friendly", "polite", "quiet", "cocky" }, Tiers.All.Select(tier => tier.Personality));
            Assert.Equal(4, Tiers.All.Select(tier => tier.Personality).Distinct().Count());
            // A name Personality does not know would leave the tier without one, unseen.
            Assert.All(Tiers.All, tier => Assert.Contains(tier.Personality, Personality.Names));
            Assert.Equal("friendly", Tiers.PersonalityFor(Tiers.Easy, null));
            Assert.Equal("mixed", Tiers.PersonalityFor(Tiers.Easy, "mixed"));
            Assert.Null(Tiers.PersonalityFor(null, null));
        }

        [Fact]
        public void WearingAPersonalitySetsTheVariableOnlyWhenUnset()
        {
            string before = Environment.GetEnvironmentVariable(Personality.Variable);
            try
            {
                Environment.SetEnvironmentVariable(Personality.Variable, null);
                Assert.Null(Tiers.WearPersonality(null));
                Assert.Null(Environment.GetEnvironmentVariable(Personality.Variable));
                Assert.Equal("cocky", Tiers.WearPersonality(Tiers.Impossible));
                Assert.Equal("cocky", Environment.GetEnvironmentVariable(Personality.Variable));
                Environment.SetEnvironmentVariable(Personality.Variable, "polite");
                Assert.Equal("polite", Tiers.WearPersonality(Tiers.Easy));
                Assert.Equal("polite", Environment.GetEnvironmentVariable(Personality.Variable));
            }
            finally
            {
                Environment.SetEnvironmentVariable(Personality.Variable, before);
            }
        }

        // The rivals' ladder counts only full-strength roster games.
        [Fact]
        public void RivalsPlayOnlyFullStrengthRosterGames()
        {
            Assert.True(Tiers.RivalsPlay(null, DealMode.Roster));
            Assert.True(Tiers.RivalsPlay(Tiers.Hard, DealMode.Roster));
            Assert.True(Tiers.RivalsPlay(Tiers.Impossible, DealMode.Roster));
            Assert.False(Tiers.RivalsPlay(Tiers.Easy, DealMode.Roster));
            Assert.False(Tiers.RivalsPlay(Tiers.Normal, DealMode.Roster));
            Assert.False(Tiers.RivalsPlay(null, DealMode.Mirror));
            Assert.False(Tiers.RivalsPlay(Tiers.Hard, DealMode.Surprise));
        }
    }
}

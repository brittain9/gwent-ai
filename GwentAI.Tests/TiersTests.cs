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
        public void HardUsesTheFullClockAndAtLeastOneHundredThousandSimulations()
        {
            TierBudget full = Tiers.Apply(Tiers.Hard, Practice);
            Assert.Equal(Practice.ThinkMs, full.ThinkMs);
            Assert.Equal(100000, full.Iterations);
            Assert.Equal(0, full.RootSample);
            TierBudget sampled = Practice;
            sampled.RootSample = 1;
            Assert.Equal(0, Tiers.Apply(Tiers.Hard, sampled).RootSample);
            TierBudget other = new TierBudget { ThinkMs = 10000, Iterations = 200000, Extend = 2, RootSample = 0 };
            Assert.Equal(other, Tiers.Apply(Tiers.Hard, other));
        }

        [Fact]
        public void TheNamesParseAndAnUnknownOneIsRefused()
        {
            Assert.Equal(new[] { "easy", "medium", "hard" }, Tiers.All.Select(tier => tier.Name));
            foreach (Tier tier in Tiers.All)
            {
                Assert.Same(tier, Tiers.Parse(tier.Name));
                Assert.Same(tier, Tiers.Parse(" " + tier.Name.ToUpperInvariant() + " "));
            }
            Assert.Throws<ArgumentException>(() => Tiers.Parse("impossible"));
            ArgumentException refused = Assert.Throws<ArgumentException>(() => Tiers.Parse("unknown"));
            Assert.Contains("easy, medium, hard", refused.Message);
        }

        // The budgets the client integration states, at the 20 s base clock.
        [Fact]
        public void EachTierHasItsBudget()
        {
            TierBudget easy = Tiers.Apply(Tiers.Easy, Practice);
            Assert.Equal(new TierBudget { ThinkMs = 3000, Iterations = 200, Extend = 1.5, RootSample = 1 }, easy);
            TierBudget medium = Tiers.Apply(Tiers.Medium, Practice);
            Assert.Equal(new TierBudget { ThinkMs = 6000, Iterations = 500, Extend = 1.5, RootSample = 0 }, medium);

        }

        // The tiers are ordered: more search from Easy to Hard, and only Easy samples.
        [Fact]
        public void TheTiersAreOrdered()
        {
            TierBudget[] budgets = Tiers.All.Select(tier => Tiers.Apply(tier, Practice)).ToArray();
            for (int i = 1; i < budgets.Length; i++)
            {
                Assert.True(budgets[i].Iterations >= budgets[i - 1].Iterations);
                Assert.True(budgets[i].ThinkMs >= budgets[i - 1].ThinkMs);
            }
            Assert.Equal(new[] { true, false, false }, Tiers.All.Select(tier => tier.RootSample > 0));
        }

        // The clock follows Practice's: a 10 s base gives Medium 3 s, at the
        // start (GWENT_AI_THINK_MS) and when the settings page moves the base.
        [Fact]
        public void TheClockScalesWithPracticesBase()
        {
            TierBudget tenSeconds = new TierBudget { ThinkMs = 10000, Iterations = 50000, Extend = 1.5 };
            Assert.Equal(3000, Tiers.Apply(Tiers.Medium, tenSeconds).ThinkMs);
            Assert.Equal(3000, Tiers.Clock(Tiers.Medium, 10000));
            Assert.Equal(10000, Tiers.Clock(Tiers.Hard, 10000));
            Assert.Equal(10000, Tiers.Clock(null, 10000));
        }

        [Fact]
        public void EachTierWearsItsOwnPersonalityUnlessOneIsSet()
        {
            Assert.Equal(new[] { "friendly", "polite", "quiet" }, Tiers.All.Select(tier => tier.Personality));
            Assert.Equal(3, Tiers.All.Select(tier => tier.Personality).Distinct().Count());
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
                Assert.Equal("quiet", Tiers.WearPersonality(Tiers.Hard));
                Assert.Equal("quiet", Environment.GetEnvironmentVariable(Personality.Variable));
                Environment.SetEnvironmentVariable(Personality.Variable, "polite");
                Assert.Equal("polite", Tiers.WearPersonality(Tiers.Easy));
                Assert.Equal("polite", Environment.GetEnvironmentVariable(Personality.Variable));
            }
            finally
            {
                Environment.SetEnvironmentVariable(Personality.Variable, before);
            }
        }
    }
}

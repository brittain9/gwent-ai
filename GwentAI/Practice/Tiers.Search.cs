using System;
using GwentAI.Search;

namespace GwentAI.Practice
{
    // Applies difficulty tiers to the neural search budget:
    // Easy = 128 sims, Medium = min(512, budget), Hard/unset = budget.Iterations.
    public static partial class Tiers
    {
        public static void Apply(Tier tier, SearchSettings settings, V2SearchTier budget = null)
        {
            V2SearchTier resolved = budget ?? V2SearchTiers.Default;
            settings.Extend = 1;
            if (tier == Easy)
            {
                settings.Iterations = 128;
            }
            else if (tier == Medium)
            {
                settings.Iterations = Math.Min(512, resolved.Iterations);
            }
            else
            {
                settings.Iterations = resolved.Iterations;
            }
        }

        public static string Describe(Tier tier, SearchSettings settings, string personality)
        {
            if (tier == null)
            {
                return "";
            }
            return $"; difficulty {tier.Name}: {settings.Iterations} simulations" +
                   (personality != null ? $", personality {personality}" : "");
        }
    }
}

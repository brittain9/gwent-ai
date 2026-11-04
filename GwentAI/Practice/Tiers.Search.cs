using System;
using GwentAI.Search;

namespace GwentAI.Practice
{
    // A tier on the search settings Practice installs (Tiers.cs).
    public static partial class Tiers
    {
        // The tier's budget on the settings, before the search workers take
        // them (PracticeAI.Install); the settings untouched without a tier.
        public static void Apply(Tier tier, SearchSettings settings)
        {
            if (tier == null)
            {
                return;
            }
            TierBudget budget = Apply(tier, new TierBudget
            {
                ThinkMs = settings.TimeBudgetMs, Iterations = settings.Iterations, Extend = settings.Extend, RootSample = settings.RootSample,
            });
            if (budget.RootSample > 0 && settings.Prior == null)
            {
                throw new ArgumentException($"{Variable}={tier.Name} draws its play from the policy prior, and this agent plays without one (:nopi)");
            }
            settings.TimeBudgetMs = budget.ThinkMs;
            settings.Iterations = budget.Iterations;
            settings.Extend = budget.Extend;
            settings.RootSample = budget.RootSample;
        }

        // The start line's words for the tier on the settings it set; empty
        // without one.
        public static string Describe(Tier tier, SearchSettings settings, string personality)
        {
            if (tier == null)
            {
                return "";
            }
            return $"; tier {tier.Name}: up to {settings.Iterations} simulations a tree, a {settings.TimeBudgetMs} ms clock (hard ones up to {settings.TimeBudgetMs * settings.Extend} ms)" +
                   (settings.RootSample > 0 ? $", the play drawn from the prior at temperature {settings.RootSample}" : "") +
                   (tier.NativeWorkers ? ", native workers when the launcher has them" : "") +
                   (personality != null ? $", personality {personality}" : "");
        }
    }
}

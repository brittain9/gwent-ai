using System;
using System.Linq;

namespace GwentAI.Practice
{
    // One calibrated V2 search budget tier (budget-invariant c_scale=1.0).
    // Engine-free so GwentAI.Tests verifies parsing, resolution, and per-mode mapping.
    public sealed class V2SearchTier
    {
        public readonly string Name;
        public readonly string Label;
        public readonly int Worlds;
        public readonly int Iterations;
        public readonly int MulliganWorlds;
        public readonly int MulliganIters;
        public readonly double CScale;

        public V2SearchTier(string name, string label, int worlds, int iterations, int mulliganWorlds, int mulliganIters, double cScale)
        {
            Name = name;
            Label = label;
            Worlds = worlds;
            Iterations = iterations;
            MulliganWorlds = mulliganWorlds;
            MulliganIters = mulliganIters;
            CScale = cScale;
        }

        public int IterationsPerWorld => Worlds > 0 ? Iterations / Worlds : 0;
        public int MulliganTotalIterations => MulliganWorlds * MulliganIters;
    }

    // In-game V2 search tier switcher (GWENT_V2_BUDGET; zero restart across Practice, Casual, and Arena).
    public static class V2SearchTiers
    {
        public const string Variable = "GWENT_V2_BUDGET";
        public const string DefaultVariable = "GWENT_V2_DEFAULT_BUDGET";
        public const string DefaultName = "2048";

        public static readonly V2SearchTier Fast = new V2SearchTier("512", "512 sims (Fast)", worlds: 16, iterations: 512, mulliganWorlds: 16, mulliganIters: 8, cScale: 1.0);
        public static readonly V2SearchTier Strong = new V2SearchTier("1024", "1,024 sims (Strong)", worlds: 16, iterations: 1024, mulliganWorlds: 16, mulliganIters: 8, cScale: 1.0);
        public static readonly V2SearchTier Master = new V2SearchTier("2048", "2,048 sims (Master)", worlds: 32, iterations: 2048, mulliganWorlds: 24, mulliganIters: 8, cScale: 1.0);
        public static readonly V2SearchTier Ultra = new V2SearchTier("3072", "3,072 sims (Ultra)", worlds: 48, iterations: 3072, mulliganWorlds: 24, mulliganIters: 8, cScale: 1.0);
        public static readonly V2SearchTier Grandmaster = new V2SearchTier("4096", "4,096 sims (Grandmaster)", worlds: 64, iterations: 4096, mulliganWorlds: 24, mulliganIters: 8, cScale: 1.0);
        public static readonly V2SearchTier Max = new V2SearchTier("6144", "6,144 sims (Max)", worlds: 64, iterations: 6144, mulliganWorlds: 24, mulliganIters: 8, cScale: 1.0);

        public static readonly V2SearchTier Default = Master;
        public static readonly V2SearchTier[] All = { Fast, Strong, Master, Ultra, Grandmaster, Max };

        public static string[] Names => All.Select(tier => tier.Name).ToArray();
        public static string[] Labels => All.Select(tier => tier.Label).ToArray();

        // Strict parser: null or blank falls back to Default ("2048"); unknown values are refused.
        public static V2SearchTier Parse(string value)
        {
            if (Blank(value))
            {
                return Default;
            }
            string normalized = value.Trim();
            V2SearchTier matched = All.FirstOrDefault(tier => string.Equals(tier.Name, normalized, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
            {
                return matched;
            }
            throw new ArgumentException($"{Variable}={value}: one of {string.Join(", ", Names)}");
        }

        // Safe resolver: null, blank, or unrecognized values fall back cleanly to Default ("2048").
        public static V2SearchTier Resolve(string value)
        {
            if (Blank(value))
            {
                return Default;
            }
            string normalized = value.Trim();
            return All.FirstOrDefault(tier => string.Equals(tier.Name, normalized, StringComparison.OrdinalIgnoreCase)) ?? Default;
        }

        public static V2SearchTier Current => Resolve(Environment.GetEnvironmentVariable(Variable));

        public static bool IsStandardName(string value)
        {
            if (Blank(value))
            {
                return false;
            }
            string normalized = value.Trim();
            return All.Any(tier => string.Equals(tier.Name, normalized, StringComparison.OrdinalIgnoreCase));
        }

        // Calibrated world count for a given total simulation budget.
        public static int WorldsFor(int iterations, bool mulligan)
        {
            if (iterations <= 1)
            {
                return 1;
            }
            if (mulligan)
            {
                if (iterations <= 8)
                {
                    return Math.Min(4, iterations);
                }
                if (iterations <= 32)
                {
                    return 8;
                }
                if (iterations <= 128)
                {
                    return 16;
                }
                return iterations <= 256 ? 16 : 24;
            }
            if (iterations <= 64)
            {
                return Math.Min(8, iterations);
            }
            if (iterations <= 1024)
            {
                return 16;
            }
            if (iterations <= 2048)
            {
                return 32;
            }
            if (iterations <= 3072)
            {
                return 48;
            }
            return 64;
        }

        // Resolves exact per-request wire parameters (Worlds, Iterations, CScale, SearchTier) for V2 workers.
        public static void ResolveRequest(V2SearchTier tier, string tierLabel, int settingIterations, int explicitIterations,
                                          bool isMulligan, bool isRanked, double rankedMulliganScale,
                                          out int worlds, out int iterations, out double cScale, out string searchTier)
        {
            V2SearchTier resolved = tier ?? Default;
            cScale = resolved.CScale;
            searchTier = !Blank(tierLabel) ? tierLabel : resolved.Name;

            if (explicitIterations > 0)
            {
                iterations = explicitIterations;
                worlds = Math.Min(WorldsFor(iterations, isMulligan), iterations);
                return;
            }

            if (isRanked)
            {
                int baseIterations = settingIterations > 0 ? settingIterations : resolved.Iterations;
                iterations = isMulligan ? Math.Max(1, (int)(baseIterations * rankedMulliganScale)) : baseIterations;
                worlds = Math.Min(WorldsFor(iterations, isMulligan), iterations);
                if (isMulligan)
                {
                    iterations = Math.Min(iterations, worlds * 8);
                }
                return;
            }

            int target = settingIterations > 0 ? settingIterations : resolved.Iterations;
            if (isMulligan)
            {
                if (target >= resolved.Iterations)
                {
                    worlds = resolved.MulliganWorlds;
                    iterations = resolved.MulliganTotalIterations;
                }
                else
                {
                    int mullCap = Math.Min(Fast.MulliganTotalIterations, Math.Max(1, target / 2));
                    iterations = mullCap;
                    worlds = Math.Min(WorldsFor(mullCap, mulligan: true), mullCap);
                }
                return;
            }

            if (target == resolved.Iterations)
            {
                worlds = resolved.Worlds;
                iterations = resolved.Iterations;
            }
            else
            {
                iterations = target;
                worlds = Math.Min(WorldsFor(iterations, mulligan: false), iterations);
            }
        }

        // net35 has no string.IsNullOrWhiteSpace.
        private static bool Blank(string value) => value == null || value.Trim().Length == 0;
    }
}

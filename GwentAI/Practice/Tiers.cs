using System;
using System.Linq;

namespace GwentAI.Practice
{
    // Difficulty tiers for the Practice opponent (GWENT_AI_TIER=easy, normal,
    // hard or impossible; the client integration). A tier is a budget on the
    // search Practice already plays, never another spec: the prior, the value
    // net and every flag stay those of the loaded agent (the default player's
    // defaults or GWENT_AI_AGENT's challenger). It changes the think clock, the
    // simulations per tree, the extension and, for Easy only, the root sample
    // (SearchSettings.RootSample: the play drawn from the prior among the moves
    // the small search does not see losing). Hard is today's Practice form
    // with nothing changed; without the variable Practice plays exactly as
    // before, by construction: Apply returns its input.
    //
    // Each tier also wears a personality (Personality.cs, GWENT_AI_PERSONALITY:
    // polite, quiet, cocky, friendly), read per game, so the tiers feel
    // different in what they say and how they pause as well as in how they
    // play. An explicit GWENT_AI_PERSONALITY wins.
    //
    // This half is engine-free, so GwentAI.Tests checks the table and the
    // identity; the half on the search settings is Tiers.Search.cs.
    public sealed class Tier
    {
        public string Name;
        // The think clock: Practice's time budget per decision
        // (GWENT_AI_THINK_MS, 20 s from run-local.sh) times this.
        public double ThinkScale = 1;
        // Simulations per tree (one tree per search worker) in place of
        // Practice's cap (GWENT_AI_ITERATIONS, 50,000); 0 keeps the cap.
        public int Iterations;
        // The adaptive extension (SearchSettings.Extend) in place of
        // Practice's 1.5; 0 keeps it.
        public double Extend;
        // The root sample's temperature (SearchSettings.RootSample, `:rsT`);
        // 0: the search's own choice.
        public double RootSample;
        // The personality the tier wears when none is set.
        public string Personality;
        // The tier asks for native search workers; the launcher
        // (a settings file --tier) turns them on when the build has a
        // usable native library, else the managed workers play it.
        public bool NativeWorkers;
    }

    // The budget of one search, as Practice sets it (PracticeAI.Install).
    public struct TierBudget
    {
        public int ThinkMs;
        public int Iterations;
        public double Extend;
        public double RootSample;
    }

    public static partial class Tiers
    {
        public const string Variable = "GWENT_AI_TIER";

        // Human-like mistakes, not random play: a small search (200
        // simulations a tree) finds the moves that do not lose, and the play
        // is drawn among them from the prior at the net's own temperature.
        public static readonly Tier Easy = new Tier
        {
            Name = "easy", ThinkScale = 0.15, Iterations = 200, RootSample = 1, Personality = "friendly",
        };

        // The same search at 500 simulations a tree, about a twelfth of Hard's
        // per-tree budget on the desktop (about 6,000), with a quick clock.
        // Fewer would not feel different from Easy's; more, from Hard's: by
        // the budget curve (about 90 Elo a doubling below 1,000, 27 above)
        // 1,000 a tree sits near the 60% spacing bar against Hard
        // (the client integration, "How the spacing is measured").
        public static readonly Tier Normal = new Tier
        {
            Name = "normal", ThinkScale = 0.3, Iterations = 500, Personality = "polite",
        };

        // Today's Practice form: nothing changes.
        public static readonly Tier Hard = new Tier
        {
            Name = "hard", Personality = "quiet",
        };

        // The strongest this machine plays: native workers when the build has
        // them, a longer clock (settled plays from 12.5 s, open ones to 30 s at
        // the 20 s base) and a higher cap so a native tree is never cut short.
        public static readonly Tier Impossible = new Tier
        {
            Name = "impossible", ThinkScale = 1.25, Iterations = 100000, Extend = 1.2, Personality = "cocky", NativeWorkers = true,
        };

        public static readonly Tier[] All = { Easy, Normal, Hard, Impossible };

        // The tier a value names: null for none (unset or empty); an unknown
        // name is refused, so a typo never plays another tier unseen.
        public static Tier Parse(string value)
        {
            string name = value?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }
            return All.FirstOrDefault(tier => tier.Name == name)
                   ?? throw new ArgumentException($"{Variable}={value}: one of {string.Join(", ", All.Select(tier => tier.Name).ToArray())}");
        }

        public static Tier Current => Parse(Environment.GetEnvironmentVariable(Variable));

        // The name a game record carries: the tier, or hard without one (the
        // same play).
        public static string RecordName(Tier tier) => (tier ?? Hard).Name;

        // The budget a tier gives a search that Practice would run at
        // `practice`; the input itself without a tier.
        public static TierBudget Apply(Tier tier, TierBudget practice)
        {
            if (tier == null)
            {
                return practice;
            }
            return new TierBudget
            {
                ThinkMs = Clock(tier, practice.ThinkMs),
                Iterations = tier.Iterations > 0 ? tier.Iterations : practice.Iterations,
                Extend = tier.Extend > 0 ? tier.Extend : practice.Extend,
                RootSample = tier.RootSample > 0 ? tier.RootSample : practice.RootSample,
            };
        }

        // Whether a rival (GWENT_AI_RIVALS=1, PracticeRivals) may take a game:
        // only at full strength (no tier, hard or impossible) and with the
        // roster deal, so the ladder's rating never counts an Easy, a Normal,
        // a mirror or a surprise game. A rival wears its own personality, in
        // place of the tier's.
        public static bool RivalsPlay(Tier tier, DealMode deal)
        {
            return deal == DealMode.Roster && (tier == null || tier == Hard || tier == Impossible);
        }

        // The think clock a tier gives a base clock (GWENT_AI_THINK_MS's, or the
        // settings page's from the next game on); the base itself without a
        // tier.
        public static int Clock(Tier tier, int baseMs)
        {
            return tier == null || tier.ThinkScale == 1 ? baseMs : (int)Math.Round(baseMs * tier.ThinkScale);
        }

        // The personality the process wears: the variable when set, else the
        // tier's; null for neither.
        public static string PersonalityFor(Tier tier, string setting)
        {
            return !Blank(setting) ? setting : tier?.Personality;
        }

        // A tier's personality as the process default: when GWENT_AI_PERSONALITY
        // is unset, this process sets it to the tier's, so every reader of that
        // variable (PracticeEmotes, PracticeProfiles, each game) sees the
        // tier's. Returns the personality worn; null, and nothing set, without a
        // tier or a personality.
        public static string WearPersonality(Tier tier)
        {
            string setting = Environment.GetEnvironmentVariable(Personality.Variable);
            string worn = PersonalityFor(tier, setting);
            if (tier != null && worn != null && Blank(setting))
            {
                Environment.SetEnvironmentVariable(Personality.Variable, worn);
            }
            return tier == null ? null : worn;
        }

        // Unset, empty or spaces (net35 has no string.IsNullOrWhiteSpace).
        private static bool Blank(string value) => value == null || value.Trim().Length == 0;
    }
}

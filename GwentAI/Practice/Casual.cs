using System;

namespace GwentAI.Practice
{
    // Queue and record rules for local matches from the multiplayer menu.
    public static class Casual
    {
        public const string Variable = "GWENT_AI_CASUAL";

        public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

        // The game record's and the index row's kind for each local game.
        public const string PracticeKind = "practice";
        public const string ArenaKind = "arena";
        public const string CasualKind = "casual";
        public const string RankedKind = "ranked";

        public static bool IsLocalQueue(string gameType, bool casual, bool ranked)
        {
            return (gameType == "quick" && casual) || (gameType == "ranked" && ranked);
        }

        // The "searching" wait before the match is found: log-normal around
        // the median, clamped, so most waits are a few seconds, some longer,
        // none instant or tedious. Chosen by hand, not measured.
        public const double MedianSearchSeconds = 7;
        public const double SearchSpread = 0.5;
        public const double MinSearchSeconds = 3;
        public const double MaxSearchSeconds = 25;

        // The wait for two uniform draws in [0, 1) (Box-Muller).
        public static double SearchSeconds(double u1, double u2)
        {
            double normal = Math.Sqrt(-2 * Math.Log(1 - u1)) * Math.Cos(2 * Math.PI * u2);
            double seconds = MedianSearchSeconds * Math.Exp(SearchSpread * normal);
            return Math.Max(MinSearchSeconds, Math.Min(MaxSearchSeconds, seconds));
        }

        public enum Step
        {
            // Keep the "searching" parchment up.
            Wait,
            // Start the local game now.
            Start,
            // The player cancelled or left match setup: start nothing.
            Drop,
        }

        // A waiting search, each frame: `initializing` is the matchmaking
        // state still in its first state (cancel moves it on), `active` is
        // the state still entered (leaving match setup leaves it).
        public static Step Next(bool initializing, bool active, double elapsedSeconds, double waitSeconds)
        {
            if (!initializing || !active)
            {
                return Step.Drop;
            }
            return elapsedSeconds >= waitSeconds ? Step.Start : Step.Wait;
        }

        public static string RecordKind(bool arena, bool casual, bool ranked = false)
        {
            if (arena) return ArenaKind;
            if (ranked) return RankedKind;
            return casual ? CasualKind : PracticeKind;
        }
    }
}

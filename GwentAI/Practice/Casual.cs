using System;

namespace GwentAI.Practice
{
    // Casual mode against the fair search (GWENT_AI_CASUAL=1; off by default,
    // and then CasualMatch patches nothing): the multiplayer menu's Casual
    // pane starts a local game against our AI instead of a networked search.
    //
    // This class decides only: the matchmaking wait a person would see, what
    // to do with a waiting search each frame, and the game record's kind. It
    // reads plain numbers, never the client, so its rules are tested without
    // it (GwentAI.Tests/CasualTests). CasualMatch is the client glue.
    public static class Casual
    {
        public const string Variable = "GWENT_AI_CASUAL";

        public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

        // The game record's and the index row's kind for each local game.
        public const string PracticeKind = "practice";
        public const string ArenaKind = "arena";
        public const string CasualKind = "casual";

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

        // An arena game is never casual: arena's own matchmaking type is
        // arena, and its pending game wins if both were ever pending.
        public static string RecordKind(bool arena, bool casual)
        {
            return arena ? ArenaKind : casual ? CasualKind : PracticeKind;
        }
    }
}

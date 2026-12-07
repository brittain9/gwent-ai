using System;

namespace GwentAI.Practice
{
    // A local Ranked opponent uses the player's displayed rank at matchmaking.
    public sealed class RankedOpponent
    {
        private static readonly RankedOpponent[] Bands =
        {
            new RankedOpponent("rookie", 0, 32, 0.20, 1),
            new RankedOpponent("club", 1, 128, 0.40, 0),
            new RankedOpponent("veteran", 2, 256, 0.65, 0),
            new RankedOpponent("elite", 3, 1024, 1, 0),
        };

        public const double MulliganScale = 0.25;
        public readonly string Name;
        public readonly int DeckBand;
        public readonly int Iterations;
        public readonly double ThinkScale;
        public readonly double RootSample;

        private RankedOpponent(string name, int deckBand, int iterations, double thinkScale, double rootSample)
        {
            Name = name;
            DeckBand = deckBand;
            Iterations = iterations;
            ThinkScale = thinkScale;
            RootSample = rootSample;
        }

        public static RankedOpponent ForRank(int rank)
        {
            // Ranks 1–5, 6–10, 11–15, then 16 through the top rank.
            return Bands[Math.Min((Math.Max(1, rank) - 1) / 5, Bands.Length - 1)];
        }
    }
}

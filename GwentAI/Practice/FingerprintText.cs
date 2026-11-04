using System.Collections.Generic;

namespace GwentAI.Practice
{
    // The text of a position fingerprint (Fingerprint.Of in SearchProtocol.cs). One formatter
    // for the managed game and for the native state (NativeReplica), so the two texts cannot
    // drift apart: a worker's fingerprint is compared with the live game's as a string. Pure.
    public static class FingerprintText
    {
        // legalKeys are in any order; the text sorts them (ordinal). Counts are the seat's first,
        // then the opponent's. Booleans print as C# prints them ("True", "False").
        public static string Compose(int round, string requestType, bool pending, int score, int opponentScore, int hand, int opponentHand,
                                     int deck, int opponentDeck, int crowns, int opponentCrowns, bool passed, bool opponentPassed,
                                     IEnumerable<string> legalKeys)
        {
            List<string> legal = new List<string>(legalKeys);
            legal.Sort(System.StringComparer.Ordinal);
            return $"r{round} {requestType} pending {pending} " +
                   $"score {score}-{opponentScore} " +
                   $"hand {hand}-{opponentHand} " +
                   $"deck {deck}-{opponentDeck} " +
                   $"crowns {crowns}-{opponentCrowns} passed {passed}/{opponentPassed} legal {string.Join("|", legal.ToArray())}";
        }
    }
}

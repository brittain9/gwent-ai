using Newtonsoft.Json;

namespace GwentAI.Practice
{
    internal sealed class LocalMatchResult
    {
        [JsonProperty("user_id")]
        public readonly ulong UserId;

        [JsonProperty("game_id")]
        public readonly long GameId;

        [JsonProperty("rounds_won")]
        public readonly int RoundsWon;

        [JsonProperty("won")]
        public readonly bool Won;

        [JsonProperty("mode", NullValueHandling = NullValueHandling.Ignore)]
        public readonly string Mode;

        [JsonProperty("outcome", NullValueHandling = NullValueHandling.Ignore)]
        public readonly string Outcome;

        // A null winner is a draw. An opponent's forfeit is still a win.
        public LocalMatchResult(ulong userId, long gameId, int roundsWon, bool? won, bool ranked, bool forfeit)
        {
            UserId = userId;
            GameId = gameId;
            RoundsWon = roundsWon;
            Won = won == true;
            if (!ranked) return;
            Mode = Casual.RankedKind;
            Outcome = won switch
            {
                true => "win",
                false => forfeit ? "forfeit" : "loss",
                _ => "draw",
            };
        }
    }
}

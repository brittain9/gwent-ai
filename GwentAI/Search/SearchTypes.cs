using System;
using System.Collections.Generic;
using GwentCore;
using GwentGameplay;

namespace GwentAI.Search
{
    public class SearchSettings
    {
        public int Iterations = 512;
        public int TimeBudgetMs;
        public double Extend = 1;
        public double MulliganScale = 1;
        public bool GroupPlays = true;
        public bool NoEarlyPass;
        public int EarlyPassHand;
        public int EarlyPassCardLead;
        public int EarlyPassMargin = -1;
        public bool NoResign;
        public bool PassRulesAtRoot;
        public bool PassToWin;
        public bool SearchRandom = true;
        public bool NeighbourSlots = true;
        public bool Oracle;
        public bool HandOracle;
        public bool ListOracle;

        public Random NewRandom(int seed)
        {
            return SearchRandom ? new SplitMixRandom(seed) : new MersenneTwisterRandom(seed);
        }

        public SearchSettings Clone()
        {
            return (SearchSettings)MemberwiseClone();
        }
    }

    public class SearchResult
    {
        public GameAction Action;
        public GameAction Next;
        public int Iterations;
        public int Unfinished;
        public int Evaluated;
        public double CloneMs, DeterminizeMs, RunMs, DecideMs;
        public string Stall;
        public int ShownMismatches;
        public int DeckStatesLost;
        public long Updates;
        public List<RootStat> Root = new List<RootStat>();
        public List<RootStat> NextRoot;
        public long PriorCalls;
        public long HiddenFallbacks;
        public string Source;
    }

    public interface ISearch
    {
        IDictionary<ushort, int> Remembered { get; set; }
        SearchResult Search(GameController live, EPlayerId observer, ARequestAction request, List<GameAction> prefix, int seed, int iterations = 0);
    }

    public static class PassWin
    {
        public const string Source = "pass wins match";

        public static SearchResult Check(SearchSettings settings, GameController live, EPlayerId observer, ARequestAction request,
                                         List<GameAction> prefix, bool armedFaceDown)
        {
            if (!settings.PassToWin || !(request is RequestPlayCardAction) || prefix.Count > 0)
            {
                return null;
            }
            Player seat = live.PlayerManager.GetPlayer(observer);
            if (!MatchPoint.PassWins(seat.CurrentScore - seat.OpponentScore, seat.Crowns, live.RoundManager.CurrentRoundIndex, seat.OpponentPlayer.HasPassed,
                                     armedFaceDown && OpponentFaceDown(live, observer)))
            {
                return null;
            }
            GameAction pass = Actions.Legal(request, seat, new List<string>(), settings.GroupPlays, neighbourSlots: settings.NeighbourSlots).Find(action => action.Key == Actions.PassKey);
            return pass == null ? null : new SearchResult
            {
                Action = pass,
                Root = new List<RootStat> { new RootStat { Key = Actions.PassKey } },
                Source = Source,
            };
        }

        public static bool OpponentFaceDown(GameController game, EPlayerId seat)
        {
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(seat);
            foreach (Card card in game.CardManager.BoardManager.GetCardsInLocation(opponent, ELocation.Melee | ELocation.Ranged | ELocation.Siege))
            {
                if (!card.IsVisibleTo(seat))
                {
                    return true;
                }
            }
            return false;
        }
    }
}

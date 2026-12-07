using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;

namespace GwentAI.Search
{
    // The fair search's answers to a seat's requests. It works on a copy of
    // the game and never changes it, so Practice can answer on a background thread.
    public class FairAgent
    {
        private readonly ISearch m_Search;
        private readonly Belief m_Belief;
        private readonly SearchSettings m_Settings;
        private readonly bool m_CheckFairness;
        private int m_Decisions;
        // Opponent cards this seat has seen during the game (Belief.Remember).
        private readonly Dictionary<ushort, int> m_Seen = new Dictionary<ushort, int>();
        private readonly List<DecisionStat> m_Stats = new List<DecisionStat>();

        public List<DecisionStat> Stats
        {
            get
            {
                lock (m_Stats)
                {
                    return new List<DecisionStat>(m_Stats);
                }
            }
        }
        public int FairnessChecks { get; private set; }
        public int FairnessViolations { get; private set; }
        public Action<SearchedDecision> OnDecision;
        public Func<SearchedDecision, ISearch, IDisposable> ObserveSearch;

        public FairAgent(SearchSettings settings, Belief belief, bool checkFairness, ISearch search)
        {
            if (!SearchPatches.Installed)
            {
                throw new InvalidOperationException("The fair search needs SearchPatches installed");
            }
            m_Belief = belief;
            m_Settings = settings;
            m_Search = search ?? throw new ArgumentNullException(nameof(search));
            m_Search.Remembered = m_Seen;
            m_CheckFairness = checkFairness && !settings.Oracle && !settings.HandOracle && !settings.ListOracle;
        }

        public List<Move> Respond(GameController game, Player seat, ARequestAction request, Func<int, int> seed)
        {
            List<GameAction> steps = new List<GameAction>();
            while (true)
            {
                List<GameAction> legal = Actions.Legal(request, seat, steps.Select(step => step.Key).ToList(), m_Settings.GroupPlays,
                                                       neighbourSlots: m_Settings.NeighbourSlots);
                GameAction forced = steps.Count == 0 ? Forced(legal) : null;
                if (forced == null)
                {
                    Actions.RemoveEarlyPass(legal, seat, m_Settings);
                }
                if (forced != null)
                {
                    steps.Add(forced);
                }
                else if (legal.Count == 0)
                {
                    break;
                }
                else if (legal.Count == 1 || SkipSearch)
                {
                    steps.Add(legal[0]);
                }
                else
                {
                    SearchResult result = Decide(game, seat.Id, request, steps, legal, seed);
                    steps.Add(result.Action);
                    if (result.Next != null)
                    {
                        steps.Add(result.Next);
                    }
                }
                Move last = steps[steps.Count - 1].Move;
                if (last != null && (last.EndsResponse || !IsMultiStep(request)))
                {
                    break;
                }
            }
            return steps.Where(step => step.Move != null).Select(step => step.Move).ToList();
        }

        public static bool IsMultiStep(ARequestAction request)
        {
            switch (request.GetRequestType())
            {
                case ERequestType.TargetCards:
                case ERequestType.TargetLocations:
                case ERequestType.Choice:
                    return true;
                default:
                    return false;
            }
        }

        protected virtual GameAction Forced(List<GameAction> legal)
        {
            return null;
        }

        protected virtual bool SkipSearch => false;

        protected virtual int DecisionBudget(int seed, out bool? full)
        {
            full = null;
            return 0;
        }

        private SearchResult Decide(GameController game, EPlayerId seat, ARequestAction request, List<GameAction> prefix, List<GameAction> legal,
                                    Func<int, int> seeds)
        {
            int index = m_Decisions++;
            int seed = seeds(index);
            int iterations = DecisionBudget(seed, out bool? budget);
            bool full = budget != false;
            Belief.Remember(game, seat, m_Seen);
            Stopwatch clock = Stopwatch.StartNew();
            SearchResult result;
            using (IDisposable observation = ObserveSearch == null ? null : ObserveSearch(new SearchedDecision
            {
                Game = game,
                Seat = seat,
                Request = request,
                Prefix = prefix,
                Legal = legal,
                Stat = new DecisionStat { Index = index },
                Seen = m_Seen,
                Iterations = iterations,
                Seed = seed,
                Full = full,
                NeighbourSlots = m_Settings.NeighbourSlots,
            }, m_Search))
            {
                result = m_Search.Search(game, seat, request, prefix, seed, iterations);
            }
            Player me = game.PlayerManager.GetPlayer(seat);
            Player them = me.OpponentPlayer;
            DecisionStat stat = new DecisionStat
            {
                Position = $"score {me.CurrentScore}-{them.CurrentScore} hand {me.GetCardsInLocation(ELocation.Hand).Count}-" +
                           $"{them.GetCardsInLocation(ELocation.Hand).Count} crowns {me.Crowns}-{them.Crowns}" + (them.HasPassed ? " opponent passed" : ""),
                Index = index,
                Request = request.GetRequestType().ToString(),
                Round = game.RoundManager.CurrentRoundIndex + 1,
                Legal = legal.Count,
                Key = Describe(result),
                Full = budget,
                RootVisits = full ? result.Root.Select(root => new object[] { root.Key, root.Visits, root.Mean }).ToList() : null,
                Iterations = result.Iterations,
                Unfinished = result.Unfinished,
                Evaluated = result.Evaluated,
                Stall = result.Stall,
                ShownMismatches = result.ShownMismatches,
                DeckStatesLost = result.DeckStatesLost,
                Ms = clock.Elapsed.TotalMilliseconds,
                Profile = $"clone {result.CloneMs:F0} det {result.DeterminizeMs:F0} run {result.RunMs:F0} (decide {result.DecideMs:F0}) updates {result.Updates}",
                Top = result.Root.Take(3).Select(Describe).ToList(),
                Visits = result.Root.Sum(root => root.Visits),
                Value = RootValue(result.Root),
                BestVisits = result.Root[0].Visits,
                BestMean = result.Root[0].Mean,
                Source = result.Source,
            };
            if (m_CheckFairness)
            {
                stat.Fair = CheckFairness(game, seat, request, prefix, seed, iterations, Describe(result), out List<string> unfairTop);
                stat.UnfairTop = unfairTop;
            }
            lock (m_Stats)
            {
                m_Stats.Add(stat);
            }
            if (OnDecision != null)
            {
                OnDecision(new SearchedDecision
                {
                    Game = game,
                    Seat = seat,
                    Request = request,
                    Prefix = prefix,
                    Legal = legal,
                    Result = result,
                    Stat = stat,
                    Seen = m_Seen,
                    Iterations = iterations > 0 ? iterations : m_Settings.Iterations,
                    Seed = seed,
                    Full = full,
                    NeighbourSlots = m_Settings.NeighbourSlots,
                });
            }
            return result;
        }

        private bool CheckFairness(GameController game, EPlayerId seat, ARequestAction request, List<GameAction> prefix, int seed, int iterations,
                                   string key, out List<string> unfairTop)
        {
            unfairTop = null;
            Playout copy = Playout.Clone(game, (players, id) => new Player(players, id));
            Random random = m_Settings.NewRandom(seed ^ 0x2545F491);
            m_Belief.Determinize(copy.Game, seat, random);
            EPlayerId opponentId = copy.Game.PlayerManager.GetOpponentPlayerId(seat);
            Belief.ReorderDeck(copy.Game.CardManager.BoardManager.GetLocation(opponentId, ELocation.Deck), Belief.Shown(copy.Game, seat), random);
            ARequestAction mirror = copy.Game.RequestManager.Requests.First(open => open.Id == request.Id && open.TargetPlayer == seat);
            GwentGameplay.Settings.PlayerSettings opponent = game.GameInstance.Settings.GetPlayerSettings(game.PlayerManager.GetOpponentPlayerId(seat));
            BattleDeck real = opponent.Deck;
            opponent.Deck = Belief.Scramble(real, random);
            SearchResult again;
            try
            {
                again = m_Search.Search(copy.Game, seat, mirror, prefix, seed, iterations);
            }
            finally
            {
                opponent.Deck = real;
            }
            FairnessChecks++;
            bool fair = Describe(again) == key;
            if (!fair)
            {
                FairnessViolations++;
                unfairTop = again.Root.Take(5).Select(Describe).ToList();
            }
            return fair;
        }

        private static string Describe(SearchResult result)
        {
            return result.Action.Key + (result.Next == null ? "" : " > " + result.Next.Key);
        }

        private static double RootValue(List<RootStat> root)
        {
            double reward = 0;
            int visits = 0;
            foreach (RootStat stat in root)
            {
                reward += stat.Reward;
                visits += stat.Visits;
            }
            return visits == 0 ? 0.5 : reward / visits;
        }

        public void Remember(IDictionary<ushort, int> seen)
        {
            foreach (KeyValuePair<ushort, int> card in seen)
            {
                m_Seen[card.Key] = card.Value;
            }
        }

        private static string Describe(RootStat root)
        {
            return $"{root.Key} {root.Visits} {root.MeanText()}";
        }

        public static int Seed(int matchSeed, EPlayerId seat, int decision)
        {
            unchecked
            {
                uint x = (uint)matchSeed * 0x9E3779B1u ^ (uint)seat * 0x85EBCA77u ^ (uint)decision * 0xC2B2AE3Du;
                x ^= x >> 16;
                x *= 0x7FEB352Du;
                x ^= x >> 15;
                x *= 0x846CA68Bu;
                x ^= x >> 16;
                return (int)(x & 0x7FFFFFFF);
            }
        }
    }

    public class SearchedDecision
    {
        public GameController Game;
        public EPlayerId Seat;
        public ARequestAction Request;
        public List<GameAction> Prefix;
        public List<GameAction> Legal;
        public SearchResult Result;
        public DecisionStat Stat;
        public IDictionary<ushort, int> Seen;
        public int Iterations;
        public int Seed;
        public bool Full;
        public bool NeighbourSlots;
    }

    public class DecisionStat
    {
        public int Index;
        public string Request;
        public int Round;
        public int Legal;
        public string Key;
        public int Iterations;
        public int Unfinished;
        public int Evaluated;
        public string Stall;
        public double Ms;
        public List<string> Top;
        public int Visits;
        public double Value;
        public int BestVisits;
        public double BestMean;
        public string Position;
        public string Profile;
        public bool? Fair;
        public List<string> UnfairTop;
        public int ShownMismatches;
        public int DeckStatesLost;
        public bool? Full;
        public List<object[]> RootVisits;
        public string Source;
        [Newtonsoft.Json.JsonExtensionData]
        public IDictionary<string, object> Extra;
    }
}

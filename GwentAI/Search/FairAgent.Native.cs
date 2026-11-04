using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using GwentAI.Native;
using GwentGameplay;

namespace GwentAI.Search
{
    // The fair agent on the native engine (GWENT_NATIVE=1): FairAgent.cs's
    // Respond and Decide on a native live state.
    public partial class FairAgent
    {
        // The steps answering the seat's request, in order, the search-only
        // ones (a grouped play's card) included: a native seat applies each
        // step with a move after the keys of the steps before it.
        public List<GameAction> Respond(NState game, EPlayerId seat, NRequest request, Func<int, int> seed)
        {
            if (m_CheckFairness)
            {
                throw new NotSupportedException($"{NativeEngine.Variable}=1: the fairness check has no native copy yet");
            }
            List<GameAction> steps = new List<GameAction>();
            while (true)
            {
                List<GameAction> legal = game.Legal(request, steps.Select(step => step.Key).ToList(), m_Settings.GroupPlays, neighbourSlots: m_Settings.NeighbourSlots);
                GameAction forced = steps.Count == 0 ? Forced(legal) : null;
                if (forced == null)
                {
                    Actions.RemoveEarlyPass(legal, game, seat, m_Settings);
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
                    SearchResult result = Decide(game, seat, request, steps, legal, seed);
                    steps.Add(result.Action);
                    if (result.Next != null)
                    {
                        steps.Add(result.Next);
                    }
                }
                Sim.Move last = steps[steps.Count - 1].Move;
                if (last != null && (last.EndsResponse || !request.IsMultiStep))
                {
                    break;
                }
            }
            return steps;
        }

        // Applies Respond's steps to the request: each step with a move after
        // the keys of the steps before it, found again (NState.Apply) in a list
        // of the kind Respond took it from.
        public void Apply(NState game, NRequest request, List<GameAction> steps)
        {
            List<string> taken = new List<string>();
            foreach (GameAction step in steps)
            {
                if (step.Move != null)
                {
                    game.Apply(request, step, taken, m_Settings.GroupPlays, neighbourSlots: m_Settings.NeighbourSlots);
                }
                taken.Add(step.Key);
            }
        }

        private SearchResult Decide(NState game, EPlayerId seat, NRequest request, List<GameAction> prefix, List<GameAction> legal, Func<int, int> seeds)
        {
            INativeSearch search = m_Search as INativeSearch ??
                                   throw new NotSupportedException($"{NativeEngine.Variable}=1: {m_Search.GetType().Name} has no native search");
            int index = m_Decisions++;
            int seed = seeds(index);
            int iterations = DecisionBudget(seed, out bool? budget);
            bool full = budget != false;
            Belief.Remember(game, seat, m_Seen);
            Stopwatch clock = Stopwatch.StartNew();
            SearchResult result = search.Search(game, seat, request, prefix, seed, iterations);
            NativeSeat me = NativeSeat.Of(game, seat);
            NView view = game.View(seat);
            int myHand = view.CountIn(seat, ELocation.Hand), theirHand = view.CountIn(me.Opponent, ELocation.Hand);
            DecisionStat stat = new DecisionStat
            {
                Position = $"score {me.Score}-{me.OpponentScore} hand {myHand}-{theirHand} crowns {me.Crowns}-{me.OpponentCrowns}" +
                           (me.OpponentPassed ? " opponent passed" : ""),
                Index = index,
                Request = request.Type.ToString(),
                Round = me.RoundIndex + 1,
                Legal = legal.Count,
                Key = Describe(result),
                Full = budget,
                RootVisits = full ? result.Root.Select(root => new object[] { root.Key, root.Visits, root.Mean }).ToList() : null,
                SecondLook = result.SecondLook,
                PriorCalls = m_Settings.Prior != null ? result.PriorCalls : (long?)null,
                HiddenFallbacks = m_Settings.Prior != null ? result.HiddenFallbacks : (long?)null,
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
                TieBreak = result.TieBreak,
                Work = result.Work,
            };
            if (m_Settings.ClassBPolicy != null && result.Source != Ismcts.PassWinSource && Ismcts.ClassBRoot(game, seat, request, prefix))
            {
                stat.Extra = stat.Extra ?? new Dictionary<string, object>();
                stat.Extra["ClassB"] = true;
            }
            if (result.EarlyStop != null)
            {
                stat.Extra = stat.Extra ?? new Dictionary<string, object>();
                stat.Extra["EarlyStop"] = result.EarlyStop;
            }
            if (result.RootSample != null)
            {
                stat.Extra = stat.Extra ?? new Dictionary<string, object>();
                stat.Extra["RootSample"] = result.RootSample;
            }
            lock (m_Stats)
            {
                m_Stats.Add(stat);
            }
            if (OnDecision != null)
            {
                OnDecision(new SearchedDecision
                {
                    Native = game,
                    Seat = seat,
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
    }
}

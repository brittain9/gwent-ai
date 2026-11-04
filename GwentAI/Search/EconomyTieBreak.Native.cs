using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Native;
using GwentGameplay;

namespace GwentAI.Search
{
    // The economy tie-break over a native search (GWENT_NATIVE=1).
    public partial class EconomyTieBreak : INativeSearch
    {
        public SearchResult Search(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, int seed, int iterations = 0)
        {
            INativeSearch search = m_Search as INativeSearch ??
                                   throw new NotSupportedException($"{NativeEngine.Variable}=1: {m_Search.GetType().Name} has no native search");
            SearchResult result = search.Search(live, observer, request, prefix, seed, iterations);
            EconomyRound round = Round(live, observer);
            if (request.Type != ERequestType.PlayCard || prefix.Count > 0 || result.Root.Count < 2 || round == EconomyRound.None)
            {
                return result;
            }
            List<GameAction> legal = live.Legal(request, new List<string>(), m_Settings.GroupPlays, neighbourSlots: m_Settings.NeighbourSlots);
            Actions.RemoveEarlyPass(legal, live, observer, m_Settings);
            List<TieCandidate> candidates = result.Root.Select(stat => new TieCandidate
            {
                Visits = stat.Visits, Mean = stat.Mean, Step = Step(live, observer, RootChoice.Legal(legal, stat.Key), m_Settings.SpyEconomy),
            }).ToList();
            int index = EconomyOrder.Choose(candidates, round, m_Settings.EconomyTieBreak);
            if (index == 0)
            {
                return result;
            }
            RootStat first = result.Root[0];
            RootChoice.Promote(result, index, live, request, m_Settings, legal);
            RootStat chosen = result.Root[0];
            result.TieBreak = $"{round}: {first.Key} {first.Visits} {first.MeanText()} -> {chosen.Key} {chosen.Visits} {chosen.MeanText()}";
            return result;
        }

        public static EconomyRound Round(NState live, EPlayerId observer)
        {
            NativeSeat seat = NativeSeat.Of(live, observer);
            switch (seat.RoundIndex)
            {
                case 0:
                    NView view = live.View(observer);
                    return view.CountIn(observer, ELocation.Hand) > view.CountIn(seat.Opponent, ELocation.Hand)
                        ? EconomyRound.FirstWithMoreCards : EconomyRound.First;
                case 1:
                    return seat.Crowns == 1 && seat.OpponentCrowns == 0 && !seat.OpponentPassed ? EconomyRound.SecondAfterWin : EconomyRound.None;
                default:
                    return EconomyRound.None;
            }
        }

        private static EconomyStep Step(NState live, EPlayerId observer, GameAction action, bool spyAware)
        {
            if (action.Kind == OptionKind.Pass)
            {
                return EconomyStep.Pass;
            }
            GwCard card = live.View(observer).Card(((NativeStep)action).CardId);
            if ((ELocation)card.Location == ELocation.Leader)
            {
                return EconomyStep.Leader;
            }
            if (spyAware && EconomyOrder.IsDrawTwoSpy(card.TemplateId))
            {
                return EconomyStep.Spy;
            }
            switch (NativeTemplates.Tier(card.TemplateId))
            {
                case ECardTier.Gold:
                    return EconomyStep.Gold;
                case ECardTier.Silver:
                    return EconomyStep.Silver;
                default:
                    return EconomyStep.Bronze;
            }
        }
    }

    public static partial class RootChoice
    {
        // Promote on a native live state.
        public static void Promote(SearchResult result, int index, NState live, NRequest request, SearchSettings settings, List<GameAction> legal)
        {
            RootStat chosen = result.Root[index];
            result.Root.RemoveAt(index);
            result.Root.Insert(0, chosen);
            result.Action = Legal(legal, chosen.Key);
            result.NextRoot = null;
            result.Next = null;
            if (result.Action.Move == null)
            {
                result.NextRoot = chosen.Children;
                RootStat next = chosen.Children?.FirstOrDefault();
                result.Next = next == null ? null
                    : live.Legal(request, new List<string> { chosen.Key }, settings.GroupPlays, neighbourSlots: settings.NeighbourSlots).Find(action => action.Key == next.Key);
            }
        }
    }
}

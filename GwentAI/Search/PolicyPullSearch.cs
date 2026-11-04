using System;
using System.Collections.Generic;
using GwentGameplay;

namespace GwentAI.Search
{
    // The policy pull at the root (SearchSettings.PolicyPull, PolicyPullRule)
    // over a search's root: at the first step of a play decision, the rule's
    // step replaces the search's choice, whether that was the most visited
    // step or the economy tie-break's. It wraps the whole search like
    // EconomyTieBreak, so it ranks the summed statistics of every tree and
    // worker, with their summed prior samples (RootStat.Prior). A pull that
    // does not apply (no prior net, or roots without prior samples) keeps the
    // choice and says so in the decision's record (PolicyPullRecord.Skipped),
    // and once on the console for a missing net.
    public class PolicyPullSearch : ISearch
    {
        private readonly ISearch m_Search;
        private readonly SearchSettings m_Settings;
        // Where the one-time warning goes; null: nowhere.
        public static Action<string> Warn = message => Console.Error.WriteLine(message);
        private static bool s_Warned;

        public PolicyPullSearch(ISearch search, SearchSettings settings)
        {
            m_Search = search;
            m_Settings = settings;
        }

        public IDictionary<ushort, int> Remembered
        {
            get => m_Search.Remembered;
            set => m_Search.Remembered = value;
        }

        public SearchResult Search(GameController live, EPlayerId observer, ARequestAction request, List<GameAction> prefix, int seed, int iterations = 0)
        {
            SearchResult result = m_Search.Search(live, observer, request, prefix, seed, iterations);
            if (!(request is RequestPlayCardAction) || prefix.Count > 0 || result.Root.Count < 2)
            {
                return result;
            }
            result.PolicyPull = PolicyPullRule.Describe(result.Root, m_Settings.PolicyPull, m_Settings.Prior != null, out int index);
            if (index < 0 && m_Settings.Prior == null && !s_Warned)
            {
                s_Warned = true;
                Warn?.Invoke($"PolicyPull: {PolicyPullRule.NoPriorNet}, so the pull keeps the search's choice");
            }
            if (index <= 0)
            {
                return result;
            }
            RootStat first = result.Root[0];
            RootStat chosen = result.Root[index];
            Player seat = live.PlayerManager.GetPlayer(observer);
            List<GameAction> legal = Actions.Legal(request, seat, new List<string>(), m_Settings.GroupPlays, neighbourSlots: m_Settings.NeighbourSlots);
            Actions.RemoveEarlyPass(legal, seat, m_Settings);
            RootChoice.Promote(result, index, request, seat, m_Settings, legal);
            string before = result.TieBreak == null ? "" : $" (after {result.TieBreak})";
            result.TieBreak = $"kl: {first.Key} {first.Visits} {first.MeanText()} -> {chosen.Key} {chosen.Visits} {chosen.MeanText()}{before}";
            return result;
        }
    }
}

using System;
using System.Collections.Generic;
using GwentGameplay;

namespace GwentAI.Search
{
    // The root sample (SearchSettings.RootSample, RootSampleRule) over a
    // search's root: at the first step of a play decision, the drawn step
    // replaces the search's choice, whatever chose it (the most visited step,
    // the economy tie-break, the policy pull or the second look). It wraps the
    // whole search, outermost, so it draws from the summed statistics of every
    // tree and worker, with their summed prior samples (RootStat.Prior). A
    // sample that does not apply (no prior net, or roots without prior
    // samples) keeps the choice and says so in the decision's record
    // (RootSampleRecord.Skipped), and once on the console for a missing net.
    public partial class RootSampleSearch : ISearch
    {
        private readonly ISearch m_Search;
        private readonly SearchSettings m_Settings;
        // Where the one-time warning goes; null: nowhere.
        public static Action<string> Warn = message => Console.Error.WriteLine(message);
        private static bool s_Warned;

        public RootSampleSearch(ISearch search, SearchSettings settings)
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
            int index = Draw(result, seed, (int)request.GetRequestType());
            if (index <= 0)
            {
                return result;
            }
            RootStat first = result.Root[0];
            Player seat = live.PlayerManager.GetPlayer(observer);
            List<GameAction> legal = Actions.Legal(request, seat, new List<string>(), m_Settings.GroupPlays, neighbourSlots: m_Settings.NeighbourSlots);
            Actions.RemoveEarlyPass(legal, seat, m_Settings);
            RootChoice.Promote(result, index, request, seat, m_Settings, legal);
            // The drawn step's subtree is thin (the search spent its visits
            // elsewhere): its row or target comes from a fresh search.
            result.Next = null;
            result.NextRoot = null;
            Describe(result, first);
            return result;
        }

        // The rule's choice over the result's root, recorded in the result;
        // -1 or 0 keep the search's choice.
        private int Draw(SearchResult result, int seed, int requestType)
        {
            result.RootSample = RootSampleRule.Describe(result.Root, m_Settings.RootSample, m_Settings.PriorTemperature, m_Settings.Prior != null,
                                                        seed, 0, requestType, out int index);
            if (index < 0 && m_Settings.Prior == null && !s_Warned)
            {
                s_Warned = true;
                Warn?.Invoke($"RootSample: {RootSampleRule.NoPriorNet}, so the sample keeps the search's choice");
            }
            return index;
        }

        // The change in the decision's tie-break text, after any tie-break
        // before it.
        private static void Describe(SearchResult result, RootStat first)
        {
            RootStat chosen = result.Root[0];
            string before = result.TieBreak == null ? "" : $" (after {result.TieBreak})";
            result.TieBreak = $"rs: {first.Key} {first.Visits} {first.MeanText()} -> {chosen.Key} {chosen.Visits} {chosen.MeanText()}{before}";
        }
    }
}

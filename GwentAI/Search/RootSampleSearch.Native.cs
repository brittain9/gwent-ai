using System;
using System.Collections.Generic;
using GwentAI.Native;
using GwentGameplay;

namespace GwentAI.Search
{
    // The root sample over a native search (GWENT_NATIVE=1): the same rule and
    // draw as RootSampleSearch.cs, so a managed and a native game draw alike.
    public partial class RootSampleSearch : INativeSearch
    {
        public SearchResult Search(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, int seed, int iterations = 0)
        {
            INativeSearch search = m_Search as INativeSearch ??
                                   throw new NotSupportedException($"{NativeEngine.Variable}=1: {m_Search.GetType().Name} has no native search");
            SearchResult result = search.Search(live, observer, request, prefix, seed, iterations);
            if (request.Type != ERequestType.PlayCard || prefix.Count > 0 || result.Root.Count < 2)
            {
                return result;
            }
            int index = Draw(result, seed, (int)request.Type);
            if (index <= 0)
            {
                return result;
            }
            RootStat first = result.Root[0];
            List<GameAction> legal = live.Legal(request, new List<string>(), m_Settings.GroupPlays, neighbourSlots: m_Settings.NeighbourSlots);
            Actions.RemoveEarlyPass(legal, live, observer, m_Settings);
            RootChoice.Promote(result, index, live, request, m_Settings, legal);
            // The drawn step's subtree is thin (the search spent its visits
            // elsewhere): its row or target comes from a fresh search.
            result.Next = null;
            result.NextRoot = null;
            Describe(result, first);
            return result;
        }
    }
}

using System;
using GwentAI.Native;

namespace GwentAI.Search
{
    // The lifetime of what a native search holds in the engine, and the native worker's early
    // check (GWENT_NATIVE_WORKER, GwentAI/Practice/SearchWorker.cs). A long process (the search
    // worker) keeps one Ismcts, so one engine agent with its nets, for a game's setup and frees
    // it with Dispose; a search that makes a new Ismcts a decision without Dispose leaves an
    // agent in the engine for each (stage C's review: this leak blocks stage D). The tree is made
    // and freed in each search (ExploreSearch); the agent lives here. The managed search holds
    // nothing in the engine, so Dispose on it frees nothing.
    public partial class Ismcts : IDisposable
    {
        public void Dispose()
        {
            if (m_Agent != NativeSearchAbi.AgentNone)
            {
                NativeEngine.search_agent_free(m_AgentEngine, m_Agent);
                m_Agent = NativeSearchAbi.AgentNone;
            }
            m_AgentOf = null;
            m_AgentBeliefOf = null;
            FreeCopy();
            foreach (Ismcts helper in m_Helpers ?? new Ismcts[0])
            {
                helper.Dispose();
            }
            m_Helpers = null;
        }

        // Why this search cannot run in the engine (the refusals Search would throw at its first
        // decision, and an agent the engine cannot be given: a net without file bytes, an
        // evaluator without a native form), or null when it can. Makes the agent now, so the
        // answer holds for every later decision. Work checkpoints and a root restriction are
        // per search and stay with the caller. A play-out policy is refused here though the search
        // runs it: no worker gate covers it yet (NativeRefusal.WorkerPolicy).
        public string NativeWorkerRefusal()
        {
            string policy = NativeRefusal.WorkerPolicy(m_AgentSettings.RolloutPolicy != null);
            if (policy != null)
            {
                return policy;
            }
            try
            {
                RefuseUnported(m_AgentSettings, m_Belief);
                RefuseUnportedSearch(m_AgentSettings, m_Belief);
                Agent(NativeEngine.Eng);
                return null;
            }
            catch (NotSupportedException exception)
            {
                return exception.Message;
            }
        }

        // The engine agent's handle, AgentNone without one (the lifetime check reads it).
        public uint AgentHandle => m_Agent;
    }
}

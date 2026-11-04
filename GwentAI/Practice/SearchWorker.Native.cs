using System;
using System.Collections.Generic;
using System.Diagnostics;
using GwentAI.Native;
using GwentAI.Search;
using GwentGameplay;

namespace GwentAI.Practice
{
    // The search worker's native path (GWENT_NATIVE_WORKER=1, stage D; memo
    // the search design). A setup makes the context's search once: one
    // Ismcts, so one engine agent with its nets, for the game, freed with the context. A search
    // rebuilds the live game in the engine (NativeReplica), compares its fingerprint with the
    // coordinator's as the managed worker does, and searches it with st_search. Anything the
    // engine does not run goes to the managed worker for that decision, with the reason in the
    // log and a count: a refused setting, a work-budget or second-look search, a replay that
    // fails, a fingerprint that differs.
    public partial class SearchWorker
    {
        // Native replica and search for a context; the reason in NativeReason when refused.
        private void PrepareNative(Context context)
        {
            WorkerMessage setup = context.Setup;
            SearchSettings settings = WorkerSettings(setup.Parameters, 0, 0);
            if (settings.CloneExact)
            {
                // The engine's copy of a game is the exact copy (the repairs :cx makes in the
                // managed copy are the engine's own rules); the identity of the two workers with
                // :cx on both is gate 2 of stage D, and the headless host keeps refusing it.
                settings.CloneExact = false;
                m_Log($"setup {setup.Context}: exact game copies (:cx) are the engine's own copy; the native search runs without the setting");
            }
            Ismcts search = null;
            string reason;
            try
            {
                search = new Ismcts(settings, context.Belief);
                reason = search.NativeWorkerRefusal();
            }
            catch (Exception exception)
            {
                // An engine that fails (an agent it refuses, a net file it cannot read) is a
                // refusal like any other: the connection stays and the managed worker searches.
                reason = exception.GetType().Name + ": " + exception.Message;
            }
            if (reason != null)
            {
                try
                {
                    search?.Dispose();
                }
                catch (Exception exception)
                {
                    m_Log($"setup {setup.Context}: freeing the refused search failed: {exception.Message}");
                }
                context.NativeReason = reason;
                m_Log($"setup {setup.Context}: the native worker does not run this search ({reason}); the managed worker takes its decisions");
                return;
            }
            context.Native = search;
            context.NativeSettings = settings;
        }

        // The search of the native path. False before anything is sent: the managed worker
        // takes this decision.
        private bool SearchNative(WorkerMessage search, Context context, Stopwatch clock)
        {
            string reason = Eligible(search, context);
            if (reason == null)
            {
                reason = ReplayNative(search, context, clock, out NRequest request, out List<GameAction> prefix, out List<string> keys, out string fingerprint);
                if (reason == null)
                {
                    reason = RunNative(search, context, clock, request, prefix, fingerprint);
                    if (reason == null)
                    {
                        return true;
                    }
                }
            }
            m_Log($"search {search.Id}: the managed worker takes this decision ({reason}); native {m_NativeSearches}, managed {m_ManagedSearches + 1}");
            return false;
        }

        private static string Eligible(WorkerMessage search, Context context)
        {
            return context.Native == null ? "setup refused: " + context.NativeReason
                : search.RootKeys != null ? "second look (root restriction)"
                : search.CheckpointUnits > 0 ? "work-budget checkpoints"
                : search.Hidden != null ? "oracle hidden state"
                : null;
        }

        // Rebuilds the live game in the engine and checks it against the coordinator's. Null when
        // all is well; otherwise why the managed worker must take the decision.
        private string ReplayNative(WorkerMessage search, Context context, Stopwatch clock, out NRequest request, out List<GameAction> prefix, out List<string> keys,
                                    out string fingerprint)
        {
            request = default(NRequest);
            prefix = new List<GameAction>();
            keys = new List<string>();
            fingerprint = null;
            WorkerMessage setup = context.Setup;
            m_NativeReplica?.Dispose();
            m_NativeReplica = null;
            EPlayerId seat = (EPlayerId)Enum.Parse(typeof(EPlayerId), setup.Observer);
            ERequestType type = (ERequestType)Enum.Parse(typeof(ERequestType), search.Request);
            try
            {
                m_NativeReplica = new NativeReplica(setup.Seed, setup.Starting, setup.P1, setup.P2, search.Moves ?? new List<string>());
                NRequest? reached = m_NativeReplica.Reach(seat, type, out string error);
                if (reached == null)
                {
                    return "native replay failed: " + error;
                }
                request = reached.Value;
                NState state = m_NativeReplica.State;
                bool groupPlays = context.NativeSettings.GroupPlays;
                bool neighbourSlots = context.NativeSettings.NeighbourSlots;
                foreach (string key in search.Prefix ?? new List<string>())
                {
                    GameAction step = state.Legal(request, keys, groupPlays, seat, neighbourSlots).Find(action => action.Key == key);
                    if (step == null)
                    {
                        return $"prefix step {key} is not legal in the native replay";
                    }
                    prefix.Add(step);
                    keys.Add(key);
                }
                fingerprint = NativeFingerprint.Of(state, seat, request, keys, groupPlays, neighbourSlots);
                // The count of draws the live game made, as gate 1 compares it: a replay that
                // differs in what the fingerprint does not show (a board detail) differs here.
                if (search.Draws != null && search.Draws.Value != state.Header.RngCalls)
                {
                    return $"the native replay made {state.Header.RngCalls} random draws after {m_NativeReplica.Applied} moves, the live game {search.Draws.Value}";
                }
            }
            catch (Exception exception)
            {
                return "native replay threw: " + exception.GetType().Name + ": " + exception.Message;
            }
            if (search.Fingerprint != null && search.Fingerprint != fingerprint)
            {
                return $"the native replay differs from the live game after {m_NativeReplica.Applied} moves\n  live:   {search.Fingerprint}\n  native: {fingerprint}";
            }
            return null;
        }

        // The native search proper: the managed worker's reports (ready, progress at
        // ProgressEveryMs, done) and its stop rule, on the engine's tree.
        // Null when the search was done and reported; otherwise why the managed worker must take it
        // (the engine failed before the stop: the coordinator has had a ready and some progress, and
        // the managed worker's own ready and roots replace them).
        private string RunNative(WorkerMessage search, Context context, Stopwatch clock, NRequest request, List<GameAction> prefix, string fingerprint)
        {
            double replayMs = clock.Elapsed.TotalMilliseconds;
            EPlayerId seat = (EPlayerId)Enum.Parse(typeof(EPlayerId), context.Setup.Observer);
            Send(new WorkerMessage { Type = WorkerMessage.Ready, Id = search.Id, Fingerprint = fingerprint, Hidden = null, ReplayMs = replayMs, Updates = m_NativeReplica.Updates });
            bool stopped = false;
            long lastProgress = 0;
            Ismcts ismcts = context.Native;
            context.NativeSettings.Iterations = search.Iterations;
            context.NativeSettings.TimeBudgetMs = search.TimeBudgetMs;
            ismcts.Remembered = WorkerMessage.RememberedMap(search.Remembered);
            ismcts.Monitor = (iteration, ranked) =>
            {
                if (m_Stream.DataAvailable)
                {
                    string line = m_In.ReadLine();
                    WorkerMessage message = line == null ? null : WorkerMessage.Parse(line);
                    if (message == null || (message.Type == WorkerMessage.Stop && message.Id == search.Id))
                    {
                        stopped = true;
                        return false;
                    }
                }
                if (clock.ElapsedMilliseconds - lastProgress >= ProgressEveryMs)
                {
                    lastProgress = clock.ElapsedMilliseconds;
                    Send(new WorkerMessage { Type = WorkerMessage.Progress, Id = search.Id, Iterations = iteration, Roots = RootReport.Of(ranked, false) });
                }
                return true;
            };
            SearchResult result;
            try
            {
                result = ismcts.Search(m_NativeReplica.State, seat, request, prefix, search.SearchSeed);
            }
            catch (Exception ex)
            {
                if (stopped)
                {
                    Fail(search, "native search failed: " + ex.Message);
                    return null;
                }
                return "native error: " + ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                ismcts.Monitor = null;
            }
            m_NativeSearches++;
            WorkerMessage done = WorkerMessage.DoneOf(search.Id, result);
            done.Native = true;
            Send(done);
            m_Log($"search {search.Id} {search.Context}: {search.Request} after {m_NativeReplica.Applied} moves, native replay {replayMs:F0} ms ({m_NativeReplica.Updates} updates), " +
                  $"{result.Iterations} iterations in {clock.ElapsedMilliseconds - (long)replayMs} ms{(stopped ? " (stopped)" : "")}, best {result.Root[0].Key}; native {m_NativeSearches}, managed {m_ManagedSearches}");
            return null;
        }
    }
}

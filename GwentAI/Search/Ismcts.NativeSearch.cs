using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using GwentAI.Learn;
using GwentAI.Native;
using GwentGameplay;

namespace GwentAI.Search
{
    // GWENT_NATIVE_SEARCH (stage C, the search design): the tree
    // of Ismcts.Explore runs in the engine (st_search, gwent_engine_search.h). The host keeps
    // what the plan leaves it: the stopping rule (Continue, the Monitor), FairAgent, Finish, the
    // tie-breaks, the records and the work budget. The engine runs slices of iterations on one
    // tree; the host reads the root statistics between slices and after the last, rebuilds the
    // Node tree Finish reads, and goes on exactly as the managed search does.
    //
    // GWENT_NATIVE_SEARCH=check runs both on the same seed: the engine's tree, then
    // ExploreTwin, and fails with the first difference in the root statistics, the counters or
    // the search generator's state.
    public partial class Ismcts
    {
        private IntPtr m_AgentEngine;
        private uint m_Agent = NativeSearchAbi.AgentNone;
        private SearchSettings m_AgentOf;
        private Belief m_AgentBeliefOf;
        // The search generator's state after the engine's last tree (the check's comparison).
        private ulong m_NativeRngState;

        private SearchResult Explore(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, int seed, int iterations, out Node[] roots)
        {
            // The managed tree on the native state (GWENT_NATIVE=1 alone) reads the pass rules through
            // Actions.Native.cs, which has no card-lead facts: refused here, as RefuseUnportedSearch
            // refuses it for the engine's tree.
            string cardLead = NativeRefusal.CardLead(m_Settings.EarlyPassCardLead);
            if (cardLead != null)
            {
                throw new NotSupportedException($"{NativeEngine.Variable}=1: the native engine does not run {cardLead}");
            }
            if (!NativeEngine.SearchOn)
            {
                return ExploreTwin(live, observer, request, prefix, seed, iterations, out roots);
            }
            SearchResult native = ExploreSearch(live, observer, request, prefix, seed, iterations, out Node[] nativeRoots);
            if (!NativeEngine.SearchCheck)
            {
                roots = nativeRoots;
                return native;
            }
            ulong nativeState = m_NativeRngState;
            SearchResult twin = ExploreTwin(live, observer, request, prefix, seed, iterations, out roots);
            string difference = FirstDifference(native, nativeRoots, nativeState, twin, roots, (m_Random as SplitMixRandom)?.State);
            if (difference != null)
            {
                throw new InvalidOperationException($"{NativeEngine.SearchVariable}=check: the engine's tree differs from the host's at {request.Type} " +
                                                    $"(request {request.Id}, seed {seed}): {difference}");
            }
            return twin;
        }

        // The settings the native search does not run (NativeRefusal.SearchGaps), and the
        // callbacks of a work-budget worker, which stage D brings.
        private void RefuseUnportedSearch(SearchSettings settings, Belief belief)
        {
            NativeGap gaps = NativeRefusal.SearchGaps(settings.Oracle, settings.HandOracle, settings.ListOracle, settings.Worlds, settings.MastEpsilon >= 0,
                settings.OpponentPolicy != null, settings.ClassBPolicy != null, settings.Cutoff > 0 || settings.Mid != null || settings.MidNet != null,
                RootOnly != null, settings.SearchRandom, belief.ArenaDeck || belief.ArenaDraftModel);
            if (gaps != NativeGap.None)
            {
                throw new NotSupportedException($"{NativeEngine.SearchVariable}=1: the native search does not run {NativeRefusal.Describe(gaps)}");
            }
            string numbers = NativeRefusal.SearchNumbers(settings.PriorTemperature, settings.PriorSamples);
            if (numbers != null)
            {
                throw new NotSupportedException($"{NativeEngine.SearchVariable}=1: the native search does not run {numbers}");
            }
            string cardLead = NativeRefusal.CardLead(settings.EarlyPassCardLead);
            if (cardLead != null)
            {
                throw new NotSupportedException($"{NativeEngine.SearchVariable}=1: the native search does not run {cardLead}");
            }
            if (CheckpointUnits > 0)
            {
                throw new NotSupportedException($"{NativeEngine.SearchVariable}=1: the native search does not run work checkpoints yet (stage D, the search workers)");
            }
        }

        private unsafe SearchResult ExploreSearch(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, int seed, int iterations, out Node[] roots)
        {
            m_Observer = observer;
            m_RootType = request.Type;
            m_RootRequestId = request.Id;
            m_Prefix = prefix;
            m_RootRound = live.Header.RoundIndex + (m_RootType == ERequestType.Mulligan ? 1 : 0);
            m_HorizonRound = m_RootRound + (m_Settings.TwoRoundHorizon && m_RootRound == 0 && m_RootType != ERequestType.Mulligan ? 1 : 0);
            SearchResult result = m_Result = new SearchResult();
            Budget(m_Settings, m_RootType, out int budget, out m_IterationBudget);
            if (iterations > 0)
            {
                m_IterationBudget = m_RootType == ERequestType.Mulligan ? (int)(iterations * m_Settings.MulliganScale) : iterations;
            }
            IntPtr eng = NativeEngine.Eng;
            uint agent = Agent(eng);
            uint tree = NativeSearchAbi.TreeNone;
            NativeEngine.Check(NativeEngine.tree_new(eng, agent, &tree), "tree_new");
            try
            {
                uint[] prefixKeys = prefix.Select(step => NativeEngine.KeyId(step.Key)).ToArray();
                KeyValuePair<ushort, int>[] remembered = Remembered == null ? new KeyValuePair<ushort, int>[0] : Remembered.ToArray();
                ushort[] rememberedIds = remembered.Select(pair => pair.Key).ToArray();
                int[] rememberedTemplates = remembered.Select(pair => pair.Value).ToArray();
                GwSearchResult last = default(GwSearchResult);
                int done = 0;
                // The engine stops at the cap; the stopping rule (Extend) may run past the budget.
                int cap = NativeSearchPlan.Cap(m_Settings.Extend, m_IterationBudget);
                fixed (uint* prefixPointer = prefixKeys.Length > 0 ? prefixKeys : new uint[1])
                fixed (ushort* idsPointer = rememberedIds.Length > 0 ? rememberedIds : new ushort[1])
                fixed (int* templatesPointer = rememberedTemplates.Length > 0 ? rememberedTemplates : new int[1])
                {
                    GwSearchSettings settings = SearchSettingsOf(m_Settings, observer, request.Id, prefixKeys.Length, prefixPointer, remembered.Length, idsPointer,
                                                                 templatesPointer, cap);
                    System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                    while (ContinueNative(done, clock.ElapsedMilliseconds, budget, eng, tree, last.NRoots))
                    {
                        settings.Resume = done == 0 ? 0 : 1;
                        NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_search(eng, tree, live.Handle, &settings, seed, NativeSearchPlan.Slice(done, m_IterationBudget, m_Settings.Extend, budget, Monitor != null), 0, &last), "st_search");
                        if (last.Iterations <= done)
                        {
                            throw new InvalidOperationException($"st_search made no progress at iteration {done}");
                        }
                        done = last.Iterations;
                    }
                }
                roots = new[] { new Node { Mover = observer, Visits = done } };
                if (done > 0)
                {
                    foreach (RootEntry entry in ReadRoots(eng, tree, last.NRoots, observer))
                    {
                        if (entry.Parent < 0)
                        {
                            roots[0].Children[entry.Key] = entry.Node;
                        }
                    }
                }
                m_NativeRngState = last.RngState;
                Fill(result, last);
                return result;
            }
            finally
            {
                NativeEngine.tree_free(eng, tree);
            }
        }

        // Ismcts.Continue on the engine's tree: the same test before each iteration.
        private unsafe bool ContinueNative(int i, long elapsedMs, int budgetMs, IntPtr eng, uint tree, int rootCount)
        {
            double used = Math.Max((double)i / m_IterationBudget, budgetMs > 0 ? (double)elapsedMs / budgetMs : 0);
            Func<List<RootStat>> ranked = () => i == 0 ? new List<RootStat>() : Rank(new[] { ReadRoots(eng, tree, rootCount, m_Observer).Where(entry => entry.Parent < 0).Select(entry => entry.Stat) });
            if (Monitor != null && i % MonitorEvery == 0 && !Monitor(i, ranked()))
            {
                return false;
            }
            if (StopEarly(i, used, elapsedMs, ranked))
            {
                return false;
            }
            if (m_Settings.Extend <= 1 || used < 0.5)
            {
                return used < 1;
            }
            return Continue(m_Settings, m_RootType, used, ranked);
        }

        private static unsafe GwSearchSettings SearchSettingsOf(SearchSettings settings, EPlayerId observer, int requestId, int nPrefix, uint* prefix,
                                                                int nRemembered, ushort* rememberedIds, int* rememberedTemplates, int iterationBudget)
        {
            GwSearchSettings output = default(GwSearchSettings);
            output.Prefix = prefix;
            output.RememberedIds = rememberedIds;
            output.RememberedTemplates = rememberedTemplates;
            output.Exploration = settings.Exploration;
            output.OpponentExploration = settings.OpponentExploration;
            output.CPuct = settings.CPuct;
            output.FirstPlayReduction = settings.FirstPlayReduction;
            output.PriorTemperature = settings.PriorTemperature;
            output.Margin = settings.Margin;
            output.PassWhenAhead = settings.PassWhenAhead;
            output.DryPass = settings.DryPass;
            output.KeepPremium = settings.KeepPremium;
            output.ThreatAware = settings.ThreatAware;
            output.Observer = (int)observer;
            output.RequestId = requestId;
            output.NPrefix = nPrefix;
            output.NRemembered = nRemembered;
            output.Unported = 0;
            output.IterationBudget = iterationBudget;
            output.PriorSamples = settings.PriorSamples;
            output.TreeDepth = settings.TreeDepth;
            output.GroupPlays = settings.GroupPlays ? 1 : 0;
            output.NoEarlyPass = settings.NoEarlyPass ? 1 : 0;
            output.EarlyPassHand = settings.EarlyPassHand;
            output.EarlyPassMargin = settings.EarlyPassMargin;
            output.NoResign = settings.NoResign ? 1 : 0;
            output.PassRulesAtRoot = settings.PassRulesAtRoot ? 1 : 0;
            output.TwoRoundHorizon = settings.TwoRoundHorizon ? 1 : 0;
            output.MaxUpdates = settings.MaxUpdates;
            output.TieMargin = settings.TieMargin ? 1 : 0;
            output.ChaseLimit = settings.ChaseLimit;
            output.Aim = settings.RolloutAim ? 1 : 0;
            output.OpponentStyle = settings.OpponentStyle ? 1 : 0;
            output.OpponentAnswers = settings.OpponentAnswers ? 1 : 0;
            output.SelfPlayStyle = settings.SelfPlayStyle ? 1 : 0;
            output.NeighbourSlots = settings.NeighbourSlots ? 1 : 0;
            return output;
        }

        // --- the result -------------------------------------------------------

        private sealed class RootEntry
        {
            public int Parent;
            public string Key;
            public Node Node;
            public RootStat Stat;
        }

        // The root children, then their own children (tree_roots), as nodes: Finish reads their
        // statistics alone.
        private static unsafe List<RootEntry> ReadRoots(IntPtr eng, uint tree, int count, EPlayerId observer)
        {
            GwRootStat[] stats = new GwRootStat[Math.Max(1, count)];
            int n;
            fixed (GwRootStat* output = stats)
            {
                n = NativeEngine.Check(NativeEngine.tree_roots(eng, tree, output, stats.Length), "tree_roots");
            }
            if (n > stats.Length)
            {
                throw new InvalidOperationException($"tree_roots wrote {n} statistics for a search that counted {count}");
            }
            List<RootEntry> entries = new List<RootEntry>(n);
            for (int i = 0; i < n; i++)
            {
                GwRootStat stat = stats[i];
                string key = NativeEngine.KeyText(stat.Key);
                entries.Add(new RootEntry
                {
                    Parent = stat.Parent,
                    Key = key,
                    Node = new Node
                    {
                        Mover = observer, Visits = stat.Visits, Reward = stat.Reward, RewardSquares = stat.RewardSquares,
                        Margin = stat.Margin, MarginSquares = stat.MarginSquares, MarginCount = stat.MarginCount,
                        PriorSum = stat.PriorSum, PriorCount = stat.PriorCount,
                    },
                    Stat = new RootStat
                    {
                        Key = key, Visits = stat.Visits, Reward = stat.Reward, RewardSquares = stat.RewardSquares,
                        Margin = stat.Margin, MarginSquares = stat.MarginSquares, MarginCount = stat.MarginCount,
                        PriorSum = stat.PriorSum, PriorCount = stat.PriorCount,
                    },
                });
            }
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Parent >= 0)
                {
                    entries[entries[i].Parent].Node.Children[entries[i].Key] = entries[i].Node;
                }
            }
            return entries;
        }

        // SearchResult and the work tally from the engine's counters, the fields Explore
        // fills (the profile in ms, from the engine's ns).
        private unsafe void Fill(SearchResult result, GwSearchResult last)
        {
            result.Iterations = last.Iterations;
            result.Unfinished = last.Unfinished;
            result.Evaluated = last.Evaluated;
            result.ShownMismatches = last.ShownMismatches;
            result.DeckStatesLost = last.DeckStatesLost;
            result.Updates = last.Updates;
            result.CloneMs = last.CloneNs / 1e6;
            result.DeterminizeMs = last.DeterminizeNs / 1e6;
            result.RunMs = last.RunNs / 1e6;
            result.DecideMs = last.DecideNs / 1e6;
            if (last.HasStall != 0)
            {
                result.Stall = $"native state={last.Stall[0]} current={last.Stall[1]} round={last.Stall[2]} queued={last.Stall[3]} instances={last.Stall[4]} updates={last.Stall[5]}";
            }
            // The managed search reads each net's own counters, so a net two slots share (the bench loads a path once:
            // :pixi0:poxi0) counts the calls of both: the prior's calls and fallbacks include the play-out policy's, and
            // the play-out policy's passes include the tree prior's (the opponent prior is its own instance).
            bool shared = m_Settings.RolloutPolicy != null && ReferenceEquals(m_Settings.RolloutPolicy, m_Settings.Prior);
            long treePriorCalls = last.PriorCalls - last.OpponentPriorCalls;
            if (m_Settings.Prior != null)
            {
                result.PriorCalls = last.PriorCalls + (shared ? last.RolloutCalls : 0);
                result.HiddenFallbacks = last.HiddenFallbacks + (shared ? last.RolloutFallbacks : 0);
            }
            WorkTally tally = new WorkTally
            {
                Simulations = last.Iterations,
                Actions = last.Actions,
                ValuePasses = last.ValuePasses,
                RolloutPasses = m_Settings.RolloutPolicy == null ? 0 : last.RolloutCalls + (shared ? treePriorCalls : 0),
                PriorPasses = m_Settings.Prior == null ? 0 : last.PriorCalls + (shared ? last.RolloutCalls : 0),
            };
            tally.Units = WorkWeights.Units(tally.Simulations, tally.Actions, tally.ValuePasses, tally.RolloutPasses, tally.PriorPasses);
            result.Work = tally;
            m_Actions = last.Actions;
        }

        // --- the agent --------------------------------------------------------

        // The engine's agent for these settings and belief: made once and kept while they are the
        // same objects. A net or model crosses as a file named by its content (NativeFiles).
        private unsafe uint Agent(IntPtr eng)
        {
            if (m_Agent != NativeSearchAbi.AgentNone && m_AgentEngine == eng && ReferenceEquals(m_AgentOf, m_Settings) && ReferenceEquals(m_AgentBeliefOf, m_Belief))
            {
                return m_Agent;
            }
            if (m_Agent != NativeSearchAbi.AgentNone && m_AgentEngine == eng)
            {
                NativeEngine.search_agent_free(eng, m_Agent);
            }
            string linear, net;
            double weight;
            int fromRound;
            EvaluatorFiles(m_Settings.Evaluator, out linear, out net, out weight, out fromRound);
            List<IntPtr> strings = new List<IntPtr>();
            try
            {
                GwSearchAgent agent = default(GwSearchAgent);
                agent.PriorNet = Utf8(PolicyFile(m_Settings.Prior), strings);
                agent.OpponentPriorNet = Utf8(PolicyFile(m_Settings.OpponentPrior), strings);
                agent.ValueNet = Utf8(net, strings);
                agent.Evaluator = Utf8(linear, strings);
                agent.MetaJson = Utf8(m_Belief.MetaJson(), strings);
                agent.NetWeight = weight;
                agent.HandBias = m_Belief.HandBias;
                agent.AnswerBias = m_Belief.AnswerBias;
                agent.NetFromRound = fromRound;
                agent.KeepDeckState = m_Belief.KeepDeckState ? 1 : 0;
                agent.PosteriorDecks = m_Belief.PosteriorDecks ? 1 : 0;
                agent.OpponentStyle = m_Belief.OpponentStyle ? 1 : 0;
                agent.SelfPlayStyle = m_Belief.SelfPlayStyle ? 1 : 0;
                agent.Unported = 0;
                agent.CreatedFaceDown = m_Belief.CreatedFaceDown ? 1 : 0;
                agent.ArmedFaceDown = m_Belief.ArmedFaceDown ? 1 : 0;
                agent.WeightedFaceDown = m_Belief.WeightedFaceDown ? 1 : 0;
                agent.ShuffleOpponentDeck = m_Belief.ShuffleOpponentDeck ? 1 : 0;
                agent.RolloutNet = Utf8(PolicyFile(m_Settings.RolloutPolicy), strings);
                agent.RolloutTemperature = m_Settings.RolloutTemperature;
                agent.RolloutFromRound = m_Settings.RolloutPolicyFromRound;
                agent.RolloutFolded = m_Settings.RolloutFolded ? 1 : 0;
                uint handle = NativeSearchAbi.AgentNone;
                NativeEngine.Check(NativeEngine.search_agent_new(eng, &agent, &handle), "search_agent_new");
                m_Agent = handle;
            }
            finally
            {
                foreach (IntPtr text in strings)
                {
                    Marshal.FreeHGlobal(text);
                }
            }
            m_AgentEngine = eng;
            m_AgentOf = m_Settings;
            m_AgentBeliefOf = m_Belief;
            return m_Agent;
        }

        private static unsafe byte* Utf8(string text, List<IntPtr> allocated)
        {
            if (text == null)
            {
                return null;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            IntPtr memory = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            Marshal.WriteByte(memory, bytes.Length, 0);
            allocated.Add(memory);
            return (byte*)memory;
        }

        private static string PolicyFile(PolicyNet net)
        {
            if (net == null)
            {
                return null;
            }
            return NativeFiles.Write(net.Bytes ?? throw new NotSupportedException($"{NativeEngine.SearchVariable}=1: the policy net {net.Name} has no file bytes (build it with Load or FromBytes)"), ".pnet");
        }

        // The evaluator as the agent takes it: the linear model's file, the value net's file, the
        // blend's weight on the net (negative: the net alone) and the round the net scores from.
        // Shapes: none (play to the end), Evaluator, Evaluator + ValueNet through a Blend and/or a
        // RoundGate (AgentSettings.GateNet).
        private static void EvaluatorFiles(IRoundEvaluator evaluator, out string linear, out string net, out double weight, out int fromRound)
        {
            linear = null;
            net = null;
            weight = -1;
            fromRound = 0;
            if (evaluator == null)
            {
                return;
            }
            IRoundEvaluator inner = evaluator;
            Evaluator gateLinear = null;
            if (inner is RoundGateEvaluator gate)
            {
                fromRound = gate.FromRound;
                gateLinear = gate.Linear as Evaluator;
                inner = gate.Net;
            }
            if (inner is BlendEvaluator blend)
            {
                weight = blend.NetWeight;
                gateLinear = gateLinear ?? blend.Linear as Evaluator;
                inner = blend.Net;
            }
            if (inner is Evaluator plain && gateLinear == null && fromRound == 0)
            {
                linear = EvaluatorFile(plain);
                return;
            }
            ValueNet valueNet = inner as ValueNet;
            if (valueNet == null || gateLinear == null)
            {
                throw new NotSupportedException($"{NativeEngine.SearchVariable}=1: the evaluator {evaluator.GetType().Name} has no native form (a linear evaluator, or one with a value net)");
            }
            linear = EvaluatorFile(gateLinear);
            net = NativeFiles.Write(valueNet.Bytes ?? throw new NotSupportedException($"{NativeEngine.SearchVariable}=1: the value net {valueNet.Name} has no file bytes"), ".vnet");
        }

        private static string EvaluatorFile(Evaluator evaluator)
        {
            if (evaluator.Json == null)
            {
                throw new NotSupportedException($"{NativeEngine.SearchVariable}=1: the evaluator has no source text (build it with Load or Parse)");
            }
            return NativeFiles.Write(Encoding.UTF8.GetBytes(evaluator.Json), ".json");
        }

        // --- the check ----------------------------------------------------------

        // The first difference between the engine's search and the host's, as text; null when
        // equal in every root statistic (bits), the counters the records carry, and the
        // generator's state.
        private static string FirstDifference(SearchResult a, Node[] aRoots, ulong aState, SearchResult b, Node[] bRoots, ulong? bState)
        {
            if (a.Iterations != b.Iterations) return $"iterations {a.Iterations} != {b.Iterations}";
            if (a.Unfinished != b.Unfinished) return $"unfinished {a.Unfinished} != {b.Unfinished}";
            if (a.Evaluated != b.Evaluated) return $"evaluated {a.Evaluated} != {b.Evaluated}";
            if (a.Updates != b.Updates) return $"updates {a.Updates} != {b.Updates}";
            if (a.ShownMismatches != b.ShownMismatches) return $"shown mismatches {a.ShownMismatches} != {b.ShownMismatches}";
            if (a.DeckStatesLost != b.DeckStatesLost) return $"deck states lost {a.DeckStatesLost} != {b.DeckStatesLost}";
            if (a.PriorCalls != b.PriorCalls) return $"prior calls {a.PriorCalls} != {b.PriorCalls}";
            if (a.HiddenFallbacks != b.HiddenFallbacks) return $"hidden fallbacks {a.HiddenFallbacks} != {b.HiddenFallbacks}";
            if (a.Work.Actions != b.Work.Actions) return $"actions {a.Work.Actions} != {b.Work.Actions}";
            if (a.Work.ValuePasses != b.Work.ValuePasses) return $"value passes {a.Work.ValuePasses} != {b.Work.ValuePasses}";
            if (a.Work.PriorPasses != b.Work.PriorPasses) return $"prior passes {a.Work.PriorPasses} != {b.Work.PriorPasses}";
            if (a.Work.RolloutPasses != b.Work.RolloutPasses) return $"rollout passes {a.Work.RolloutPasses} != {b.Work.RolloutPasses}";
            if (a.Work.Units != b.Work.Units) return $"work units {a.Work.Units} != {b.Work.Units}";
            if ((a.Stall == null) != (b.Stall == null)) return $"stall {a.Stall ?? "none"} != {b.Stall ?? "none"}";
            string roots = FirstDifference("root", aRoots[0].Children, bRoots[0].Children, 1);
            if (roots != null) return roots;
            if (bState != null && aState != bState.Value) return $"generator state {aState:x16} != {bState.Value:x16}";
            return null;
        }

        // The engine returns the root's children and their children (RootStat.Children) and no
        // deeper, so the comparison goes NativeSearchPlan.CompareLevels levels down.
        private static string FirstDifference(string path, Dictionary<string, Node> a, Dictionary<string, Node> b, int level)
        {
            foreach (string key in a.Keys.Concat(b.Keys.Where(key => !a.ContainsKey(key))).OrderBy(key => key, StringComparer.Ordinal))
            {
                if (!a.TryGetValue(key, out Node x)) return $"{path}/{key}: missing in the engine's tree";
                if (!b.TryGetValue(key, out Node y)) return $"{path}/{key}: missing in the host's tree";
                string where = $"{path}/{key}";
                if (x.Visits != y.Visits) return $"{where} visits {x.Visits} != {y.Visits}";
                if (Bits(x.Reward) != Bits(y.Reward)) return $"{where} reward {x.Reward:R} != {y.Reward:R}";
                if (Bits(x.RewardSquares) != Bits(y.RewardSquares)) return $"{where} reward squares {x.RewardSquares:R} != {y.RewardSquares:R}";
                if (Bits(x.Margin) != Bits(y.Margin)) return $"{where} margin {x.Margin:R} != {y.Margin:R}";
                if (Bits(x.MarginSquares) != Bits(y.MarginSquares)) return $"{where} margin squares {x.MarginSquares:R} != {y.MarginSquares:R}";
                if (x.MarginCount != y.MarginCount) return $"{where} margin count {x.MarginCount} != {y.MarginCount}";
                if (Bits(x.PriorSum) != Bits(y.PriorSum)) return $"{where} prior sum {x.PriorSum:R} != {y.PriorSum:R}";
                if (x.PriorCount != y.PriorCount) return $"{where} prior count {x.PriorCount} != {y.PriorCount}";
                string below = level >= NativeSearchPlan.CompareLevels ? null : FirstDifference(where, x.Children, y.Children, level + 1);
                if (below != null) return below;
            }
            return null;
        }

        private static long Bits(double x)
        {
            return BitConverter.DoubleToInt64Bits(x);
        }
    }
}

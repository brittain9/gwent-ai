using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Learn;
using GwentAI.Native;
using GwentAI.Sim;
using GwentGameplay;

namespace GwentAI.Search
{
    // A search on the native engine (GWENT_NATIVE=1): the live game is a
    // native state, and each simulated game is a native copy of it.
    public interface INativeSearch
    {
        IDictionary<ushort, int> Remembered { get; set; }
        SearchResult Search(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, int seed, int iterations = 0);
    }

    // Ismcts on the native engine: the managed search of Ismcts.cs line for
    // line, with each read of the client's game replaced by the native call
    // that answers it (the search design section 1.3
    // and 1.4). The tree, the selection and the backup are the same code
    // paths; what differs is where a copy, a legal list and a board read
    // come from. Settings the default player does not use and that read the game
    // in a way not ported yet are refused (NotSupportedException).
    public partial class Ismcts : INativeSearch
    {
        // The simulation's state, reused from iteration to iteration.
        private NState m_Copy;
        private bool m_CopyStopped;
        private int m_CopyUpdates;
        // GWENT_NATIVE_PLAYOUT: st_playout finished the simulation (the kind
        // it stopped with), and the checks made so far.
        private int m_PlayoutKind;
        private long m_PlayoutChecked;

        public SearchResult Search(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, int seed, int iterations = 0)
        {
            RefuseUnported(m_AgentSettings, m_Belief);
            if (NativeEngine.SearchOn)
            {
                RefuseUnportedSearch(m_AgentSettings, m_Belief);
            }
            SearchResult passWin = RootPassWin(m_AgentSettings, live, observer, request, prefix, m_Belief != null && m_Belief.ArmedFaceDown);
            if (passWin != null)
            {
                return passWin;
            }
            m_Settings = RootSettings(m_AgentSettings, live, observer, request, prefix);
            try
            {
                SearchResult result = SearchTrees(live, observer, request, prefix, seed, iterations);
                PhaseClock.Mark(result.Iterations);
                return result;
            }
            finally
            {
                // The simulations' states go back to the engine's slab once
                // the decision is made.
                FreeCopy();
                foreach (Ismcts helper in m_Helpers ?? new Ismcts[0])
                {
                    helper.FreeCopy();
                }
            }
        }

        private void FreeCopy()
        {
            m_Copy?.Dispose();
            m_Copy = null;
        }

        private static void RefuseUnported(SearchSettings settings, Belief belief)
        {
            string exact = NativeRefusal.CloneExact(settings.CloneExact, Environment.GetEnvironmentVariable("GWENT_CLONE_EXACT"));
            if (exact != null)
            {
                throw new NotSupportedException($"{NativeEngine.Variable}=1: the native engine does not run {exact}");
            }
            if (NativeEngine.PlayoutOn && (settings.Cutoff > 0 || !settings.SearchRandom))
            {
                throw new NotSupportedException($"{NativeEngine.PlayoutVariable}=1: the native play-out does not run {(settings.Cutoff > 0 ? "a rollout-turn cutoff" : "the Mersenne search random")}");
            }
            string playout = NativeRefusal.PlayoutPolicy(settings.RolloutPolicy != null, NativeEngine.PlayoutOn);
            if (playout != null)
            {
                throw new NotSupportedException($"{NativeEngine.PlayoutVariable}=1: the native play-out does not run {playout}");
            }
            string unported = settings.OpponentPolicy != null ? "an opponent policy (:ops)"
                : settings.MastEpsilon >= 0 ? "MAST"
                : settings.ClassBPolicy != null ? "the class-B full horizon (:fullb)"
                : settings.Mid != null || settings.MidNet != null ? "a mid-round cut"
                : settings.Worlds > 0 ? "PIMC worlds"
                : settings.HandOracle ? "the hand oracle"
                : NativeRefusal.BeliefFlag(settings.ListOracle, belief.ArenaDeck, belief.ArenaDraftModel, belief.CreatedFaceDown, belief.ArmedFaceDown);
            if (unported != null)
            {
                throw new NotSupportedException($"{NativeEngine.Variable}=1: the native search does not run {unported} yet");
            }
        }

        private SearchResult SearchTrees(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, int seed, int iterations)
        {
            int trees = Math.Max(1, m_Settings.Trees);
            if (trees == 1)
            {
                SearchResult single = Explore(live, observer, request, prefix, seed, iterations, out Node[] roots);
                return Finish(single, roots, live, observer, request, prefix);
            }
            Random seeds = m_Settings.NewRandom(seed);
            int[] treeSeeds = Enumerable.Range(0, trees).Select(_ => seeds.Next()).ToArray();
            if (m_Helpers == null || m_Helpers.Length != trees - 1)
            {
                m_Helpers = Enumerable.Range(1, trees - 1).Select(_ => new Ismcts(m_AgentSettings, m_Belief)).ToArray();
            }
            SearchResult[] parts = new SearchResult[trees];
            Node[][] rootsByTree = new Node[trees][];
            for (int index = 0; index < trees; index++)
            {
                Ismcts search = index == 0 ? this : m_Helpers[index - 1];
                search.m_Settings = m_Settings;
                search.Remembered = Remembered;
                search.RootOnly = RootOnly;
                parts[index] = search.Explore(live, observer, request, prefix, treeSeeds[index], iterations, out rootsByTree[index]);
            }
            SearchResult merged = new SearchResult
            {
                Iterations = parts.Sum(part => part.Iterations),
                Unfinished = parts.Sum(part => part.Unfinished),
                Evaluated = parts.Sum(part => part.Evaluated),
                CloneMs = parts.Sum(part => part.CloneMs),
                DeterminizeMs = parts.Sum(part => part.DeterminizeMs),
                RunMs = parts.Sum(part => part.RunMs),
                DecideMs = parts.Sum(part => part.DecideMs),
                Updates = parts.Sum(part => part.Updates),
                ShownMismatches = parts.Sum(part => part.ShownMismatches),
                DeckStatesLost = parts.Sum(part => part.DeckStatesLost),
                Stall = parts.Select(part => part.Stall).FirstOrDefault(stall => stall != null),
                Mast = parts[0].Mast,
                MastTrace = parts[0].MastTrace,
                PriorCalls = parts.Sum(part => part.PriorCalls),
                HiddenFallbacks = parts.Sum(part => part.HiddenFallbacks),
                Work = WorkTally.Sum(parts.Select(part => part.Work)),
            };
            return Finish(merged, rootsByTree.SelectMany(roots => roots).ToArray(), live, observer, request, prefix);
        }

        // A face-down opponent card may flip after a pass; let armed samples decide it.
        public static SearchResult RootPassWin(SearchSettings settings, NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, bool armedFaceDown)
        {
            if (!settings.PassToWin || request.Type != ERequestType.PlayCard || prefix.Count > 0)
            {
                return null;
            }
            NativeSeat seat = NativeSeat.Of(live, observer);
            if (!MatchPoint.PassWins(seat.Score - seat.OpponentScore, seat.Crowns, seat.RoundIndex, seat.OpponentPassed,
                                     armedFaceDown && OpponentFaceDown(live, observer)))
            {
                return null;
            }
            GameAction pass = live.Legal(request, new List<string>(), settings.GroupPlays, neighbourSlots: settings.NeighbourSlots).Find(action => action.Key == Actions.PassKey);
            return pass == null ? null : new SearchResult
            {
                Action = pass,
                Root = new List<RootStat> { new RootStat { Key = Actions.PassKey } },
                Source = PassWinSource,
            };
        }

        public static bool OpponentFaceDown(NState game, EPlayerId seat)
        {
            NView view = game.View(seat);
            return view.InLocation(NativeSeat.OpponentOf(seat), ELocation.Melee | ELocation.Ranged | ELocation.Siege)
                .Any(card => !view.Visible(card));
        }

        public static SearchSettings RootSettings(SearchSettings settings, NState live, EPlayerId observer, NRequest request, List<GameAction> prefix)
        {
            return settings.ClassBPolicy != null && ClassBRoot(live, observer, request, prefix) ? settings.ClassBFullHorizon() : settings;
        }

        public static bool ClassBRoot(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix)
        {
            if (request.Type != ERequestType.PlayCard || prefix.Count > 0)
            {
                return false;
            }
            NativeSeat seat = NativeSeat.Of(live, observer);
            NView view = live.View(observer);
            return ClassB.Is(seat.RoundIndex, seat.Crowns, seat.OpponentCrowns, seat.Passed, view.CountIn(observer, ELocation.Hand),
                             view.CountIn(seat.Opponent, ELocation.Hand));
        }

        // One tree's search on this class's own tree (the native twin of Ismcts.Explore); Explore
        // (Ismcts.NativeSearch.cs) hands it to the engine's under GWENT_NATIVE_SEARCH.
        private SearchResult ExploreTwin(NState live, EPlayerId observer, NRequest request, List<GameAction> prefix, int seed, int iterations, out Node[] roots)
        {
            m_Observer = observer;
            m_RootType = request.Type;
            m_RootRequestId = request.Id;
            m_Prefix = prefix;
            m_Random = m_Settings.NewRandom(seed);
            m_Mast = null;
            m_Rollout = new Rollout(m_Random)
            {
                PassWhenAhead = m_Settings.PassWhenAhead, DryPass = m_Settings.DryPass, ChaseLimit = m_Settings.ChaseLimit, KeepPremium = m_Settings.KeepPremium,
                ThreatAware = m_Settings.ThreatAware, Aim = m_Settings.RolloutAim, OpponentStyle = m_Settings.OpponentStyle, OpponentAnswers = m_Settings.OpponentAnswers, SelfPlayStyle = m_Settings.SelfPlayStyle, Observer = observer, Mast = m_Mast,
                Policy = m_Settings.RolloutPolicy, PolicyFromRound = m_Settings.RolloutPolicyFromRound, Temperature = m_Settings.RolloutTemperature,
                Folded = m_Settings.RolloutFolded,
                ArmedFaceDown = m_Belief != null && m_Belief.ArmedFaceDown,
                Remembered = Remembered,
            };
            if (m_Settings.RolloutFolded)
            {
                // Ismcts.Explore: a folded score depends on this search's views alone.
                m_Settings.RolloutPolicy.ResetFold();
            }
            m_RootRound = live.Header.RoundIndex + (m_RootType == ERequestType.Mulligan ? 1 : 0);
            m_HorizonRound = m_RootRound + (m_Settings.TwoRoundHorizon && m_RootRound == 0 && m_RootType != ERequestType.Mulligan ? 1 : 0);
            int worlds = m_Settings.Worlds > 0 ? m_Settings.Worlds : 1;
            roots = new Node[worlds];
            int[] worldSeeds = new int[worlds];
            for (int w = 0; w < worlds; w++)
            {
                roots[w] = new Node { Mover = observer };
                worldSeeds[w] = m_Random.Next();
            }
            SearchResult result = m_Result = new SearchResult();
            m_PreparedNative = m_Settings.Oracle ? null : m_Belief.Prepare(live, observer, Remembered);
            if (m_Settings.Prior != null)
            {
                m_PriorCallsAtStart = m_Settings.Prior.Calls;
                m_HiddenFallbacksAtStart = m_Settings.Prior.HiddenFallbacks;
                m_PriorTicks = m_Settings.Prior.Ticks;
            }
            if (m_Settings.OpponentPrior != null)
            {
                m_OpponentPriorCalls = m_Settings.OpponentPrior.Calls;
                m_OpponentPriorFallbacks = m_Settings.OpponentPrior.HiddenFallbacks;
                m_OpponentPriorTicks = m_Settings.OpponentPrior.Ticks;
            }
            BeginTally();
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            Budget(m_Settings, m_RootType, out int budget, out m_IterationBudget);
            if (iterations > 0)
            {
                m_IterationBudget = m_RootType == ERequestType.Mulligan ? (int)(iterations * m_Settings.MulliganScale) : iterations;
            }
            WorkCheckpoints.Clock checkpoints = new WorkCheckpoints.Clock(CheckpointUnits);
            for (int i = 0; Continue(i, clock.ElapsedMilliseconds, budget, roots); i++)
            {
                int world = i % worlds;
                Random determinization = m_Settings.Worlds > 0 ? m_Settings.NewRandom(worldSeeds[world]) : m_Random;
                switch (Iterate(live, roots[world], determinization))
                {
                    case Outcome.Unfinished:
                        result.Unfinished++;
                        break;
                    case Outcome.Evaluated:
                        result.Evaluated++;
                        break;
                }
                result.Iterations++;
                if (CheckpointUnits > 0 && checkpoints.Reached(WorkUnits(result)))
                {
                    if (!OnCheckpoint(result.Iterations, Tally(result), Ranked(roots.Select(root => root.Children))))
                    {
                        break;
                    }
                }
            }
            result.Work = Tally(result);
            result.Mast = null;
            result.MastTrace = null;
            if (m_Settings.Prior != null)
            {
                result.PriorCalls = m_Settings.Prior.Calls - m_PriorCallsAtStart + OpponentPriorPasses();
                result.HiddenFallbacks = m_Settings.Prior.HiddenFallbacks - m_HiddenFallbacksAtStart + OpponentPriorFallbacks();
            }
            return result;
        }

        private Belief.Preparation m_PreparedNative;

        private SearchResult Finish(SearchResult result, Node[] roots, NState live, EPlayerId observer, NRequest request, List<GameAction> prefix)
        {
            result.Root = Ranked(roots.Select(root => root.Children));
            foreach (RootStat stat in result.Root)
            {
                stat.Children = Ranked(roots.Select(root => root.Children.TryGetValue(stat.Key, out Node chosen) ? chosen.Children : null));
            }
            result.TieBreak = BreakTie(result.Root, request.Type, m_Settings);
            result.EarlyStop = m_EarlyStop;
            List<string> keys = prefix.Select(step => step.Key).ToList();
            List<GameAction> legal = live.Legal(request, keys, m_Settings.GroupPlays, neighbourSlots: m_Settings.NeighbourSlots);
            if (result.Root.Count == 0)
            {
                throw new InvalidOperationException($"No simulated game reached the {request.Type} request " +
                                                    $"(round {m_RootRound + 1}, {legal.Count} legal steps) in the native engine");
            }
            result.Action = legal.Find(action => action.Key == result.Root[0].Key);
            if (result.Action == null)
            {
                throw new InvalidOperationException($"Searched step {result.Root[0].Key} is not legal in the live game");
            }
            if (result.Action.Move == null)
            {
                result.NextRoot = result.Root[0].Children;
                RootStat next = result.NextRoot.FirstOrDefault();
                keys.Add(result.Action.Key);
                result.Next = next == null ? null : live.Legal(request, keys, m_Settings.GroupPlays, neighbourSlots: m_Settings.NeighbourSlots).Find(action => action.Key == next.Key);
            }
            return result;
        }

        private Outcome Iterate(NState live, Node root, Random determinization)
        {
            m_Node = root;
            m_InTree = true;
            m_RootReached = false;
            m_PrefixApplied = 0;
            m_Cut = false;
            m_MidCut = false;
            m_RolloutTurns = 0;
            m_Path.Clear();
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long cloneStart = PhaseClock.Start();
            NState copy = m_Copy = NState.Clone(live, m_Copy);
            PhaseClock.Stop(Phase.CloneEngine, cloneStart);
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!m_Settings.Oracle)
            {
                long determinizeStart = PhaseClock.Start();
                m_Result.DeckStatesLost += m_Belief.Determinize(copy, m_Observer, determinization, m_PreparedNative).DeckStatesLost;
                PhaseClock.Stop(Phase.Determinize, determinizeStart);
            }
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            m_PlayoutKind = 0;
            if (NativeEngine.PlayoutCheck && ++m_PlayoutChecked % PlayoutCheckEvery == 0)
            {
                CheckPlayout(copy);
            }
            bool ended = Run(copy, m_Settings.MaxUpdates);
            long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
            double tick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            m_Result.CloneMs += (t1 - t0) * tick;
            m_Result.DeterminizeMs += (t2 - t1) * tick;
            m_Result.RunMs += (t3 - t2) * tick;
            m_Result.Updates += m_CopyUpdates;
            double reward;
            Outcome outcome;
            if (ended)
            {
                GwResult played = copy.Result();
                EPlayerId winner = (EPlayerId)played.Winner;
                reward = winner == m_Observer ? 1 : winner == EPlayerId.AllPlayers ? 0.5 : 0;
                if (m_Settings.Margin > 0)
                {
                    double margin = LastRoundMargin(played, m_Observer) / SearchSettings.MarginScale;
                    reward = (1 - m_Settings.Margin) * reward + m_Settings.Margin / (1 + Math.Exp(-margin));
                }
                outcome = Outcome.Ended;
            }
            else if (m_MidCut)
            {
                throw new InvalidOperationException("A mid-round cut in the native search");
            }
            else if (m_Cut)
            {
                long evaluateStart = PhaseClock.Start();
                reward = NativeEvaluator(m_Settings.Evaluator).WinProbability(copy, m_Observer, Remembered);
                PhaseClock.Stop(Phase.Evaluate, evaluateStart);
                outcome = Outcome.Evaluated;
            }
            else
            {
                reward = 0.5;
                outcome = Outcome.Unfinished;
                if (m_Result.Stall == null)
                {
                    GwView header = copy.Header;
                    m_Result.Stall = $"native state={header.GameState} current={header.CurrentPlayer} round={header.RoundIndex} " +
                                     $"queued={header.QueuedActions} instances={header.ActiveInstances} updates={m_CopyUpdates}";
                }
            }
            if (m_Settings.TieMargin && m_Path.Count > 0 && (ended || m_Cut) && RoundMargin(copy.Result(), m_Observer, m_RootRound) is int roundMargin)
            {
                Node step = m_Path[0];
                step.Margin += roundMargin;
                step.MarginSquares += (double)roundMargin * roundMargin;
                step.MarginCount++;
            }
            root.Visits++;
            foreach (Node node in m_Path)
            {
                node.Visits++;
                double own = node.Mover == m_Observer ? reward : 1 - reward;
                node.Reward += own;
                node.RewardSquares += own * own;
            }
            return outcome;
        }

        private static INativeRoundEvaluator NativeEvaluator(IRoundEvaluator evaluator)
        {
            return evaluator as INativeRoundEvaluator ??
                   throw new NotSupportedException($"{NativeEngine.Variable}=1: the evaluator {evaluator.GetType().Name} has no native reading yet");
        }

        // Playout.LastRoundMargin on a native result.
        public static int LastRoundMargin(GwResult result, EPlayerId seat)
        {
            int own = seat.ToIndex();
            int margin = 0;
            foreach (GwRound round in new[] { result.R0, result.R1, result.R2 })
            {
                if (round.Present != 0 && round.Finished != 0)
                {
                    margin = Score(round, own) - Score(round, 1 - own);
                }
            }
            return margin;
        }

        // Playout.RoundMargin on a native result.
        public static int? RoundMargin(GwResult result, EPlayerId seat, int index)
        {
            GwRound[] rounds = { result.R0, result.R1, result.R2 };
            if (index < 0 || index >= rounds.Length || rounds[index].Present == 0 || rounds[index].Finished == 0)
            {
                return null;
            }
            int own = seat.ToIndex();
            return Score(rounds[index], own) - Score(rounds[index], 1 - own);
        }

        private static unsafe int Score(GwRound round, int index)
        {
            return round.Scores[index];
        }

        // Playout.Run on a native copy: the requests open in the copy are
        // delivered to its seats first, then updates run until the game
        // ends, the search stops it, or MaxUpdates. A stop lets the update in
        // progress run to its end; every delivery inside it still goes to
        // the decider, as the managed seats are called inside Update.
        private bool Run(NState copy, int maxUpdates)
        {
            long start = PhaseClock.Start();
            try
            {
                m_CopyStopped = false;
                m_CopyUpdates = 0;
                foreach (NRequest request in copy.Requests())
                {
                    if (m_CopyStopped)
                    {
                        break;
                    }
                    Answer(copy, request.Player, request);
                }
                if (m_PlayoutKind != 0)
                {
                    return m_PlayoutKind == NativeEngine.PlayoutEnded;
                }
                bool ended = false;
                while (!ended && !m_CopyStopped && m_CopyUpdates < maxUpdates)
                {
                    int kind = copy.Run(1);
                    while (kind == NativeEngine.Delivered)
                    {
                        GwEv ev = copy.Ev;
                        if (ev.Delivery == NativeEngine.DeliveryRequest || ev.MaxCount > 0)
                        {
                            Answer(copy, (EPlayerId)ev.Player, NRequest.Of(ev));
                        }
                        if (m_PlayoutKind != 0)
                        {
                            return m_PlayoutKind == NativeEngine.PlayoutEnded;
                        }
                        kind = copy.Run(1);
                    }
                    m_CopyUpdates = copy.Ev.Updates;
                    ended = kind == NativeEngine.Ended;
                }
                return ended;
            }
            finally
            {
                PhaseClock.Stop(Phase.Run, start);
            }
        }

        // SimPlayer.Answer: the seat's steps until its response is complete.
        private void Answer(NState copy, EPlayerId seat, NRequest request)
        {
            if (request.TargetPlayer != seat || request.Expired)
            {
                return;
            }
            List<string> taken = new List<string>();
            while (true)
            {
                GameAction action = Decide(copy, seat, request, taken);
                if (action == null)
                {
                    return;
                }
                List<string> before = action.Move == null ? null : new List<string>(taken);
                taken.Add(action.Key);
                if (action.Move == null)
                {
                    continue;
                }
                long applied = PhaseClock.Start();
                bool ends = Apply(copy, request, action, before, m_Settings.GroupPlays, m_Observer, m_Settings.NeighbourSlots);
                PhaseClock.Stop(Phase.Apply, applied);
                if (ends)
                {
                    return;
                }
            }
        }

        // Move.Apply on a native state: a legal step by its index (or its
        // key), a move built without a legal list (a rollout's play or pass)
        // as itself.
        public static bool Apply(NState state, NRequest request, GameAction action, ICollection<string> taken, bool groupPlays, EPlayerId observer, bool neighbourSlots)
        {
            return action is NativeStep ? state.Apply(request, action, taken, groupPlays, observer, neighbourSlots) : state.ApplyMove(request, action.Move);
        }

        private GameAction Decide(NState copy, EPlayerId seat, NRequest request, ICollection<string> taken)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            GameAction step = DecideStep(copy, seat, request, taken);
            PhaseClock.Stop(Phase.Decide, start);
            if (step != null)
            {
                m_Actions++;
            }
            if (step?.Move != null && step.Move.Kind == EMoveKind.Choose && seat == m_Observer && request.Id == m_RootRequestId &&
                request.Type == ERequestType.Choice)
            {
                NRequestInfo info = copy.Info(request.Id, seat);
                foreach (GwChoiceCard choice in info.Choices)
                {
                    if (choice.Id == step.Move.CardId && choice.OriginalId != 0 &&
                        copy.View(seat).Has(choice.OriginalId) && copy.View(seat).Card(choice.OriginalId).TemplateId != choice.DefinitionTemplate)
                    {
                        m_Result.ShownMismatches++;
                    }
                }
            }
            m_Result.DecideMs += (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return step;
        }

        // --- GWENT_NATIVE_PLAYOUT (stage A, native-playout-2026-10-19.md) ---

        private bool m_InCheck;
        private static int? s_CheckEvery;
        private static int PlayoutCheckEvery => (s_CheckEvery ?? (s_CheckEvery = int.Parse(Environment.GetEnvironmentVariable("GWENT_NATIVE_PLAYOUT_CHECK_EVERY") ?? "8"))).Value;
        private static long s_Checks;

        private unsafe GwPlayoutSettings PlayoutSettings()
        {
            GwPlayoutSettings s = new GwPlayoutSettings
            {
                Observer = (int)m_Observer, GroupPlays = m_Settings.GroupPlays ? 1 : 0, HasEvaluator = m_Settings.Evaluator != null ? 1 : 0,
                HorizonRound = m_HorizonRound, MaxUpdates = m_Settings.MaxUpdates, RootRequestId = m_RootRequestId,
                NoEarlyPass = m_Settings.NoEarlyPass ? 1 : 0, EarlyPassHand = m_Settings.EarlyPassHand, EarlyPassMargin = m_Settings.EarlyPassMargin,
                NoResign = m_Settings.NoResign ? 1 : 0, PassRulesAtRoot = m_Settings.PassRulesAtRoot ? 1 : 0, ChaseLimit = m_Settings.ChaseLimit,
                Aim = m_Settings.RolloutAim ? 1 : 0, OpponentStyle = m_Settings.OpponentStyle ? 1 : 0, OpponentAnswers = m_Settings.OpponentAnswers ? 1 : 0,
                SelfPlayStyle = m_Settings.SelfPlayStyle ? 1 : 0, NeighbourSlots = m_Settings.NeighbourSlots ? 1 : 0,
                ArmedFaceDown = m_Belief != null && m_Belief.ArmedFaceDown ? 1 : 0,
                PassWhenAhead = m_Settings.PassWhenAhead, DryPass = m_Settings.DryPass, KeepPremium = m_Settings.KeepPremium, ThreatAware = m_Settings.ThreatAware,
            };
            return s;
        }

        private GwRng TakeRng()
        {
            return new GwRng
            {
                Search = ((SplitMixRandom)m_Random).State,
                Style = m_Rollout.StyleSeeded ? m_Rollout.StyleState : 0,
                StyleSeeded = m_Rollout.StyleSeeded ? 1 : 0,
            };
        }

        private void GiveRng(GwRng rng)
        {
            ((SplitMixRandom)m_Random).State = rng.Search;
            m_Rollout.SetStyle(rng.StyleSeeded != 0, rng.Style);
        }

        // The tree has left its last node: the engine finishes this response
        // with the rollout policy and plays the simulation on (st_playout).
        // Returns null: the host's answer loops end.
        private GameAction Handover(NState copy, EPlayerId seat, NRequest request, ICollection<string> taken)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            GwRng rng = TakeRng();
            GwPlayoutResult result = copy.Playout(PlayoutSettings(), request.Id, taken, ref rng);
            GiveRng(rng);
            m_Actions += result.Actions;
            m_Result.ShownMismatches += result.ShownMismatches;
            m_CopyUpdates = result.Updates;
            m_PlayoutKind = result.Kind;
            m_CopyStopped = true;
            m_Cut = result.Kind == NativeEngine.PlayoutCut;
            m_Result.DecideMs += (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return null;
        }

        // GWENT_NATIVE_PLAYOUT=check: the simulation's state, just determinized,
        // is played out twice from the same generator states, once by the
        // host's rollout (Rollout.Native.cs) and once by st_playout, and the
        // two must leave the same game, the same counts and the same streams.
        // The simulation then goes on from the original streams.
        private unsafe void CheckPlayout(NState copy)
        {
            GwRng before = TakeRng();
            long actions = m_Actions;
            int shown = m_Result.ShownMismatches;
            NState host = NState.Clone(copy, null);
            NState engine = NState.Clone(copy, null);
            try
            {
                // The host's rollout from the root: no tree.
                bool inTree = m_InTree, reached = m_RootReached, cut = m_Cut;
                m_InCheck = true;
                m_InTree = false;
                m_RootReached = true;
                m_Cut = false;
                m_CopyStopped = false;
                m_PlayoutKind = 0;
                bool hostEnded = Run(host, m_Settings.MaxUpdates);
                int hostUpdates = m_CopyUpdates;
                bool hostCut = m_Cut;
                long hostActions = m_Actions - actions;
                int hostShown = m_Result.ShownMismatches - shown;
                GwRng hostRng = TakeRng();
                m_InCheck = false;
                m_InTree = inTree;
                m_RootReached = reached;
                m_Cut = cut;
                m_CopyStopped = false;
                m_Actions = actions;
                m_Result.ShownMismatches = shown;
                GiveRng(before);
                // The engine's, from the same place.
                GwRng rng = before;
                GwPlayoutResult result = engine.Playout(PlayoutSettings(), -1, new List<string>(), ref rng);
                GiveRng(before);
                m_CopyUpdates = 0;
                string difference = null;
                if (hostEnded != (result.Kind == NativeEngine.PlayoutEnded)) { difference = $"ended {hostEnded} / kind {result.Kind}"; }
                else if (!hostEnded && hostCut != (result.Kind == NativeEngine.PlayoutCut)) { difference = $"cut {hostCut} / kind {result.Kind}"; }
                else if (hostUpdates != result.Updates) { difference = $"updates {hostUpdates} / {result.Updates}"; }
                else if (hostActions != result.Actions) { difference = $"actions {hostActions} / {result.Actions}"; }
                else if (hostShown != result.ShownMismatches) { difference = $"shown mismatches {hostShown} / {result.ShownMismatches}"; }
                else if (hostRng.Search != rng.Search || hostRng.StyleSeeded != rng.StyleSeeded || hostRng.Style != rng.Style)
                {
                    difference = $"streams {hostRng.Search:x}/{hostRng.StyleSeeded}/{hostRng.Style:x} / {rng.Search:x}/{rng.StyleSeeded}/{rng.Style:x}";
                }
                else if (!SameGame(host, engine)) { difference = "the final games differ"; }
                if (difference != null)
                {
                    throw new InvalidOperationException($"GWENT_NATIVE_PLAYOUT=check: play-out {m_PlayoutChecked} (observer {m_Observer}, round {copy.Header.RoundIndex}): {difference}");
                }
                s_Checks++;
            }
            finally
            {
                m_InCheck = false;
                host.Dispose();
                engine.Dispose();
                m_PlayoutKind = 0;
            }
        }

        public static long PlayoutChecks => s_Checks;

        private static unsafe bool SameBytes(void* a, void* b, int length)
        {
            byte* x = (byte*)a, y = (byte*)b;
            for (int i = 0; i < length; i++)
            {
                if (x[i] != y[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static unsafe bool SameGame(NState a, NState b)
        {
            GwView va = a.Header, vb = b.Header;
            if (!SameBytes(&va, &vb, sizeof(GwView)))
            {
                return false;
            }
            GwResult ra = a.Result(), rb = b.Result();
            if (!SameBytes(&ra, &rb, sizeof(GwResult)))
            {
                return false;
            }
            NView wa = a.View(EPlayerId.P1), wb = b.View(EPlayerId.P1);
            if (wa.Count != wb.Count)
            {
                return false;
            }
            fixed (GwCard* ca = wa.Cards)
            fixed (GwCard* cb = wb.Cards)
            {
                return SameBytes(ca, cb, wa.Count * sizeof(GwCard));
            }
        }

        private GameAction TimedRollout(Phase phase, NState copy, EPlayerId seat, NRequest request, ICollection<string> taken, List<GameAction> legal)
        {
            long start = PhaseClock.Start();
            GameAction step = m_Rollout.Decide(copy, seat, request, taken, legal);
            PhaseClock.Stop(phase, start);
            return step;
        }

        private GameAction DecideStep(NState copy, EPlayerId seat, NRequest request, ICollection<string> taken)
        {
            bool atRoot = false;
            if (m_Cut || (m_Settings.Evaluator != null && copy.Header.RoundIndex > m_HorizonRound))
            {
                m_Cut = true;
                m_CopyStopped = true;
                return null;
            }
            if (!m_RootReached)
            {
                if (seat != m_Observer || request.Type != m_RootType)
                {
                    return TimedRollout(Phase.RolloutOther, copy, seat, request, taken, null);
                }
                if (m_PrefixApplied < m_Prefix.Count)
                {
                    return m_Prefix[m_PrefixApplied++];
                }
                m_RootReached = true;
                atRoot = true;
            }
            if (m_InTree && m_Settings.TreeDepth > 0 && m_Path.Count >= m_Settings.TreeDepth)
            {
                m_InTree = false;
            }
            if (!m_InTree && NativeEngine.PlayoutOn && !m_InCheck)
            {
                return Handover(copy, seat, request, taken);
            }
            // (Cutoff with a mid-round evaluator: refused, RefuseUnported.)
            if (!m_InTree && taken.Count == 0 && m_Settings.GroupPlays && request.Type == ERequestType.PlayCard)
            {
                long choiceStart = PhaseClock.Start();
                // Actions.HasChoice: at least two grouped steps.
                bool choice = copy.LegalCount(request, taken, true, m_Observer) >= 2;
                PhaseClock.Stop(Phase.Legal, choiceStart);
                if (choice)
                {
                    return TimedRollout(Phase.RolloutPlay, copy, seat, request, taken, null);
                }
            }
            long legalStart = PhaseClock.Start();
            List<GameAction> legal = copy.Legal(request, taken, m_Settings.GroupPlays, m_Observer, m_Settings.NeighbourSlots);
            if (seat == m_Observer)
            {
                Actions.RemoveEarlyPass(legal, copy, seat, m_Settings, atRoot);
            }
            if (atRoot && RootOnly != null)
            {
                legal.RemoveAll(action => !RootOnly.Contains(action.Key));
            }
            PhaseClock.Stop(Phase.Legal, legalStart);
            if (legal.Count <= 1)
            {
                return legal.FirstOrDefault();
            }
            if (!m_InTree)
            {
                return TimedRollout(Phase.RolloutOther, copy, seat, request, taken, legal);
            }
            Node node = m_Node;
            if (m_Settings.Prior != null)
            {
                return SelectPuct(node, copy, seat, request, taken, legal);
            }
            List<GameAction> untried = new List<GameAction>();
            GameAction best = null;
            Node bestChild = null;
            double bestScore = double.NegativeInfinity;
            double exploration = seat != m_Observer && m_Settings.OpponentExploration >= 0 ? m_Settings.OpponentExploration : m_Settings.Exploration;
            foreach (GameAction action in legal)
            {
                if (!node.Children.TryGetValue(action.Key, out Node child))
                {
                    untried.Add(action);
                    continue;
                }
                child.Available++;
                double score = child.Reward / child.Visits + exploration * Math.Sqrt(Math.Log(child.Available) / child.Visits);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = action;
                    bestChild = child;
                }
            }
            if (untried.Count > 0)
            {
                best = untried[m_Random.Next(untried.Count)];
                bestChild = new Node { Mover = seat, Available = 1 };
                node.Children.Add(best.Key, bestChild);
                m_InTree = false;
            }
            m_Path.Add(bestChild);
            m_Node = bestChild;
            return best;
        }

        // SelectPuct on a native copy: the prior scores the steps from the
        // mover's view of the copy (st_encode).
        private GameAction SelectPuct(Node node, NState copy, EPlayerId seat, NRequest request, ICollection<string> taken, List<GameAction> legal)
        {
            PolicyNet prior = seat != m_Observer && m_Settings.OpponentPrior != null ? m_Settings.OpponentPrior : m_Settings.Prior;
            bool sample = node.PriorSamples < m_Settings.PriorSamples;
            double[] probabilities = null;
            if (sample)
            {
                prior.Begin();
                foreach (GameAction action in legal)
                {
                    prior.Add(copy, request, action, seat);
                }
                double[] scores = prior.Evaluate(copy, seat, seat == m_Observer ? Remembered : null, request, taken.Count);
                probabilities = prior.Probabilities(scores, m_Settings.PriorTemperature);
                node.PriorSamples++;
            }
            double rewardSum = 0;
            int visitSum = 0;
            for (int i = 0; i < legal.Count; i++)
            {
                GameAction action = legal[i];
                if (!node.Children.TryGetValue(action.Key, out Node child))
                {
                    child = new Node { Mover = seat };
                    node.Children.Add(action.Key, child);
                }
                child.Available++;
                if (sample)
                {
                    child.PriorSum += probabilities[i];
                    child.PriorCount++;
                }
                rewardSum += child.Reward;
                visitSum += child.Visits;
            }
            double parentValue = visitSum > 0 ? rewardSum / visitSum : 0.5;
            double uniform = 1.0 / legal.Count;
            GameAction best = null;
            Node bestChild = null;
            double bestScore = double.NegativeInfinity;
            int ties = 0;
            foreach (GameAction action in legal)
            {
                Node child = node.Children[action.Key];
                double q = child.Visits > 0 ? child.Reward / child.Visits : parentValue - m_Settings.FirstPlayReduction;
                double p = child.PriorCount > 0 ? child.PriorSum / child.PriorCount : uniform;
                double score = q + m_Settings.CPuct * p * Math.Sqrt(child.Available) / (1 + child.Visits);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = action;
                    bestChild = child;
                    ties = 1;
                }
                else if (score == bestScore && m_Random.Next(++ties) == 0)
                {
                    best = action;
                    bestChild = child;
                }
            }
            if (bestChild.Visits == 0)
            {
                m_InTree = false;
            }
            m_Path.Add(bestChild);
            m_Node = bestChild;
            return best;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using GwentAI.Practice;
using GwentAI.Search;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using RedTools;

namespace GwentHost.V2
{
    internal sealed class V2TreeSearch
    {
        private const int MaxTreeDepth = 24;
        private const int MaxCursorUpdates = 4000;
        private const int MaxAttemptsPerWorld = 3;
        private readonly V2Catalog m_Catalog;
        private readonly V2OnnxModel m_Model;
        private readonly int m_WorldCount, m_Iterations;
        private readonly Action<string> m_Log;
        private readonly V2EncoderScratch m_EncoderScratch = new V2EncoderScratch();
        private readonly V2BatchInputs m_BatchInputs = new V2BatchInputs();
        private readonly V2EncodedObs m_RootObs = new V2EncodedObs();
        private readonly V2EncodedObs[] m_RootObsArray;
        private V2EncodedObs[] m_ObsPool = Array.Empty<V2EncodedObs>();

        internal V2TreeSearch(V2Catalog catalog, V2OnnxModel model, int worldCount, int iterations, Action<string> log = null)
        {
            m_Catalog = catalog;
            m_Model = model;
            m_WorldCount = worldCount;
            m_Iterations = iterations;
            m_Log = log;
            m_RootObsArray = new[] { m_RootObs };
        }

        private void EnsureObsPool(int count)
        {
            if (m_ObsPool.Length >= count)
            {
                return;
            }
            int prev = m_ObsPool.Length;
            Array.Resize(ref m_ObsPool, count);
            for (int i = prev; i < count; i++)
            {
                m_ObsPool[i] = new V2EncodedObs();
            }
        }

        internal sealed class Edge
        {
            public int Visits;
            public double ValueSum;
            public float Prior;
            public int Pending;
            public int Floor;
            public int SharpMinusWide;
            public Node Child;
            public List<string> Midturn;
        }

        internal sealed class Node
        {
            public EPlayerId Seat;
            public Edge[] Edges;
            public string[] Keys;
            public float? Terminal;
            public float EvalV; // From the root seat's perspective.
            public bool Expanded => Edges != null;
        }

        private sealed class World
        {
            public Playout Playout;
            public V2Tracker Tracker;
            public BattleDeck[] InitialDecks;
            public (bool CiriNovaOk, bool ShupeOk)[] OwnDeckFlags;
            public List<(int NodeIndex, ushort[] Ids)> SpawnedCardIds;
            public float Baseline;
            public Edge[] Root;
        }

        internal enum BranchStatus
        {
            Skip = 0,
            Eval = 1,
            Terminal = 2,
            Midturn = 3,
        }

        internal sealed class MidturnBranch
        {
            public readonly List<string> SubActions = new List<string>(4);
            public BranchStatus Status;
            public float TerminalRootVal = 0.5f;
            public EPlayerId LeafSeat;
            public Cursor Cursor;
            public int EvalSlot = -1;
        }

        internal sealed class Leaf
        {
            public Cursor Cursor;
            public Edge Incoming;
            public Node Node;
            public int RootAction;
            public readonly List<(Node Node, int Action)> Path = new List<(Node, int)>();
            public bool RollForward;
            public bool Failed;
            public List<string> Midturn;
            public float Value;
            public bool Branched;
            public EPlayerId TacticalMover;
            internal List<MidturnBranch> Branches;
            public int BranchUpdates;

            public void DisposeCursors()
            {
                if (Cursor != null)
                {
                    Cursor.Playout.Game.Dispose();
                    Cursor = null;
                }
                if (Branches != null)
                {
                    for (int i = 0; i < Branches.Count; i++)
                    {
                        if (Branches[i].Cursor != null)
                        {
                            Branches[i].Cursor.Playout.Game.Dispose();
                            Branches[i].Cursor = null;
                        }
                    }
                    Branches.Clear();
                }
            }
        }

        private static Playout Clone(GameController source) =>
            Playout.Clone(source, (players, id) => new ScriptedPlayer(players, id), exact: true);

        internal static void ResolveBudget(
            V2SearchDefaults defaults,
            int defaultWorlds,
            int defaultIterations,
            bool mulligan,
            WorkerMessage search,
            out int worlds,
            out int iterations,
            out double cScale,
            out int minPassVisits,
            out int midturnTopK,
            out int maxMidturnSteps)
        {
            double baseCScale = defaults.CScale;
            int baseWorlds = mulligan ? Math.Min(24, defaultWorlds) : defaultWorlds;
            int baseIters = mulligan ? Math.Min(8, defaultIterations) : defaultIterations;

            V2SearchTierDefaults tierDefaults = null;
            string tierKey = search?.SearchTier;
            if (!string.IsNullOrWhiteSpace(tierKey) && defaults.SearchTiers != null &&
                defaults.SearchTiers.TryGetValue(tierKey.Trim(), out V2SearchTierDefaults matchedTier))
            {
                tierDefaults = matchedTier;
                if (mulligan)
                {
                    if (tierDefaults.MulliganWorlds > 0) baseWorlds = Math.Min(24, tierDefaults.MulliganWorlds);
                    if (tierDefaults.MulliganIters > 0) baseIters = tierDefaults.MulliganIters;
                }
                else
                {
                    if (tierDefaults.Worlds > 0) baseWorlds = tierDefaults.Worlds;
                    if (tierDefaults.Iters > 0) baseIters = tierDefaults.Iters;
                }
                if (tierDefaults.CScale.HasValue)
                {
                    baseCScale = tierDefaults.CScale.Value;
                }
            }

            cScale = search?.CScale ?? baseCScale;
            if (mulligan)
            {
                cScale = Math.Min(cScale, 0.5);
            }
            minPassVisits = mulligan ? 0 : defaults.MinPassVisits;
            midturnTopK = mulligan ? 0 : defaults.MidturnTopK;
            maxMidturnSteps = Math.Max(1, defaults.MaxMidturnSteps);

            worlds = baseWorlds;
            iterations = baseIters;
            int? reqWorlds = search?.Worlds;
            int limit = search?.Iterations ?? 0;

            if (mulligan)
            {
                if (reqWorlds.HasValue && reqWorlds.Value > 0)
                {
                    worlds = Math.Min(reqWorlds.Value, 24);
                    iterations = tierDefaults is { MulliganIters: > 0 } ? tierDefaults.MulliganIters : 8;
                }
                if (limit > 0 && limit < worlds * iterations)
                {
                    int minIters = limit >= 16 ? 4 : 1;
                    worlds = Math.Max(1, Math.Min(worlds, limit / minIters));
                    iterations = Math.Max(1, limit / worlds);
                }
            }
            else
            {
                if (reqWorlds.HasValue && reqWorlds.Value > 0)
                {
                    worlds = reqWorlds.Value;
                    if (limit > 0)
                    {
                        iterations = Math.Max(1, limit / worlds);
                    }
                }
                else if (limit > 0 && limit < worlds * iterations)
                {
                    int minIters = limit >= 16 ? 4 : 1;
                    worlds = Math.Max(1, Math.Min(worlds, limit / minIters));
                    iterations = Math.Max(1, limit / worlds);
                }
            }
        }

        internal static bool ShouldBranchMidturn(bool branched, int pathCount, int midturnTopK, int legalCount, OptionKind firstKind) =>
            !branched && pathCount <= 1 && midturnTopK > 1 && legalCount > 1 && firstKind == OptionKind.Choice;

        internal WorkerMessage Search(GameController game, V2Tracker tracker, EPlayerId seat, ARequestAction request,
            List<GameAction> legal, List<GameAction> prefix, bool arena, SearchSettings settings, WorkerMessage search, Func<bool> stopped)
        {
            if (legal.Count == 1)
            {
                return Report(legal, new[] { 1f }, new[] { 0.5f }, 0, 0);
            }

            var clock = Stopwatch.StartNew();
            var worlds = new List<World>();
            List<(int NodeIndex, ushort[] Ids)> rootSpawnedIds = m_Catalog.CaptureSpawnedCardIds();
            try
            {
                V2SearchDefaults defaults = m_Model.SearchDefaults;
                string[] rootKeys = ExtractKeys(legal);
                string[] groupPrefix = ExtractGroupPrefix(prefix);
                var realDeckFlags = V2Encoder.ComputeOwnDeckFlags(m_Catalog, game.GameInstance.Settings.GetPlayerSettings(seat).Deck);
                EncodeInto(m_RootObs, game, tracker, seat, request, legal, tracker.StepInTurn, arena, null, groupPrefix.Length > 0, realDeckFlags);
                V2Encoder.PackBatchInto(m_BatchInputs, m_RootObsArray, 1, includePriv: false);
                V2FullOutputs real = m_Model.EvalRoot(m_BatchInputs);
                float rootValue = MatchScore(real.FairV[0]);
                float[] priors = Softmax(real.PolicyLogits, 0, legal.Count, Math.Max((float)defaults.RootTemp, 1e-4f));
                bool OutOfTime() => stopped() || (search.TimeBudgetMs > 0 && clock.ElapsedMilliseconds >= search.TimeBudgetMs);
                WorkerMessage PolicyOnly()
                {
                    float[] repeated = new float[legal.Count];
                    Array.Fill(repeated, rootValue);
                    return Report(legal, priors, repeated, 0, 0);
                }
                if (OutOfTime())
                {
                    return PolicyOnly();
                }

                bool mulligan = request is RequestMulliganAction;
                ResolveBudget(defaults, m_WorldCount, m_Iterations, mulligan, search,
                    out int worldCount, out int iterations, out double cScale,
                    out int minPassVisits, out int midturnTopK, out int maxMidturnSteps);

                Edge[] roots = PriorEdges(priors);
                SetPassFloor(game, seat, request, legal, roots, minPassVisits, m_Catalog, groupPrefix.Length > 0);
                if (worldCount <= 0 || iterations <= 0)
                {
                    return PolicyOnly();
                }

                int attempt = 0;
                var sampler = new V2WorldSampler(m_Catalog, game, tracker, seat, arena, real);
                if (defaults.PrivBlend > 0)
                {
                    EnsureObsPool(worldCount);
                }
                int rootObsCount = 0;
                EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(seat);
                int oppIdx = opponent.ToIndex();
                int seatIdx = seat.ToIndex();
                int consecutiveFailures = 0;
                while (worlds.Count < worldCount && consecutiveFailures < MaxAttemptsPerWorld)
                {
                    if (OutOfTime())
                    {
                        return PolicyOnly();
                    }
                    Playout copy = null;
                    try
                    {
                        var random = new V2WorldRandom(search.SearchSeed, ++attempt);
                        copy = Clone(game);
                        BattleDeck[] decks = sampler.Apply(copy.Game, random, worlds.Count);
                        V2Tracker worldTracker = tracker.Clone();
                        worldTracker.Remembered[oppIdx].Clear();
                        worldTracker.RememberedPower[oppIdx].Clear();
                        worldTracker.OwnKnownTop[oppIdx].Clear();
                        worldTracker.PendingBounceResets[oppIdx].Clear();
                        SearchPatches.OverrideInitialDecks(copy.Game, decks);
                        ARequestAction worldRequest = Replay.OpenRequest(copy.Game, seat, type => type == request.GetRequestType())
                            ?? throw new InvalidOperationException("a sampled world lost the root request");
                        List<GameAction> worldLegal = BindRoot(copy.Game, worldRequest, seat, settings, groupPrefix, rootKeys);
                        var deckFlags = new[]
                        {
                            V2Encoder.ComputeOwnDeckFlags(m_Catalog, decks[0]),
                            V2Encoder.ComputeOwnDeckFlags(m_Catalog, decks[1]),
                        };
                        if (defaults.PrivBlend > 0)
                        {
                            EncodeInto(m_ObsPool[rootObsCount], copy.Game, worldTracker, seat, worldRequest, worldLegal,
                                tracker.StepInTurn, arena, decks, groupPrefix.Length > 0, deckFlags[seatIdx]);
                            rootObsCount++;
                        }
                        Edge[] worldRootEdges = new Edge[rootKeys.Length];
                        for (int k = 0; k < rootKeys.Length; k++)
                        {
                            worldRootEdges[k] = new Edge();
                        }
                        worlds.Add(new World
                        {
                            Playout = copy,
                            Tracker = worldTracker,
                            InitialDecks = decks,
                            OwnDeckFlags = deckFlags,
                            SpawnedCardIds = rootSpawnedIds,
                            Baseline = rootValue,
                            Root = worldRootEdges,
                        });
                        copy = null;
                        consecutiveFailures = 0;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        if (defaults.PrivBlend > 0 && rootObsCount < m_ObsPool.Length)
                        {
                            m_ObsPool[rootObsCount].ClearAll();
                        }
                        consecutiveFailures++;
                    }
                    finally
                    {
                        SearchPatches.OverrideInitialDecks(null, null);
                        copy?.Game.Dispose();
                    }
                }
                if (attempt != worlds.Count)
                {
                    m_Log?.Invoke($"Search {search.Id}: rejected {attempt - worlds.Count} sampled worlds, admitted {worlds.Count}/{worldCount}");
                }
                if (worlds.Count == 0 || OutOfTime())
                {
                    return PolicyOnly();
                }
                if (rootObsCount > 0)
                {
                    V2Encoder.PackBatchInto(m_BatchInputs, m_ObsPool, rootObsCount, includePriv: true);
                    V2FullOutputs baseline = m_Model.EvalBaseline(m_BatchInputs, defaults.PrivBlend);
                    for (int i = 0; i < worlds.Count; i++)
                    {
                        worlds[i].Baseline = ClampUnitProb(Value(baseline, i, defaults.PrivBlend));
                    }
                }
                float sumBaseline = 0f;
                for (int i = 0; i < worlds.Count; i++)
                {
                    sumBaseline += worlds[i].Baseline;
                }
                float meanBaseline = sumBaseline / worlds.Count;

                int completed = 0;
                int rejected = 0;
                int evaluated = 0;
                long updates = 0;
                int worldOffset = 0;
                bool profile = Environment.GetEnvironmentVariable("GWENT_V2_PROFILE") == "1";
                if (profile) m_Model.ResetProfile();
                double tSetup = clock.Elapsed.TotalMilliseconds;
                double tSelect = 0, tRoll = 0, tEval = 0, tBackup = 0;
                int maxE = 0, maxA = 0, maxPH = 0;
                for (int iteration = 0; iteration < iterations && !OutOfTime(); iteration++)
                {
                    m_Catalog.ClearSpawnedCardIds();
                    m_Catalog.ClearAttackVars();
                    int[] actions = ReserveRootActions(roots, rootValue, defaults.CPuct, worlds.Count, worldOffset);
                    var leaves = new Leaf[worlds.Count];
                    try
                    {
                        double p0 = profile ? clock.Elapsed.TotalMilliseconds : 0;
                        for (int slot = 0; slot < worlds.Count; slot++)
                        {
                            int i = (worldOffset + slot) % worlds.Count;
                            leaves[i] = new Leaf { RootAction = actions[i] };
                            SelectLeaf(leaves[i], worlds[i], request, seat, arena, settings, groupPrefix, rootKeys, defaults.CPuct);
                        }
                        worldOffset = (worldOffset + 1) % worlds.Count;
                        double p1 = profile ? clock.Elapsed.TotalMilliseconds : 0;
                        RollForward(leaves, seat, defaults.PrivBlend, midturnTopK, maxMidturnSteps);
                        double p2 = profile ? clock.Elapsed.TotalMilliseconds : 0;
                        evaluated += Evaluate(leaves, seat, defaults.PrivBlend);
                        double p3 = profile ? clock.Elapsed.TotalMilliseconds : 0;
                        if (profile)
                        {
                            maxE = Math.Max(maxE, m_BatchInputs.MaxEntities);
                            maxA = Math.Max(maxA, m_BatchInputs.MaxActions);
                            maxPH = Math.Max(maxPH, m_BatchInputs.MaxPrivHand);
                        }
                        for (int i = 0; i < leaves.Length; i++)
                        {
                            Leaf leaf = leaves[i];
                            updates += (leaf.Cursor?.Updates ?? 0) + leaf.BranchUpdates;
                            if (Backup(leaf, roots[leaf.RootAction], worlds[i].Baseline, meanBaseline, seat, i))
                            {
                                completed++;
                            }
                            else
                            {
                                rejected++;
                            }
                        }
                        if (profile)
                        {
                            double p4 = clock.Elapsed.TotalMilliseconds;
                            tSelect += p1 - p0;
                            tRoll += p2 - p1;
                            tEval += p3 - p2;
                            tBackup += p4 - p3;
                        }
                    }
                    finally
                    {
                        SearchPatches.OverrideInitialDecks(null, null);
                        for (int i = 0; i < leaves.Length; i++)
                        {
                            leaves[i]?.DisposeCursors();
                        }
                    }
                }
                if (profile)
                {
                    m_Log?.Invoke($"Profile {search.Id}: total={clock.Elapsed.TotalMilliseconds:F0}ms setup={tSetup:F0}ms select={tSelect:F0}ms roll={tRoll:F0}ms eval={tEval:F0}ms backup={tBackup:F0}ms maxShape=({worlds.Count},{maxE},{maxA},{maxPH}) nn=[{m_Model.FormatProfile()}]");
                }
                if (rejected > 0)
                {
                    m_Log?.Invoke($"Search {search.Id}: rejected {rejected} simulations, backed up {completed}");
                }
                if (completed == 0)
                {
                    return PolicyOnly();
                }

                (float[] policy, float[] values) = CompletedQ(roots, rootValue, cScale);
                WorkerMessage report = Report(legal, policy, values, completed, evaluated);
                report.Updates = updates;
                return report;
            }
            finally
            {
                SearchPatches.OverrideInitialDecks(null, null);
                m_Catalog.RestoreSpawnedCardIds(rootSpawnedIds);
                m_Catalog.ClearAttackVars();
                foreach (World world in worlds)
                {
                    world.Playout.Game.Dispose();
                }
            }
        }

        private static string[] ExtractKeys(List<GameAction> actions)
        {
            string[] keys = new string[actions.Count];
            for (int i = 0; i < actions.Count; i++)
            {
                keys[i] = actions[i].Key;
            }
            return keys;
        }

        private static string[] ExtractGroupPrefix(List<GameAction> prefix)
        {
            if (prefix == null || prefix.Count == 0)
            {
                return Array.Empty<string>();
            }
            int count = 0;
            for (int i = 0; i < prefix.Count; i++)
            {
                if (prefix[i].Move == null) count++;
            }
            if (count == 0)
            {
                return Array.Empty<string>();
            }
            string[] result = new string[count];
            int idx = 0;
            for (int i = 0; i < prefix.Count; i++)
            {
                if (prefix[i].Move == null)
                {
                    result[idx++] = prefix[i].Key;
                }
            }
            return result;
        }

        private static List<GameAction> BindRoot(GameController game, ARequestAction request, EPlayerId seat, SearchSettings settings,
            ICollection<string> groupPrefix, string[] keys)
        {
            List<GameAction> options = Actions.Legal(request, game.PlayerManager.GetPlayer(seat), groupPrefix,
                settings.GroupPlays, neighbourSlots: settings.NeighbourSlots);
            var byKey = new Dictionary<string, GameAction>(options.Count, StringComparer.Ordinal);
            for (int i = 0; i < options.Count; i++)
            {
                byKey[options[i].Key] = options[i];
            }
            var bound = new List<GameAction>(keys.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                if (!byKey.TryGetValue(keys[i], out GameAction action))
                {
                    throw new InvalidOperationException($"the sampled position changed legal root action {keys[i]}");
                }
                bound.Add(action);
            }
            return bound;
        }

        private void EncodeInto(V2EncodedObs dst, GameController game, V2Tracker tracker, EPlayerId seat, ARequestAction request,
            List<GameAction> legal, int step, bool arena, BattleDeck[] decks, bool grouped, (bool CiriNovaOk, bool ShupeOk)? cachedOwnDeckFlags)
        {
            Card selected = null;
            if (grouped)
            {
                for (int i = 0; i < legal.Count; i++)
                {
                    if (legal[i].Kind == OptionKind.Play)
                    {
                        selected = legal[i].Card;
                        break;
                    }
                }
            }
            V2Encoder.EncodeInto(dst, m_Catalog, game, seat, request, legal, tracker, arena, step, selected,
                includePriv: decks != null, scratch: m_EncoderScratch, overrideInitialDecks: decks,
                cachedOwnDeckFlags: cachedOwnDeckFlags);
        }

        private void SelectLeaf(Leaf leaf, World world, ARequestAction rootRequest, EPlayerId seat, bool arena,
            SearchSettings settings, string[] groupPrefix, string[] rootKeys, double cPuct)
        {
            Edge incoming = world.Root[leaf.RootAction];
            Node node = incoming.Child ??= new Node();
            for (int depth = 1; depth < MaxTreeDepth && node.Expanded; depth++)
            {
                int action = SelectInternal(node, seat, cPuct);
                leaf.Path.Add((node, action));
                incoming = node.Edges[action];
                node = incoming.Child ??= new Node();
            }
            leaf.Incoming = incoming;
            leaf.Node = node;
            if (leaf.Node.Terminal is float terminal)
            {
                leaf.Value = terminal;
                return;
            }

            Playout copy = null;
            try
            {
                copy = Clone(world.Playout.Game);
                V2Tracker tracker = world.Tracker.Clone();
                V2Tracker.Attach(copy.Game, tracker);
                SearchPatches.OverrideInitialDecks(copy.Game, world.InitialDecks);
                ARequestAction request = Replay.OpenRequest(copy.Game, seat, type => type == rootRequest.GetRequestType())
                    ?? throw new InvalidOperationException("a sampled world lost the root request while cloning");
                List<GameAction> legal = BindRoot(copy.Game, request, seat, settings, groupPrefix, rootKeys);
                var cursor = new Cursor(copy, tracker, seat, request, legal, arena, world.InitialDecks,
                    m_Catalog, CloneSpawnedIds(world.SpawnedCardIds), world.OwnDeckFlags);
                leaf.Cursor = cursor;
                copy = null;
                cursor.Advance(leaf.RootAction);
                ReplayMidturn(cursor, world.Root[leaf.RootAction]);

                for (int i = 0; i < leaf.Path.Count; i++)
                {
                    var (parent, action) = leaf.Path[i];
                    CheckReplay(cursor, parent);
                    cursor.Advance(action);
                    ReplayMidturn(cursor, parent.Edges[action]);
                }
                if (leaf.Node.Expanded)
                {
                    CheckReplay(cursor, leaf.Node);
                }
                leaf.RollForward = !leaf.Node.Expanded && cursor.IsMidturn;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                leaf.Failed = true;
            }
            finally
            {
                copy?.Game.Dispose();
            }
        }

        private static List<(int NodeIndex, ushort[] Ids)> CloneSpawnedIds(List<(int NodeIndex, ushort[] Ids)> src)
        {
            if (src == null || src.Count == 0)
            {
                return null;
            }
            var copy = new List<(int NodeIndex, ushort[] Ids)>(src.Count);
            for (int i = 0; i < src.Count; i++)
            {
                copy.Add((src[i].NodeIndex, (ushort[])src[i].Ids.Clone()));
            }
            return copy;
        }

        private static void CheckReplay(Cursor cursor, Node node)
        {
            if (cursor.Playout.Ended || node.Seat != cursor.Seat || node.Keys.Length != cursor.Legal.Count)
            {
                throw new InvalidOperationException("a world did not replay the same decision");
            }
            for (int i = 0; i < node.Keys.Length; i++)
            {
                if (!string.Equals(node.Keys[i], cursor.Legal[i].Key, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("a world did not replay the same decision");
                }
            }
        }

        private static void ReplayMidturn(Cursor cursor, Edge edge)
        {
            if (edge.Midturn == null)
            {
                return;
            }
            for (int m = 0; m < edge.Midturn.Count; m++)
            {
                string key = edge.Midturn[m];
                int step = -1;
                if (!cursor.Playout.Ended)
                {
                    List<GameAction> legal = cursor.Legal;
                    for (int i = 0; i < legal.Count; i++)
                    {
                        if (string.Equals(legal[i].Key, key, StringComparison.Ordinal))
                        {
                            step = i;
                            break;
                        }
                    }
                }
                if (step < 0)
                {
                    throw new InvalidOperationException($"a sampled world changed cached continuation {key}");
                }
                cursor.Advance(step);
            }
        }

        private static int ArgMaxLogit(float[] logits, int offset, int count)
        {
            int best = 0;
            float bestVal = logits[offset];
            for (int j = 1; j < count; j++)
            {
                float v = logits[offset + j];
                if (v > bestVal)
                {
                    bestVal = v;
                    best = j;
                }
            }
            return best;
        }

        private static void PickTopKLogits(float[] logits, int offset, int legalCount, int k, Span<int> dest)
        {
            int picked = 0;
            for (int slot = 0; slot < k; slot++)
            {
                int best = -1;
                float bestVal = float.NegativeInfinity;
                for (int a = 0; a < legalCount; a++)
                {
                    bool used = false;
                    for (int p = 0; p < picked; p++)
                    {
                        if (dest[p] == a) { used = true; break; }
                    }
                    if (used) continue;
                    float v = logits[offset + a];
                    if (best < 0 || v > bestVal)
                    {
                        bestVal = v;
                        best = a;
                    }
                }
                if (best < 0) break;
                dest[picked++] = best;
            }
        }

        private void RollForward(Leaf[] leaves, EPlayerId rootSeat, double privBlend, int midturnTopK, int maxMidturnSteps)
        {
            var active = new List<(Leaf Leaf, MidturnBranch Branch)>(leaves.Length);
            for (int i = 0; i < leaves.Length; i++)
            {
                Leaf leaf = leaves[i];
                if (leaf != null && !leaf.Failed && leaf.RollForward && leaf.Cursor != null)
                {
                    active.Add((leaf, null));
                }
            }
            if (active.Count == 0)
            {
                return;
            }

            var encodedItems = new List<(Leaf Leaf, MidturnBranch Branch)>(active.Count);
            var nextActive = new List<(Leaf Leaf, MidturnBranch Branch)>(active.Count);
            int[] topActs = midturnTopK > 1 ? new int[Math.Min(midturnTopK, V2Encoder.MaxActions)] : Array.Empty<int>();
            bool anyBranched = false;

            for (int step = 0; step < maxMidturnSteps && active.Count > 0; step++)
            {
                bool finalize = step == maxMidturnSteps - 1;
                EnsureObsPool(active.Count);
                encodedItems.Clear();
                int encodedCount = 0;
                for (int i = 0; i < active.Count; i++)
                {
                    var (leaf, branch) = active[i];
                    Cursor cursor = branch != null ? branch.Cursor : leaf.Cursor;
                    if (cursor == null || cursor.Playout.Ended || cursor.Legal.Count == 0)
                    {
                        if (branch != null) branch.Status = BranchStatus.Skip;
                        else { leaf.Failed = true; leaf.RollForward = false; }
                        continue;
                    }
                    try
                    {
                        EncodeCursorInto(m_ObsPool[encodedCount], cursor, includePriv: false);
                        encodedItems.Add((leaf, branch));
                        encodedCount++;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        m_ObsPool[encodedCount].ClearAll();
                        if (branch != null)
                        {
                            branch.Status = BranchStatus.Skip;
                            leaf.BranchUpdates += cursor.Updates;
                            cursor.Playout.Game.Dispose();
                            branch.Cursor = null;
                        }
                        else
                        {
                            leaf.Failed = true;
                            leaf.RollForward = false;
                        }
                    }
                }
                if (encodedCount == 0)
                {
                    break;
                }

                V2Encoder.PackBatchInto(m_BatchInputs, m_ObsPool, encodedCount, includePriv: false);
                float[] logits = m_Model.EvalMidturn(m_BatchInputs);
                int maxA = m_BatchInputs.MaxActions;
                nextActive.Clear();

                for (int i = 0; i < encodedCount; i++)
                {
                    var (leaf, branch) = encodedItems[i];
                    int offset = i * maxA;
                    if (branch != null)
                    {
                        Cursor bCursor = branch.Cursor;
                        int best = ArgMaxLogit(logits, offset, bCursor.Legal.Count);
                        string key = bCursor.Legal[best].Key;
                        try
                        {
                            bCursor.Advance(best);
                            branch.SubActions.Add(key);
                            if (bCursor.Playout.Ended)
                            {
                                branch.TerminalRootVal = bCursor.TerminalValue(rootSeat);
                                branch.Status = BranchStatus.Terminal;
                                leaf.BranchUpdates += bCursor.Updates;
                                bCursor.Playout.Game.Dispose();
                                branch.Cursor = null;
                            }
                            else if (!finalize && bCursor.IsMidturn)
                            {
                                branch.Status = BranchStatus.Midturn;
                                nextActive.Add((leaf, branch));
                            }
                            else
                            {
                                branch.Status = BranchStatus.Eval;
                                branch.LeafSeat = bCursor.Seat;
                            }
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            branch.Status = BranchStatus.Skip;
                            leaf.BranchUpdates += bCursor.Updates;
                            bCursor.Playout.Game.Dispose();
                            branch.Cursor = null;
                        }
                        continue;
                    }

                    Cursor cursor = leaf.Cursor;
                    int legalCount = cursor.Legal.Count;
                    if (!ShouldBranchMidturn(leaf.Branched, leaf.Path.Count, midturnTopK, legalCount, cursor.Legal[0].Kind))
                    {
                        int best = ArgMaxLogit(logits, offset, legalCount);
                        string key = cursor.Legal[best].Key;
                        try
                        {
                            cursor.Advance(best);
                            (leaf.Midturn ??= new List<string>()).Add(key);
                            leaf.RollForward = !finalize && cursor.IsMidturn;
                            if (leaf.RollForward)
                            {
                                nextActive.Add((leaf, null));
                            }
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            leaf.Failed = true;
                            leaf.RollForward = false;
                        }
                        continue;
                    }

                    // Shallow OptionKind.Choice (path <= 1): branch into top-K distinct policy candidates.
                    int branchK = Math.Min(midturnTopK, legalCount);
                    PickTopKLogits(logits, offset, legalCount, branchK, topActs.AsSpan(0, branchK));

                    anyBranched = true;
                    leaf.Branched = true;
                    leaf.RollForward = false;
                    leaf.TacticalMover = cursor.Seat;
                    leaf.Branches = new List<MidturnBranch>(branchK);
                    leaf.Cursor = null;

                    Cursor[] branchCursors = new Cursor[branchK];
                    for (int k = 0; k < branchK - 1; k++)
                    {
                        try
                        {
                            branchCursors[k] = cursor.Clone(m_Catalog);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            branchCursors[k] = null;
                        }
                    }
                    branchCursors[branchK - 1] = cursor;

                    for (int k = 0; k < branchK; k++)
                    {
                        var br = new MidturnBranch();
                        leaf.Branches.Add(br);
                        Cursor bCursor = branchCursors[k];
                        if (bCursor == null)
                        {
                            br.Status = BranchStatus.Skip;
                            continue;
                        }
                        int act = topActs[k];
                        string key = bCursor.Legal[act].Key;
                        try
                        {
                            bCursor.Advance(act);
                            br.SubActions.Add(key);
                            if (bCursor.Playout.Ended)
                            {
                                br.TerminalRootVal = bCursor.TerminalValue(rootSeat);
                                br.Status = BranchStatus.Terminal;
                                leaf.BranchUpdates += bCursor.Updates;
                                bCursor.Playout.Game.Dispose();
                            }
                            else if (!finalize && bCursor.IsMidturn)
                            {
                                br.Status = BranchStatus.Midturn;
                                br.Cursor = bCursor;
                                nextActive.Add((leaf, br));
                            }
                            else
                            {
                                br.Status = BranchStatus.Eval;
                                br.LeafSeat = bCursor.Seat;
                                br.Cursor = bCursor;
                            }
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            br.Status = BranchStatus.Skip;
                            leaf.BranchUpdates += bCursor.Updates;
                            bCursor.Playout.Game.Dispose();
                        }
                    }
                }

                (active, nextActive) = (nextActive, active);
            }

            if (anyBranched)
            {
                CommitMidturnCandidates(leaves, rootSeat, privBlend);
            }
        }

        private void CommitMidturnCandidates(Leaf[] leaves, EPlayerId rootSeat, double privBlend)
        {
            var evalBranches = new List<(Leaf Leaf, MidturnBranch Branch)>();
            for (int i = 0; i < leaves.Length; i++)
            {
                Leaf leaf = leaves[i];
                if (leaf == null || !leaf.Branched || leaf.Branches == null) continue;
                for (int k = 0; k < leaf.Branches.Count; k++)
                {
                    MidturnBranch br = leaf.Branches[k];
                    br.EvalSlot = -1;
                    if (br.Status == BranchStatus.Eval && br.Cursor != null)
                    {
                        evalBranches.Add((leaf, br));
                    }
                }
            }

            float[] candVals = null;
            if (evalBranches.Count > 0)
            {
                EnsureObsPool(evalBranches.Count);
                bool includePriv = privBlend > 0;
                int encodedCount = 0;
                for (int i = 0; i < evalBranches.Count; i++)
                {
                    var (leaf, br) = evalBranches[i];
                    try
                    {
                        EncodeCursorInto(m_ObsPool[encodedCount], br.Cursor, includePriv);
                        br.EvalSlot = encodedCount++;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        m_ObsPool[encodedCount].ClearAll();
                        br.Status = BranchStatus.Skip;
                        leaf.BranchUpdates += br.Cursor.Updates;
                        br.Cursor.Playout.Game.Dispose();
                        br.Cursor = null;
                    }
                }
                if (encodedCount > 0)
                {
                    V2Encoder.PackBatchInto(m_BatchInputs, m_ObsPool, encodedCount, includePriv);
                    V2FullOutputs candOut = m_Model.EvalMidturnValues(m_BatchInputs, privBlend);
                    candVals = new float[encodedCount];
                    for (int i = 0; i < encodedCount; i++)
                    {
                        candVals[i] = ClampUnitProb(Value(candOut, i, privBlend));
                    }
                }
            }

            for (int i = 0; i < leaves.Length; i++)
            {
                Leaf leaf = leaves[i];
                if (leaf == null || !leaf.Branched || leaf.Branches == null) continue;
                EPlayerId mover = leaf.TacticalMover;
                int bestK = -1;
                float bestScore = float.NegativeInfinity;
                for (int k = 0; k < leaf.Branches.Count; k++)
                {
                    MidturnBranch br = leaf.Branches[k];
                    float score;
                    if (br.Status == BranchStatus.Eval && br.Cursor != null && br.EvalSlot >= 0 && candVals != null)
                    {
                        float rawV = ClampUnitProb(candVals[br.EvalSlot]);
                        score = br.LeafSeat == mover ? rawV : 1f - rawV;
                    }
                    else if (br.Status == BranchStatus.Terminal)
                    {
                        score = mover == rootSeat ? br.TerminalRootVal : 1f - br.TerminalRootVal;
                    }
                    else
                    {
                        score = float.NegativeInfinity;
                    }
                    if (float.IsFinite(score) && (bestK < 0 || score > bestScore))
                    {
                        bestScore = score;
                        bestK = k;
                    }
                }

                for (int k = 0; k < leaf.Branches.Count; k++)
                {
                    if (k == bestK) continue;
                    MidturnBranch br = leaf.Branches[k];
                    if (br.Cursor != null)
                    {
                        leaf.BranchUpdates += br.Cursor.Updates;
                        br.Cursor.Playout.Game.Dispose();
                        br.Cursor = null;
                    }
                }

                bool committed = false;
                if (bestK >= 0)
                {
                    MidturnBranch best = leaf.Branches[bestK];
                    if (best.Status == BranchStatus.Terminal)
                    {
                        (leaf.Midturn ??= new List<string>()).AddRange(best.SubActions);
                        leaf.Node.Terminal ??= best.TerminalRootVal;
                        leaf.Value = leaf.Node.Terminal.Value;
                        leaf.Cursor = null;
                        committed = true;
                    }
                    else if (best.Status == BranchStatus.Eval && best.Cursor != null)
                    {
                        (leaf.Midturn ??= new List<string>()).AddRange(best.SubActions);
                        leaf.Cursor = best.Cursor;
                        best.Cursor = null;
                        committed = true;
                    }
                }
                if (!committed)
                {
                    leaf.Failed = true;
                    leaf.Midturn = null;
                    leaf.Cursor = null;
                }
                leaf.Branches.Clear();
                leaf.Branched = false;
            }
        }

        private int Evaluate(Leaf[] leaves, EPlayerId seat, double privBlend)
        {
            int runningCount = 0;
            for (int i = 0; i < leaves.Length; i++)
            {
                Leaf leaf = leaves[i];
                if (leaf.Failed || leaf.Cursor == null)
                {
                    continue;
                }
                if (leaf.Cursor.Playout.Ended)
                {
                    try
                    {
                        leaf.Value = leaf.Node.Terminal ??= leaf.Cursor.TerminalValue(seat);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        leaf.Failed = true;
                    }
                }
                else
                {
                    runningCount++;
                }
            }
            if (runningCount == 0)
            {
                return 0;
            }

            EnsureObsPool(runningCount);
            bool includePriv = privBlend > 0;
            var running = new List<Leaf>(runningCount);
            int encodedCount = 0;
            for (int i = 0; i < leaves.Length; i++)
            {
                Leaf leaf = leaves[i];
                if (leaf.Failed || leaf.Cursor == null || leaf.Cursor.Playout.Ended)
                {
                    continue;
                }
                try
                {
                    EncodeCursorInto(m_ObsPool[encodedCount], leaf.Cursor, includePriv);
                    running.Add(leaf);
                    encodedCount++;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    m_ObsPool[encodedCount].ClearAll();
                    leaf.Failed = true;
                }
            }
            if (encodedCount == 0)
            {
                return 0;
            }

            V2Encoder.PackBatchInto(m_BatchInputs, m_ObsPool, encodedCount, includePriv);
            V2FullOutputs full = m_Model.EvalLeaves(m_BatchInputs, privBlend);
            for (int i = 0; i < running.Count; i++)
            {
                Leaf leaf = running[i];
                Cursor cursor = leaf.Cursor;
                float value = ClampUnitProb(Value(full, i, privBlend));
                leaf.Value = cursor.Seat == seat ? value : 1f - value;
                if (!leaf.Node.Expanded)
                {
                    leaf.Node.Seat = cursor.Seat;
                    leaf.Node.EvalV = leaf.Value;
                    leaf.Node.Keys = ExtractKeys(cursor.Legal);
                    leaf.Node.Edges = PriorEdges(Softmax(full.PolicyLogits, i * full.MaxActions, cursor.Legal.Count, 1f));
                }
            }
            return running.Count;
        }

        private void EncodeCursorInto(V2EncodedObs dst, Cursor cursor, bool includePriv)
        {
            SearchPatches.OverrideInitialDecks(cursor.Playout.Game, cursor.InitialDecks);
            Card selected = cursor.Legal[0].Kind == OptionKind.Play ? cursor.Legal[0].Card : null;
            (bool CiriNovaOk, bool ShupeOk)? flags = cursor.OwnDeckFlags != null
                ? cursor.OwnDeckFlags[cursor.Seat.ToIndex()]
                : ((bool, bool)?)null;
            V2Encoder.EncodeInto(dst, m_Catalog, cursor.Playout.Game, cursor.Seat, cursor.Request, cursor.Legal,
                cursor.Tracker, cursor.Arena, cursor.Tracker.StepInTurn, selected, includePriv,
                scratch: m_EncoderScratch, overrideInitialDecks: cursor.InitialDecks, cachedOwnDeckFlags: flags);
        }

        internal static bool Backup(Leaf leaf, Edge root, float baseline, float meanBaseline, EPlayerId seat, int worldIndex)
        {
            root.Pending--;
            if (leaf.Failed)
            {
                return false;
            }
            if (leaf.Midturn != null)
            {
                leaf.Incoming.Midturn = leaf.Midturn;
            }
            root.SharpMinusWide += Stratum(worldIndex);
            root.Visits++;
            // Skip Control-Variate centering on immediate depth-1 terminals (opponent-hand independent).
            float centeredVal = (leaf.Node?.Terminal.HasValue == true && leaf.Path.Count == 0)
                ? leaf.Value
                : leaf.Value - (baseline - meanBaseline);
            root.ValueSum += centeredVal;
            for (int i = 0; i < leaf.Path.Count; i++)
            {
                var (node, action) = leaf.Path[i];
                Edge edge = node.Edges[action];
                edge.Visits++;
                edge.ValueSum += node.Seat == seat ? (double)leaf.Value : 1d - leaf.Value;
            }
            return true;
        }

        internal static float ClampUnitProb(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 0.5f;

        // ONNX exports P(win) - P(loss). P(win) + P(draw)/2 = (1 + signedValue)/2.
        private static float MatchScore(float signedValue) => ClampUnitProb((1f + signedValue) * 0.5f);

        internal static float Value(V2FullOutputs full, int index) => Value(full, index, V2SearchDefaults.Standard.PrivBlend);

        internal static float Value(V2FullOutputs full, int index, double privBlend)
        {
            if (privBlend == 0)
            {
                return MatchScore(full.FairV[index]);
            }
            if (privBlend >= 0.999)
            {
                return MatchScore(full.PrivV[index]);
            }
            float blend = (float)privBlend;
            return ClampUnitProb((1f - blend) * MatchScore(full.FairV[index]) + blend * MatchScore(full.PrivV[index]));
        }

        private static void SetPassFloor(GameController game, EPlayerId seat, ARequestAction request, List<GameAction> legal,
            Edge[] roots, int minPassVisits, V2Catalog catalog, bool hasSelectedCard)
        {
            if (minPassVisits <= 0 || hasSelectedCard || request is not RequestPlayCardAction)
            {
                return;
            }
            Player player = game.PlayerManager.GetPlayer(seat);
            SetPassFloor(legal, roots, minPassVisits, game.RoundManager.CurrentRoundIndex, player.Crowns,
                player.OpponentPlayer.Crowns, player.OpponentPlayer.HasPassed,
                player.CurrentScore - player.OpponentPlayer.CurrentScore, catalog);
        }

        internal static void SetPassFloor(List<GameAction> legal, Edge[] roots, int minPassVisits, int roundIndex,
            int crowns, bool opponentPassed, int lead) =>
            SetPassFloor(legal, roots, minPassVisits, roundIndex, crowns, oppCrowns: 0, opponentPassed, lead, catalog: null);

        internal static void SetPassFloor(List<GameAction> legal, Edge[] roots, int minPassVisits, int roundIndex,
            int seatCrowns, int oppCrowns, bool opponentPassed, int lead, V2Catalog catalog = null)
        {
            if (minPassVisits <= 0 || roundIndex > 1 || legal.Count <= 1)
            {
                return;
            }
            if (!opponentPassed)
            {
                if (roundIndex == 0 || (roundIndex == 1 && seatCrowns >= 1))
                {
                    for (int i = 0; i < legal.Count; i++)
                    {
                        if (legal[i].Kind == OptionKind.Pass)
                        {
                            roots[i].Floor = Math.Min(minPassVisits, 16);
                            break;
                        }
                    }
                }
                return;
            }

            int deficit = Math.Max(0, -lead);
            bool passLosesMatch = roundIndex == 1 && ((seatCrowns == 0 && lead <= 0) || (oppCrowns >= 1 && lead < 0));
            int overtakeFloor = Math.Min(minPassVisits, 6);
            var overtakeCands = new List<(int Index, float Prior)>();
            for (int i = 0; i < legal.Count; i++)
            {
                GameAction move = legal[i];
                if (move.Kind == OptionKind.Pass)
                {
                    if (!passLosesMatch)
                    {
                        roots[i].Floor = Math.Min(minPassVisits, 16);
                    }
                }
                else if (move.Kind == OptionKind.Card && lead <= 0 && move.Card != null)
                {
                    Card card = move.Card;
                    bool isDisloyal = catalog != null
                        ? catalog.TryGetMeta(catalog.ToVocab(card.Template.Id), out StaticCardMeta meta) && meta.IsDisloyal
                        : (card.Template.Tokens & ECardToken.Disloyal) != 0 || card.Template.Placement.OpponentSide != 0;
                    if (!isDisloyal && card.Data.Power.CurrentPower > deficit)
                    {
                        overtakeCands.Add((i, roots[i].Prior));
                    }
                }
            }
            if (overtakeCands.Count > 1)
            {
                overtakeCands.Sort((a, b) =>
                {
                    int cmp = b.Prior.CompareTo(a.Prior);
                    return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
                });
            }
            int limit = Math.Min(4, overtakeCands.Count);
            for (int k = 0; k < limit; k++)
            {
                roots[overtakeCands[k].Index].Floor = overtakeFloor;
            }
        }

        internal static int[] ReserveRootActions(Edge[] roots, double rootValue, double cPuct, int worldCount, int offset)
        {
            var sharp = new Queue<int>((worldCount + 1) / 2);
            var wide = new Queue<int>((worldCount + 1) / 2);
            for (int slot = 0; slot < worldCount; slot++)
            {
                int world = (offset + slot) % worldCount;
                (Stratum(world) == 1 ? sharp : wide).Enqueue(world);
            }

            int maxFloorPicks = Math.Max(1, worldCount / 2);
            int floorPicks = 0;
            int[] actions = new int[worldCount];
            int[] batchBalance = new int[roots.Length];
            for (int i = 0; i < roots.Length; i++)
            {
                batchBalance[i] = roots[i].SharpMinusWide;
            }
            for (int slot = 0; slot < worldCount; slot++)
            {
                int action = SelectRoot(roots, rootValue, cPuct, allowFloor: floorPicks < maxFloorPicks, out bool usedFloor);
                if (usedFloor)
                {
                    floorPicks++;
                }
                int balance = batchBalance[action];
                bool preferSharp = balance < 0 || (balance == 0 && Stratum(slot + offset) == 1);
                Queue<int> preferred = preferSharp ? sharp : wide;
                Queue<int> alternate = preferSharp ? wide : sharp;
                int world = preferred.TryDequeue(out int index) ? index : alternate.Dequeue();
                actions[world] = action;
                roots[action].Pending++;
                batchBalance[action] += Stratum(world);
            }
            return actions;
        }

        private static int Stratum(int world) => world % 2 == 0 ? 1 : -1;

        internal static int SelectRoot(Edge[] edges, double rootValue, double cPuct) =>
            SelectRoot(edges, rootValue, cPuct, allowFloor: true, out _);

        internal static int SelectRoot(Edge[] edges, double rootValue, double cPuct, bool allowFloor, out bool usedFloor)
        {
            usedFloor = false;
            if (edges.Length <= 1)
            {
                return 0;
            }
            if (allowFloor)
            {
                int floor = -1;
                int bestFloorN = 0;
                float bestFloorP = 0f;
                for (int i = 0; i < edges.Length; i++)
                {
                    Edge edge = edges[i];
                    if (edge.Floor == 0) continue;
                    int visits = edge.Visits + edge.Pending;
                    if (visits < edge.Floor && (floor < 0 || visits < bestFloorN || (visits == bestFloorN && edge.Prior > bestFloorP)))
                    {
                        floor = i;
                        bestFloorN = visits;
                        bestFloorP = edge.Prior;
                    }
                }
                if (floor >= 0)
                {
                    usedFloor = true;
                    return floor;
                }
            }

            int totalN = 0;
            int totalEff = 0;
            double totalW = 0;
            for (int i = 0; i < edges.Length; i++)
            {
                Edge edge = edges[i];
                totalN += edge.Visits;
                totalEff += edge.Visits + edge.Pending;
                totalW += edge.ValueSum;
            }
            float parent = totalN > 0 ? (float)(totalW / totalN) : (float)rootValue;
            return SelectPuct(edges, parent, totalEff, (float)cPuct);
        }

        internal static int SelectInternal(Node node, EPlayerId rootSeat, double cPuct)
        {
            Edge[] edges = node.Edges;
            if (edges.Length <= 1)
            {
                return 0;
            }
            int totalN = 0;
            for (int i = 0; i < edges.Length; i++)
            {
                totalN += edges[i].Visits;
            }
            float moverValue = node.Seat == rootSeat ? node.EvalV : 1f - node.EvalV;
            return SelectPuct(edges, moverValue, totalN, (float)cPuct);
        }

        private static int SelectPuct(Edge[] edges, float parent, int totalEff, float cPuct)
        {
            float explore = MathF.Sqrt(Math.Max(1, totalEff));
            float fpu = Math.Clamp(parent - 0.05f, 0f, 1f);
            int best = 0;
            float bestScore = float.NegativeInfinity;
            for (int i = 0; i < edges.Length; i++)
            {
                Edge edge = edges[i];
                int n = edge.Visits;
                int vl = edge.Pending;
                int nEff = n + vl;
                float baseQ = n > 0 ? (float)(edge.ValueSum / n) : fpu;
                float q = nEff > 0 ? baseQ - 0.20f * vl / nEff : fpu;
                float score = q + cPuct * edge.Prior * explore / (1 + nEff);
                if (score > bestScore)
                {
                    best = i;
                    bestScore = score;
                }
            }
            return best;
        }

        internal static (float[], float[]) CompletedQ(Edge[] roots, double rootValue, double cScale)
        {
            int count = roots.Length;
            int totalN = 0;
            double priorSum = 0;
            double weightedQ = 0;
            for (int i = 0; i < count; i++)
            {
                Edge edge = roots[i];
                int n = edge.Visits;
                totalN += n;
                if (n > 0)
                {
                    double p = Math.Max(1e-7f, edge.Prior);
                    priorSum += p;
                    weightedQ += p * (edge.ValueSum / n);
                }
            }
            double vMix = totalN > 0 && priorSum > 1e-12
                ? (rootValue + totalN * (weightedQ / priorSum)) / (1.0 + totalN)
                : rootValue;

            float sqrtTot = MathF.Sqrt(Math.Max(1, totalN));
            float sigma = (float)cScale * (45f * sqrtTot / (sqrtTot + 25f));
            double k = 3.0 + 0.45 * sqrtTot;
            const float eps = 0.08f;

            float[] values = new float[count];
            float[] logits = new float[count];
            for (int i = 0; i < count; i++)
            {
                Edge edge = roots[i];
                float qComp = ClampUnitProb((float)((edge.ValueSum + k * vMix) / (edge.Visits + k)));
                values[i] = qComp;
                float qVal = (0.5f + eps) * MathF.Log((qComp + eps) / (1.0f - qComp + eps));
                logits[i] = MathF.Log(Math.Max(1e-7f, edge.Prior)) + sigma * qVal;
            }
            return (Softmax(logits, 0, count, 1f), values);
        }

        private static Edge[] PriorEdges(float[] priors)
        {
            float sum = 0f;
            for (int i = 0; i < priors.Length; i++)
            {
                sum += priors[i];
            }
            Edge[] edges = new Edge[priors.Length];
            float fallback = 1f / priors.Length;
            for (int i = 0; i < priors.Length; i++)
            {
                edges[i] = new Edge { Prior = sum > 1e-8f ? priors[i] / sum : fallback };
            }
            return edges;
        }

        private static float[] Softmax(float[] logits, int offset, int count, float temperature)
        {
            float[] probs = new float[count];
            float max = float.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                float scaled = logits[offset + i] / temperature;
                if (!float.IsFinite(scaled))
                {
                    throw new InvalidOperationException("ONNX did not produce finite legal policy logits");
                }
                probs[i] = scaled;
                max = Math.Max(max, scaled);
            }
            float sum = 0;
            for (int i = 0; i < count; i++)
            {
                probs[i] = MathF.Exp(probs[i] - max);
                sum += probs[i];
            }
            for (int i = 0; i < count; i++)
            {
                probs[i] /= sum;
            }
            return probs;
        }

        private static WorkerMessage Report(List<GameAction> legal, float[] policy, float[] values, int simulations, int evaluated)
        {
            int[] ranked = Enumerable.Range(0, legal.Count).OrderByDescending(index => policy[index]).ToArray();
            double probabilitySum = policy.Sum(probability => (double)probability);
            List<RootReport> roots = ranked.Select(index =>
            {
                double probability = policy[index] / probabilitySum;
                int visits = Math.Max(1, (int)Math.Round(1000 * probability));
                double value = values[index];
                return new RootReport
                {
                    Key = legal[index].Key, Visits = visits, Reward = visits * value, Squares = visits * value * value,
                    PriorSum = probability, PriorCount = 1,
                };
            }).ToList();
            if (roots.Count > 1 && roots[0].Visits == roots[1].Visits)
            {
                roots[0].Visits++;
                roots[0].Reward += values[ranked[0]];
                double value = values[ranked[0]];
                roots[0].Squares += value * value;
            }
            return new WorkerMessage { Iterations = simulations, Evaluated = evaluated, Roots = roots };
        }

        internal sealed class Cursor
        {
            private static readonly EPlayerId[] s_Seats = { EPlayerId.P1, EPlayerId.P2 };

            public Playout Playout { get; }
            public V2Tracker Tracker { get; }
            public BattleDeck[] InitialDecks { get; }
            public (bool CiriNovaOk, bool ShupeOk)[] OwnDeckFlags { get; }
            public bool Arena { get; }
            public EPlayerId Seat { get; private set; }
            public ARequestAction Request { get; private set; }
            public List<GameAction> Legal { get; private set; }
            public int Updates { get; private set; }
            public bool IsMidturn => !Playout.Ended && Legal.Count > 0 &&
                Legal[0].Kind is OptionKind.Play or OptionKind.Target or OptionKind.Row or OptionKind.Choice;
            private GameController Game => Playout.Game;
            private readonly V2Catalog m_Catalog;
            private List<(int NodeIndex, ushort[] Ids)> m_SpawnedCardIds;
            private ushort m_SelectedCardId;
            private EEndGameReason m_EndReason;

            public Cursor(Playout playout, V2Tracker tracker, EPlayerId seat, ARequestAction request,
                List<GameAction> legal, bool arena, BattleDeck[] decks)
                : this(playout, tracker, seat, request, legal, arena, decks, catalog: null, spawnedCardIds: null, ownDeckFlags: null)
            {
            }

            internal Cursor(Playout playout, V2Tracker tracker, EPlayerId seat, ARequestAction request,
                List<GameAction> legal, bool arena, BattleDeck[] decks, V2Catalog catalog,
                List<(int NodeIndex, ushort[] Ids)> spawnedCardIds, (bool CiriNovaOk, bool ShupeOk)[] ownDeckFlags)
            {
                Playout = playout;
                Tracker = tracker;
                Seat = seat;
                Request = request;
                Legal = legal;
                Arena = arena;
                InitialDecks = decks;
                m_Catalog = catalog;
                m_SpawnedCardIds = spawnedCardIds;
                OwnDeckFlags = ownDeckFlags;
                Game.ActionManager.BreakOnChange = false;
                Game.EventManager.OnGameEnded.CoreEvent.AddListener((_, reason) => m_EndReason = reason);
            }

            internal Cursor Clone(V2Catalog catalog)
            {
                Playout copy = V2TreeSearch.Clone(Game);
                try
                {
                    V2Tracker trackerCopy = Tracker.Clone();
                    V2Tracker.Attach(copy.Game, trackerCopy);
                    SearchPatches.OverrideInitialDecks(copy.Game, InitialDecks);
                    ARequestAction req = copy.Game.RequestManager.Get(Request.Id);
                    if (req == null || req.Expired || req.PlayerId != Seat || req.TargetPlayer != Seat)
                    {
                        req = Replay.OpenRequest(copy.Game, Seat, type => type == Request.GetRequestType());
                    }
                    if (req == null)
                    {
                        throw new InvalidOperationException("a midturn branch lost its open request while cloning");
                    }
                    Player player = copy.Game.PlayerManager.GetPlayer(Seat);
                    Card selectedCopy = m_SelectedCardId != 0 ? copy.Game.CardManager.GetCard(m_SelectedCardId) : null;
                    List<GameAction> legalCopy = V2Tracker.ModelLegal(req, player, selectedCopy);
                    if (legalCopy.Count > V2Encoder.MaxActions)
                    {
                        legalCopy.RemoveRange(V2Encoder.MaxActions, legalCopy.Count - V2Encoder.MaxActions);
                    }
                    if (legalCopy.Count != Legal.Count)
                    {
                        throw new InvalidOperationException("a midturn branch changed its legal action count while cloning");
                    }
                    var cloned = new Cursor(copy, trackerCopy, Seat, req, legalCopy, Arena, InitialDecks,
                        catalog ?? m_Catalog, CloneSpawnedIds(m_SpawnedCardIds), OwnDeckFlags);
                    cloned.m_SelectedCardId = m_SelectedCardId;
                    copy = null;
                    return cloned;
                }
                finally
                {
                    copy?.Game.Dispose();
                }
            }

            public void Advance(int option)
            {
                SearchPatches.OverrideInitialDecks(Game, InitialDecks);
                m_Catalog?.RestoreSpawnedCardIds(m_SpawnedCardIds);
                bool succeeded = false;
                try
                {
                    Tracker.BeginSimulationAdvance();
                    Card selected = Apply(Legal[option]);
                    m_SelectedCardId = selected?.Id ?? 0;
                    int updates = 0;
                    while (updates < MaxCursorUpdates)
                    {
                        if (Playout.Ended)
                        {
                            if (m_EndReason != EEndGameReason.Normal)
                            {
                                throw new InvalidOperationException($"the simulated game ended with {m_EndReason}");
                            }
                            succeeded = true;
                            return;
                        }
                        if (Replay.Settled(Game) && NextRequest(Game) is ARequestAction request)
                        {
                            Request = request;
                            Seat = Request.PlayerId;
                            Tracker.UpdateRemembered(Game);
                            Tracker.SyncFromHistory(Game);
                            Legal = V2Tracker.ModelLegal(Request, Game.PlayerManager.GetPlayer(Seat), selected);
                            if (Legal.Count > 0)
                            {
                                if (Tracker.ObserveDecision(Legal.Count))
                                {
                                    if (Legal.Count > V2Encoder.MaxActions)
                                    {
                                        Legal.RemoveRange(V2Encoder.MaxActions, Legal.Count - V2Encoder.MaxActions);
                                    }
                                    m_SelectedCardId = selected?.Id ?? 0;
                                    succeeded = true;
                                    return;
                                }
                                selected = Apply(Legal[0]);
                                m_SelectedCardId = selected?.Id ?? 0;
                                continue;
                            }
                            selected = null;
                            m_SelectedCardId = 0;
                        }

                        Game.Update();
                        Updates++;
                        updates++;
                    }
                    throw new InvalidOperationException("the simulated game stalled before opening a request");
                }
                finally
                {
                    if (m_Catalog != null)
                    {
                        m_SpawnedCardIds = succeeded ? m_Catalog.CaptureSpawnedCardIds() : null;
                        m_Catalog.ClearSpawnedCardIds();
                        m_Catalog.ClearAttackVars();
                    }
                }
            }

            private Card Apply(GameAction action)
            {
                if (action.Move != null)
                {
                    action.Move.Apply(Game.PlayerManager.GetPlayer(Seat), Request);
                    return null;
                }
                return action.Kind == OptionKind.Card && action.Card != null ? action.Card :
                    throw new InvalidOperationException("the simulated action has no move or selected card");
            }

            private static ARequestAction NextRequest(GameController game)
            {
                List<ARequestAction> requests = game.RequestManager.Requests;
                for (int si = 0; si < s_Seats.Length; si++)
                {
                    EPlayerId seat = s_Seats[si];
                    for (int ri = 0; ri < requests.Count; ri++)
                    {
                        ARequestAction request = requests[ri];
                        if (request.PlayerId == seat && request.TargetPlayer == seat && IsDecision(request.GetRequestType()) &&
                            !request.Expired && !request.IsFulfilled())
                        {
                            return request;
                        }
                    }
                }
                return null;
            }

            private static bool IsDecision(ERequestType type) => type is ERequestType.PlayCard or ERequestType.Mulligan or
                ERequestType.TargetCards or ERequestType.TargetLocations or ERequestType.Choice;

            internal static float RationalTerminalValue(float wdl, int scoreDiff)
            {
                float diff = scoreDiff;
                float tie = 0.5f + 0.5f * diff / (MathF.Abs(diff) + 25f);
                return 0.96f * wdl + 0.04f * tie;
            }

            public float TerminalValue(EPlayerId seat)
            {
                float wdl = Playout.Winner == seat ? 1f : Playout.Winner == Game.PlayerManager.GetOpponentPlayerId(seat) ? 0f : 0.5f;
                Player player = Game.PlayerManager.GetPlayer(seat);
                return RationalTerminalValue(wdl, player.CurrentScore - player.OpponentPlayer.CurrentScore);
            }
        }
    }
}

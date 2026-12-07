using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GwentAI.Practice;
using GwentAI.Search;
using GwentAI.Sim;
using GwentGameplay;
using RedLogger;

namespace GwentHost.V2
{
    internal sealed class V2SearchWorker : IDisposable
    {
        internal const int MemoryLimitExitCode = 3;
        internal const int DefaultWorlds = 16;
        internal const int DefaultIterations = 32;

        private sealed class ReplayCacheEntry : IDisposable
        {
            public WorkerMessage Setup;
            public string Context;
            public int Seed;
            public string Starting;
            public string Observer;
            public string[] Moves;
            public Replica BaseReplica;
            public Playout CachedPlayout;
            public V2Tracker Tracker;
            public List<(int NodeIndex, ushort[] Ids)> SpawnedCardIds;
            public long LastUsed;

            public GameController Game => CachedPlayout != null ? CachedPlayout.Game : BaseReplica.Game;

            public void Dispose()
            {
                CachedPlayout?.Game.Dispose();
                CachedPlayout = null;
                BaseReplica?.Dispose();
                BaseReplica = null;
            }
        }

        private const int MaxReplayCacheEntries = 2;
        private readonly GameSharedData m_Shared;
        private readonly IRedLogger m_Logger;
        private readonly V2Catalog m_Catalog;
        private readonly V2TreeSearch m_Search;
        private readonly Action<string> m_Log;
        private readonly Dictionary<string, ReplayCacheEntry> m_ReplayCache = new Dictionary<string, ReplayCacheEntry>(StringComparer.Ordinal);
        private long m_ReplayCacheClock;

        internal int ReplayCacheCount => m_ReplayCache.Count;

        internal V2SearchWorker(GameSharedData shared, IRedLogger logger, V2OnnxModel model, int worlds, int iterations, Action<string> log)
        {
            m_Shared = shared;
            m_Logger = logger;
            m_Catalog = new V2Catalog(shared);
            m_Search = new V2TreeSearch(m_Catalog, model, worlds, iterations, log);
            m_Log = log;
        }

        public void Dispose()
        {
            ClearReplayCache();
        }

        private void ClearReplayCache()
        {
            foreach (ReplayCacheEntry entry in m_ReplayCache.Values)
            {
                entry.Dispose();
            }
            m_ReplayCache.Clear();
        }

        private void RemoveReplayCache(string context)
        {
            string key = context ?? "";
            if (m_ReplayCache.TryGetValue(key, out ReplayCacheEntry existing))
            {
                m_ReplayCache.Remove(key);
                existing.Dispose();
            }
        }

        private void PutReplayCache(ReplayCacheEntry entry)
        {
            string key = entry.Context ?? "";
            entry.Context = key;
            RemoveReplayCache(key);
            while (m_ReplayCache.Count >= MaxReplayCacheEntries)
            {
                string oldestKey = null;
                long oldestTick = long.MaxValue;
                foreach (KeyValuePair<string, ReplayCacheEntry> kv in m_ReplayCache)
                {
                    if (kv.Value.LastUsed < oldestTick)
                    {
                        oldestTick = kv.Value.LastUsed;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey == null)
                {
                    break;
                }
                RemoveReplayCache(oldestKey);
            }
            entry.LastUsed = ++m_ReplayCacheClock;
            m_ReplayCache[key] = entry;
        }

        internal static ERequestType ParseRequestType(string s)
        {
            return s switch
            {
                "PlayCard" => ERequestType.PlayCard,
                "Mulligan" => ERequestType.Mulligan,
                "TargetCards" => ERequestType.TargetCards,
                "TargetLocations" => ERequestType.TargetLocations,
                "Choice" or "CardChoices" => ERequestType.Choice,
                _ => (ERequestType)Enum.Parse(typeof(ERequestType), s),
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int Run(string client, string modelDir, int port, int worlds, int iterations, long memoryLimitMB)
        {
            if (port < 0 || port > 65535 || worlds < 1 || iterations < 1 || memoryLimitMB < 0)
            {
                Console.Error.WriteLine("Search worker requires a valid port, positive world and iteration counts, and a nonnegative memory limit.");
                return 2;
            }

            void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out IRedLogger logger);
            V2Tracker.EnsureHookInstalled(harmony);
            using Timer monitor = memoryLimitMB == 0 ? null : new Timer(_ =>
            {
                using Process process = Process.GetCurrentProcess();
                long usedMB = process.WorkingSet64 / (1024 * 1024);
                if (usedMB > memoryLimitMB)
                {
                    Log($"{usedMB} MB in use exceeds the {memoryLimitMB} MB limit; exiting");
                    Environment.Exit(MemoryLimitExitCode);
                }
            }, null, 0, 1000);
            try
            {
                using V2OnnxModel model = new V2OnnxModel(V2OnnxModel.ResolveModelDir(modelDir), log: Log,
                    clientTags: () => V2StaticTags.Build(new V2Catalog(shared)));
                model.Warmup(Log);
                using V2SearchWorker worker = new V2SearchWorker(shared, logger, model, worlds, iterations, Log);
                worker.Listen(port);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Search worker: " + ex.Message);
                return 1;
            }
        }

        private void Listen(int port)
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, port);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();
            try
            {
                m_Log($"listening {((IPEndPoint)listener.LocalEndpoint).Port}");
                while (true)
                {
                    using TcpClient client = listener.AcceptTcpClient();
                    try
                    {
                        Serve(client);
                    }
                    catch (Exception ex)
                    {
                        m_Log("Search worker connection ended: " + ex.Message);
                    }
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        private void Serve(TcpClient client)
        {
            client.NoDelay = true;
            using NetworkStream stream = client.GetStream();
            using StreamReader reader = new StreamReader(stream, Encoding.UTF8);
            using StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            using CancellationTokenSource disconnect = new CancellationTokenSource();
            Channel<WorkerMessage> inbox = Channel.CreateUnbounded<WorkerMessage>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
            });
            Task input = Receive(reader, inbox.Writer, disconnect);
            Dictionary<string, WorkerMessage> contexts = new Dictionary<string, WorkerMessage>(StringComparer.Ordinal);
            Queue<WorkerMessage> pending = new Queue<WorkerMessage>();

            void Send(WorkerMessage reply) => writer.WriteLine(reply.Serialize());

            try
            {
                while (pending.Count > 0 || inbox.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                {
                    WorkerMessage message = pending.Count > 0 ? pending.Dequeue() : inbox.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();

                    bool Stopped()
                    {
                        bool stop = disconnect.IsCancellationRequested;
                        while (inbox.Reader.TryRead(out WorkerMessage next))
                        {
                            if (next.Type == WorkerMessage.Stop && next.Id == message.Id)
                            {
                                stop = true;
                            }
                            else
                            {
                                pending.Enqueue(next);
                            }
                        }
                        return stop;
                    }

                    try
                    {
                        switch (message.Type)
                        {
                            case WorkerMessage.Setup:
                                Store(contexts, message);
                                break;
                            case WorkerMessage.Search:
                                if (!contexts.TryGetValue(message.Context ?? "", out WorkerMessage setup))
                                {
                                    throw new InvalidOperationException("unknown context " + message.Context);
                                }
                                Search(setup, message, Send, Stopped);
                                break;
                            case WorkerMessage.Stop:
                                break;
                            default:
                                throw new InvalidOperationException("unknown message type " + message.Type);
                        }
                    }
                    catch (Exception ex)
                    {
                        m_Log($"Search worker {message.Type} {message.Id}: {ex.Message}");
                        Send(new WorkerMessage { Type = WorkerMessage.Error, Id = message.Id, Message = ex.Message });
                    }
                }
            }
            finally
            {
                ClearReplayCache();
                disconnect.Cancel();
                input.GetAwaiter().GetResult();
            }
        }

        private static async Task Receive(StreamReader reader, ChannelWriter<WorkerMessage> inbox, CancellationTokenSource disconnect)
        {
            Exception failure = null;
            try
            {
                while (await reader.ReadLineAsync(disconnect.Token).ConfigureAwait(false) is string line)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }
                    WorkerMessage message = WorkerMessage.Parse(line) ?? throw new InvalidOperationException("empty worker message");
                    await inbox.WriteAsync(message, disconnect.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (disconnect.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                disconnect.Cancel();
                inbox.TryComplete(failure);
            }
        }

        private void Store(Dictionary<string, WorkerMessage> contexts, WorkerMessage setup)
        {
            if (string.IsNullOrWhiteSpace(setup.Context) || setup.P1 == null || setup.P2 == null ||
                (setup.Observer != nameof(EPlayerId.P1) && setup.Observer != nameof(EPlayerId.P2)))
            {
                throw new InvalidOperationException("setup requires a context, two decks, and an observing seat");
            }
            if (setup.Parameters is { Oracle: true } or { HandOracle: true } or { ListOracle: true })
            {
                throw new InvalidOperationException("V2 search requires a fair setup");
            }
            int divider = setup.Context.LastIndexOf('/');
            string game = divider < 0 ? setup.Context : setup.Context[..(divider + 1)];
            foreach (string prior in contexts.Keys.Where(key => !key.StartsWith(game, StringComparison.Ordinal)).ToArray())
            {
                contexts.Remove(prior);
            }
            foreach (string cached in m_ReplayCache.Keys.Where(key => !key.StartsWith(game, StringComparison.Ordinal)).ToArray())
            {
                RemoveReplayCache(cached);
            }
            RemoveReplayCache(setup.Context);
            contexts[setup.Context] = setup;
        }

        internal static V2Tracker TrackReplay(GameController game)
        {
            var tracker = new V2Tracker();
            V2Tracker.Attach(game, tracker, trackReplayMoves: true);
            // Both replica seats share this replay. Record visibility at
            // decision time so concealed/bounced cards keep last-seen power.
            var scripted = (ScriptedPlayer)game.PlayerManager.GetPlayer(EPlayerId.P1);
            scripted.Replay.BeforeAnswer = request =>
            {
                if (request.PlayerId == request.TargetPlayer)
                {
                    tracker.UpdateRemembered(game);
                }
            };
            return tracker;
        }

        internal static Card TrackRootDecision(GameController game, V2Tracker tracker, ARequestAction request, Player player,
            IReadOnlyList<string> prefix, bool groupPlays, bool neighbourSlots)
        {
            tracker.FinishReplay();
            Card selectedCard = null;
            if (request is RequestPlayCardAction && prefix.Count > 0)
            {
                tracker.ObserveDecision(V2Tracker.ModelLegal(request, player).Count);
                selectedCard = Actions.Legal(request, player, prefix.ToArray(), groupPlays, neighbourSlots: neighbourSlots)
                    .FirstOrDefault()?.Card;
            }
            else
            {
                int requestId = request.Id;
                foreach (string key in prefix)
                {
                    // The preceding move is already reflected in the open request.
                    List<GameAction> options = Actions.Legal(request, player, Array.Empty<string>(), groupPlays, neighbourSlots: neighbourSlots);
                    Move move = options.Find(option => option.Key == key)?.Move
                        ?? throw new InvalidOperationException($"prefix step {key} is not legal in the replay");
                    tracker.ObserveDecision(options.Count);
                    move.Apply(player, request);
                    for (int i = 0; game.ActionManager.HasActions && i < 64; i++)
                    {
                        game.Update();
                    }
                    if (!Replay.Settled(game) || request.Expired || request.Id != requestId || !game.RequestManager.Requests.Contains(request))
                    {
                        throw new InvalidOperationException($"request did not remain open after prefix step {key}");
                    }
                }
            }
            tracker.ObserveDecision(V2Tracker.ModelLegal(request, player, selectedCard).Count);
            return selectedCard;
        }

        private bool TryGetMatchingCache(WorkerMessage setup, List<string> moves, out ReplayCacheEntry cache)
        {
            cache = null;
            string key = setup?.Context ?? "";
            if (!m_ReplayCache.TryGetValue(key, out ReplayCacheEntry entry) ||
                !ReferenceEquals(entry.Setup, setup) ||
                !string.Equals(entry.Context, key, StringComparison.Ordinal) ||
                entry.Seed != setup.Seed ||
                !string.Equals(entry.Starting, setup.Starting, StringComparison.Ordinal) ||
                !string.Equals(entry.Observer, setup.Observer, StringComparison.Ordinal) ||
                moves.Count < entry.Moves.Length)
            {
                return false;
            }
            for (int i = 0; i < entry.Moves.Length; i++)
            {
                if (!string.Equals(moves[i], entry.Moves[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }
            cache = entry;
            return true;
        }

        private static ARequestAction ReachIncremental(Playout playout, Replay replay, EPlayerId seat, ERequestType type,
            out int updates, out string error)
        {
            updates = 0;
            error = null;
            GameController game = playout.Game;
            game.ActionManager.BreakOnChange = false;
            int applied = -1;
            int progressAt = 0;
            while (!playout.Ended)
            {
                replay.Pump();
                if (replay.Done && Replay.Settled(game))
                {
                    ARequestAction open = Replay.OpenRequest(game, seat, kind => kind == type);
                    if (open != null)
                    {
                        return open;
                    }
                }
                game.Update();
                updates++;
                replay.Pump();
                if (replay.Applied != applied)
                {
                    applied = replay.Applied;
                    progressAt = updates;
                }
                if (replay.Done && Replay.Settled(game))
                {
                    ARequestAction open = Replay.OpenRequest(game, seat, kind => kind == type);
                    if (open != null)
                    {
                        return open;
                    }
                }
                if (updates - progressAt > Replica.StallUpdates)
                {
                    error = replay.Done
                        ? $"the {type} request never opened after {applied} incremental moves"
                        : $"no request for incremental move {applied}";
                    return null;
                }
            }
            error = $"the game ended after {replay.Applied} incremental moves";
            return null;
        }

        private bool TryAcquireCachedPosition(
            WorkerMessage setup,
            WorkerMessage search,
            EPlayerId seat,
            ERequestType type,
            List<string> moves,
            List<string> prefix,
            SearchSettings settings,
            out Playout searchPlayout,
            out V2Tracker searchTracker,
            out ARequestAction searchRequest,
            out string fingerprint,
            out int updates,
            out int applied)
        {
            searchPlayout = null;
            searchTracker = null;
            searchRequest = null;
            fingerprint = null;
            updates = 0;
            applied = 0;

            string cacheKey = setup.Context ?? "";
            if (!TryGetMatchingCache(setup, moves, out ReplayCacheEntry cache))
            {
                return false;
            }

            Playout workPlayout = null;
            try
            {
                workPlayout = Playout.Clone(cache.Game, (players, id) => new ScriptedPlayer(players, id), exact: true);
                V2Tracker workTracker = cache.Tracker.Clone();
                m_Catalog.RestoreSpawnedCardIds(cache.SpawnedCardIds);
                m_Catalog.ClearAttackVars();

                bool exactHit = moves.Count == cache.Moves.Length && Replay.Settled(workPlayout.Game);
                ARequestAction open = exactHit ? Replay.OpenRequest(workPlayout.Game, seat, kind => kind == type) : null;
                if (open != null)
                {
                    V2Tracker.Attach(workPlayout.Game, workTracker, trackReplayMoves: false);
                    string fp = Fingerprint.Of(workPlayout.Game, seat, open, prefix, settings.GroupPlays, settings.NeighbourSlots);
                    if (search.Fingerprint != null && !string.Equals(search.Fingerprint, fp, StringComparison.Ordinal))
                    {
                        workPlayout.Game.Dispose();
                        workPlayout = null;
                        RemoveReplayCache(cacheKey);
                        return false;
                    }
                    cache.LastUsed = ++m_ReplayCacheClock;
                    searchPlayout = workPlayout;
                    workPlayout = null;
                    searchTracker = workTracker;
                    searchRequest = open;
                    fingerprint = fp;
                    updates = 0;
                    applied = moves.Count;
                    return true;
                }

                // Prefix extension (or advancing to a subsequent request with the same moves).
                V2Tracker.Attach(workPlayout.Game, workTracker, trackReplayMoves: true);
                var extraMoves = new List<Move>(moves.Count - cache.Moves.Length);
                for (int i = cache.Moves.Length; i < moves.Count; i++)
                {
                    extraMoves.Add(Move.Parse(moves[i]));
                }
                Replay extraReplay = new Replay(workPlayout.Game, extraMoves);
                extraReplay.BeforeAnswer = req =>
                {
                    if (req.PlayerId == req.TargetPlayer)
                    {
                        workTracker.UpdateRemembered(workPlayout.Game);
                    }
                };
                ((ScriptedPlayer)workPlayout.Game.PlayerManager.GetPlayer(EPlayerId.P1)).Replay = extraReplay;
                ((ScriptedPlayer)workPlayout.Game.PlayerManager.GetPlayer(EPlayerId.P2)).Replay = extraReplay;
                workTracker.UpdateRemembered(workPlayout.Game);

                ARequestAction reached = ReachIncremental(workPlayout, extraReplay, seat, type, out int incUpdates, out _);
                ((ScriptedPlayer)workPlayout.Game.PlayerManager.GetPlayer(EPlayerId.P1)).Replay = null;
                ((ScriptedPlayer)workPlayout.Game.PlayerManager.GetPlayer(EPlayerId.P2)).Replay = null;
                if (reached == null)
                {
                    workPlayout.Game.Dispose();
                    workPlayout = null;
                    RemoveReplayCache(cacheKey);
                    return false;
                }

                List<(int NodeIndex, ushort[] Ids)> postSpawned = m_Catalog.CaptureSpawnedCardIds();
                string extFp = Fingerprint.Of(workPlayout.Game, seat, reached, prefix, settings.GroupPlays, settings.NeighbourSlots);
                if (search.Fingerprint != null && !string.Equals(search.Fingerprint, extFp, StringComparison.Ordinal))
                {
                    workPlayout.Game.Dispose();
                    workPlayout = null;
                    RemoveReplayCache(cacheKey);
                    return false;
                }

                // Clone an isolated search copy and promote the pre-prefix workPlayout into the cache.
                Playout clonedSearch = Playout.Clone(workPlayout.Game, (players, id) => new ScriptedPlayer(players, id), exact: true);
                try
                {
                    V2Tracker clonedTracker = workTracker.Clone();
                    V2Tracker.Attach(clonedSearch.Game, clonedTracker, trackReplayMoves: false);
                    ARequestAction clonedReq = clonedSearch.Game.RequestManager.Get(reached.Id);
                    if (clonedReq == null || clonedReq.Expired || clonedReq.PlayerId != seat || clonedReq.TargetPlayer != seat)
                    {
                        clonedReq = Replay.OpenRequest(clonedSearch.Game, seat, kind => kind == type);
                    }
                    if (clonedReq == null)
                    {
                        throw new InvalidOperationException("cloned incremental replay lost open request");
                    }

                    Playout oldCached = cache.CachedPlayout;
                    cache.CachedPlayout = workPlayout;
                    workPlayout = null;
                    cache.Moves = moves.ToArray();
                    cache.Tracker = workTracker;
                    cache.SpawnedCardIds = postSpawned;
                    cache.LastUsed = ++m_ReplayCacheClock;
                    oldCached?.Game.Dispose();

                    m_Catalog.RestoreSpawnedCardIds(postSpawned);
                    searchPlayout = clonedSearch;
                    clonedSearch = null;
                    searchTracker = clonedTracker;
                    searchRequest = clonedReq;
                    fingerprint = extFp;
                    updates = incUpdates;
                    applied = moves.Count;
                    return true;
                }
                finally
                {
                    clonedSearch?.Game.Dispose();
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                RemoveReplayCache(cacheKey);
                return false;
            }
            finally
            {
                workPlayout?.Game.Dispose();
            }
        }

        internal void Search(WorkerMessage setup, WorkerMessage search, Action<WorkerMessage> send, Func<bool> stopped)
        {
            if (search.Hidden != null)
            {
                throw new InvalidOperationException("Neural search requires a fair request");
            }
            Stopwatch elapsed = Stopwatch.StartNew();
            EPlayerId seat = Enum.Parse<EPlayerId>(setup.Observer);
            ERequestType type = ParseRequestType(search.Request);
            SearchSettings settings = setup.Parameters ?? new SearchSettings { GroupPlays = true };
            bool arena = setup.Belief?.ArenaDeck == true;
            List<string> moves = search.Moves ?? new List<string>();
            List<string> prefix = search.Prefix ?? new List<string>();

            Replica ownedReplica = null;
            Playout ownedPlayout = null;
            try
            {
                GameController game;
                V2Tracker tracker;
                ARequestAction request;
                string fingerprint;
                int replayUpdates;
                int applied;

                if (TryAcquireCachedPosition(setup, search, seat, type, moves, prefix, settings,
                    out ownedPlayout, out tracker, out request, out fingerprint, out replayUpdates, out applied))
                {
                    game = ownedPlayout.Game;
                }
                else
                {
                    string cacheKey = setup.Context ?? "";
                    RemoveReplayCache(cacheKey);
                    m_Catalog.ClearSpawnedCardIds();
                    m_Catalog.ClearAttackVars();
                    Replica fresh = new Replica(m_Shared, m_Logger, setup.Seed, setup.Starting, setup.P1, setup.P2, moves);
                    bool keepFresh = false;
                    try
                    {
                        V2Tracker freshTracker = TrackReplay(fresh.Game);
                        ARequestAction freshReq = fresh.Reach(seat, type, out string error);
                        if (freshReq == null)
                        {
                            throw new InvalidOperationException("replay failed: " + error);
                        }
                        List<(int NodeIndex, ushort[] Ids)> postSpawned = m_Catalog.CaptureSpawnedCardIds();
                        fingerprint = Fingerprint.Of(fresh.Game, seat, freshReq, prefix, settings.GroupPlays, settings.NeighbourSlots);
                        replayUpdates = fresh.Updates;
                        applied = fresh.Applied;

                        bool fingerprintOk = search.Fingerprint == null ||
                            string.Equals(search.Fingerprint, fingerprint, StringComparison.Ordinal);
                        if (fingerprintOk)
                        {
                            // Store pre-prefix Replica in the cache and search on an isolated clone.
                            Playout clonedSearch = Playout.Clone(fresh.Game, (players, id) => new ScriptedPlayer(players, id), exact: true);
                            try
                            {
                                V2Tracker clonedTracker = freshTracker.Clone();
                                V2Tracker.Attach(clonedSearch.Game, clonedTracker, trackReplayMoves: false);
                                ARequestAction clonedReq = clonedSearch.Game.RequestManager.Get(freshReq.Id);
                                if (clonedReq == null || clonedReq.Expired || clonedReq.PlayerId != seat || clonedReq.TargetPlayer != seat)
                                {
                                    clonedReq = Replay.OpenRequest(clonedSearch.Game, seat, kind => kind == type);
                                }
                                if (clonedReq == null)
                                {
                                    throw new InvalidOperationException("cloned fresh replay lost open request");
                                }
                                PutReplayCache(new ReplayCacheEntry
                                {
                                    Setup = setup,
                                    Context = cacheKey,
                                    Seed = setup.Seed,
                                    Starting = setup.Starting,
                                    Observer = setup.Observer,
                                    Moves = moves.ToArray(),
                                    BaseReplica = fresh,
                                    CachedPlayout = null,
                                    Tracker = freshTracker,
                                    SpawnedCardIds = postSpawned,
                                });
                                keepFresh = true;
                                ownedPlayout = clonedSearch;
                                clonedSearch = null;
                                game = ownedPlayout.Game;
                                tracker = clonedTracker;
                                request = clonedReq;
                            }
                            finally
                            {
                                clonedSearch?.Game.Dispose();
                            }
                        }
                        else
                        {
                            ownedReplica = fresh;
                            keepFresh = true;
                            game = fresh.Game;
                            tracker = freshTracker;
                            request = freshReq;
                        }
                    }
                    finally
                    {
                        if (!keepFresh)
                        {
                            fresh.Dispose();
                        }
                    }
                }

                // Emit Ready BEFORE validating prefix steps or failing on fingerprint mismatch
                // so the coordinator always receives the exact replayed fingerprint diff.
                double replayMs = elapsed.Elapsed.TotalMilliseconds;
                send(new WorkerMessage { Type = WorkerMessage.Ready, Id = search.Id, Fingerprint = fingerprint, ReplayMs = replayMs, Updates = replayUpdates });
                if (search.Fingerprint != null && !string.Equals(search.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"position differs from the live game after {applied} moves");
                }

                Player player = game.PlayerManager.GetPlayer(seat);
                var taken = new List<string>(prefix.Count);
                var steps = new List<GameAction>(prefix.Count);
                foreach (string key in prefix)
                {
                    GameAction action = Actions.Legal(request, player, taken, settings.GroupPlays,
                        neighbourSlots: settings.NeighbourSlots).Find(option => option.Key == key);
                    steps.Add(action ?? throw new InvalidOperationException($"prefix step {key} is not legal in the replay"));
                    taken.Add(key);
                }

                List<GameAction> legal = Actions.Legal(request, player, prefix, settings.GroupPlays,
                    neighbourSlots: settings.NeighbourSlots);
                if (type == ERequestType.PlayCard && prefix.Count == 0)
                {
                    Actions.RemoveEarlyPass(legal, player, settings);
                }
                if (legal.Count == 0)
                {
                    throw new InvalidOperationException("Neural search cannot encode 0 legal root actions");
                }
                if (legal.Count > V2Encoder.MaxActions)
                {
                    legal.RemoveRange(V2Encoder.MaxActions, legal.Count - V2Encoder.MaxActions);
                }

                if (type != ERequestType.PlayCard && prefix.Count > 0)
                {
                    m_Catalog.ClearAttackVars();
                }
                TrackRootDecision(game, tracker, request, player, prefix, settings.GroupPlays, settings.NeighbourSlots);
                if (type != ERequestType.PlayCard && prefix.Count > 0)
                {
                    var byKey = Actions.Legal(request, player, Array.Empty<string>(), settings.GroupPlays,
                        neighbourSlots: settings.NeighbourSlots).ToDictionary(option => option.Key, StringComparer.Ordinal);
                    legal = legal.Select(option => byKey.TryGetValue(option.Key, out GameAction rebound) ? rebound :
                        throw new InvalidOperationException($"the applied prefix changed legal root action {option.Key}")).ToList();
                }
                tracker.UpdateRemembered(game);
                // Union replay-observed memory with wire Remembered (matching v2_practice.rs).
                Dictionary<ushort, int> seatRemembered = tracker.Remembered[seat.ToIndex()];
                foreach (var entry in WorkerMessage.RememberedMap(search.Remembered))
                {
                    seatRemembered[entry.Key] = entry.Value;
                }
                tracker.SyncFromHistory(game);
                // Defense-in-depth (matching Rust v2_practice.rs): scrub opponent-private tracker maps
                // on the isolated search tracker before entering V2TreeSearch.
                int oppIdx = game.PlayerManager.GetOpponentPlayerId(seat).ToIndex();
                tracker.Remembered[oppIdx].Clear();
                tracker.RememberedPower[oppIdx].Clear();
                tracker.OwnKnownTop[oppIdx].Clear();
                tracker.PendingBounceResets[oppIdx].Clear();

                WorkerMessage result = m_Search.Search(game, tracker, seat, request, legal, steps, arena, settings, search, stopped);
                result.Type = WorkerMessage.Done;
                result.Id = search.Id;
                result.RunMs = elapsed.Elapsed.TotalMilliseconds - replayMs;
                send(result);
                m_Log($"Search {search.Id} {search.Context}: {type} after {applied} moves, replay {replayMs:F0} ms, " +
                    $"{result.Iterations} simulations in {result.RunMs:F0} ms, best {result.Roots[0].Key}");
            }
            finally
            {
                ownedPlayout?.Game.Dispose();
                ownedReplica?.Dispose();
            }
        }
    }
}

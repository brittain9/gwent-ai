using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using GwentAI.Search;
using GwentGameplay;

namespace GwentAI.Practice
{
    // Coordinates neural search requests between the game client and the local
    // .NET 10 worker process over loopback TCP.
    public class WorkerSearch : ISearch
    {
        public const string EndpointsVariable = "GWENT_SEARCH_WORKERS";

        private class Worker
        {
            public string Host;
            public int Port;
            public TcpClient Client;
            public StreamWriter Out;
            public readonly Dictionary<string, WorkerSearch> Contexts = new Dictionary<string, WorkerSearch>();
            public string Game;
            public bool Failed;
            public bool FailureLogged;
            public int Id;
            public WorkerMessage Ready, Progress, Done, Error;

            public string Name => Host + ":" + Port;
        }

        private static readonly Dictionary<string, Worker> s_Pool = new Dictionary<string, Worker>();
        private static readonly object s_Sync = new object();
        private readonly List<Worker> m_Workers = new List<Worker>();
        private SearchSettings m_Settings;
        private SearchSettings m_WorkerSettings;
        private readonly Belief m_Belief;
        private readonly bool m_Ranked;
        private V2SearchTier m_SearchTier;
        private string m_SearchTierLabel;
        private int m_ActiveId;
        private int m_CancelId;
        private int m_CancelGen;
        private readonly Action<string> m_Log;
        private IDictionary<ushort, int> m_Remembered;
        private static int s_NextId;
        private readonly HashSet<string> m_Reported = new HashSet<string>();

        public int ReadyGraceMs = 15000;
        public int DoneGraceMs = 1500;
        public int ConnectTimeoutMs = 500;
        public const int MaxWaitMs = 120000;

        internal string SearchTierName
        {
            get
            {
                lock (s_Sync)
                {
                    return m_SearchTierLabel ?? (m_SearchTier ?? V2SearchTiers.Default).Name;
                }
            }
        }

        internal double SearchCScale
        {
            get
            {
                lock (s_Sync)
                {
                    return (m_SearchTier ?? V2SearchTiers.Default).CScale;
                }
            }
        }

        internal int SearchWorlds
        {
            get
            {
                V2SearchTier tier;
                string tierLabel;
                SearchSettings settings;
                lock (s_Sync)
                {
                    tier = m_SearchTier;
                    tierLabel = m_SearchTierLabel;
                    settings = m_Settings;
                }
                V2SearchTiers.ResolveRequest(tier, tierLabel, settings.Iterations, 0, isMulligan: false,
                    isRanked: m_Ranked, rankedMulliganScale: settings.MulliganScale,
                    out int worlds, out _, out _, out _);
                return worlds;
            }
        }

        public IDictionary<ushort, int> Remembered
        {
            get => m_Remembered;
            set => m_Remembered = value;
        }

        public int Count => m_Workers.Count;
        public int? MoveCount;
        public Func<bool> Abort;

        private bool Aborted => Abort != null && Abort();
        private List<Worker> m_Yielding;
        private int m_YieldingId;

        public static List<string> Endpoints()
        {
            string value = Environment.GetEnvironmentVariable(EndpointsVariable);
            return string.IsNullOrEmpty(value) ? new List<string>()
                : value.Split(',').Select(part => part.Trim()).Where(part => part.Length > 0).ToList();
        }

        private static Worker PooledWorker(string endpoint)
        {
            string host = "127.0.0.1";
            string portText = endpoint;
            int colon = endpoint.LastIndexOf(':');
            if (colon >= 0)
            {
                host = endpoint.Substring(0, colon);
                portText = endpoint.Substring(colon + 1);
            }
            int port = int.Parse(portText);
            string key = host + ":" + port;
            lock (s_Sync)
            {
                if (!s_Pool.TryGetValue(key, out Worker worker))
                {
                    worker = s_Pool[key] = new Worker { Host = host, Port = port };
                }
                return worker;
            }
        }

        internal WorkerSearch(IEnumerable<string> endpoints, SearchSettings settings, Belief belief, Action<string> log,
                              bool ranked = false, V2SearchTier tier = null, string tierLabel = null)
        {
            m_Settings = settings;
            m_Belief = belief;
            m_Ranked = ranked;
            m_SearchTier = tier ?? V2SearchTiers.Current;
            m_SearchTierLabel = tierLabel;
            m_Log = log;
            m_WorkerSettings = SetupSettings(settings);
            foreach (string endpoint in endpoints)
            {
                m_Workers.Add(PooledWorker(endpoint));
            }
            if (m_Workers.Count == 0)
            {
                throw new ArgumentException("No search worker endpoints");
            }
        }

        internal void UpdateSettings(SearchSettings settings, V2SearchTier tier, string tierLabel = null)
        {
            lock (s_Sync)
            {
                m_Settings = settings;
                m_WorkerSettings = SetupSettings(settings);
                m_SearchTier = tier ?? V2SearchTiers.Default;
                m_SearchTierLabel = tierLabel;
            }
        }

        public void CancelCurrent()
        {
            lock (s_Sync)
            {
                m_CancelGen++;
                if (m_ActiveId != 0)
                {
                    m_CancelId = m_ActiveId;
                }
                Monitor.PulseAll(s_Sync);
            }
        }

        private static SearchSettings SetupSettings(SearchSettings source)
        {
            return new SearchSettings
            {
                GroupPlays = source.GroupPlays,
                NeighbourSlots = source.NeighbourSlots,
                NoEarlyPass = source.NoEarlyPass,
                EarlyPassHand = source.EarlyPassHand,
                EarlyPassMargin = source.EarlyPassMargin,
                EarlyPassCardLead = source.EarlyPassCardLead,
                NoResign = source.NoResign,
                PassRulesAtRoot = source.PassRulesAtRoot,
                Oracle = source.Oracle,
                HandOracle = source.HandOracle,
                ListOracle = source.ListOracle,
            };
        }

        public SearchResult Search(GameController live, EPlayerId observer, ARequestAction request, List<GameAction> prefix, int seed, int iterations = 0)
        {
            SearchSettings currentSettings;
            int cancelGen;
            lock (s_Sync)
            {
                currentSettings = m_Settings;
                cancelGen = m_CancelGen;
            }
            SearchResult passWin = PassWin.Check(currentSettings, live, observer, request, prefix, m_Belief != null && m_Belief.ArmedFaceDown);
            if (passWin != null)
            {
                return passWin;
            }
            string reason;
            LiveGame game = LiveGame.Current;
            SearchResult result = null;
            if (game == null)
            {
                reason = "no live game record";
            }
            else
            {
                try
                {
                    result = Remote(game, live, observer, request, prefix, seed, iterations, out reason, cancelGen);
                }
                catch (Exception ex)
                {
                    reason = ex.GetType().Name + ": " + ex.Message;
                }
            }
            if (result != null)
            {
                return result;
            }
            if (Abort != null && Aborted)
            {
                throw new OperationCanceledException("Search yielded its worker: " + reason);
            }
            throw new InvalidOperationException("Neural search worker failed: " + reason);
        }

        private static readonly object s_Searching = new object();

        private SearchResult Remote(LiveGame game, GameController live, EPlayerId observer, ARequestAction request, List<GameAction> prefix, int seed, int iterations,
                                    out string reason, int cancelGen)
        {
            lock (s_Searching)
            {
                if (Abort == null)
                {
                    return RemoteLocked(game, live, observer, request, prefix, seed, iterations, out reason, cancelGen);
                }
                try
                {
                    return RemoteLocked(game, live, observer, request, prefix, seed, iterations, out reason, cancelGen);
                }
                finally
                {
                    AwaitYield();
                }
            }
        }

        private void AwaitYield()
        {
            List<Worker> sent = m_Yielding;
            m_Yielding = null;
            if (sent == null)
            {
                return;
            }
            Func<Worker, bool> running = worker => worker.Id == m_YieldingId && worker.Done == null && worker.Error == null && !worker.Failed;
            List<Worker> stop;
            lock (s_Sync)
            {
                stop = sent.Where(running).ToList();
            }
            foreach (Worker worker in stop)
            {
                Send(worker, new WorkerMessage { Type = WorkerMessage.Stop, Id = m_YieldingId });
            }
            Stopwatch clock = Stopwatch.StartNew();
            lock (s_Sync)
            {
                while (sent.Any(running) && clock.ElapsedMilliseconds < DoneGraceMs)
                {
                    Monitor.Wait(s_Sync, 50);
                }
            }
        }

        private SearchResult RemoteLocked(LiveGame game, GameController live, EPlayerId observer, ARequestAction request, List<GameAction> prefix, int seed, int iterations,
                                          out string reason, int cancelGen)
        {
            SearchSettings currentSettings;
            SearchSettings workerSettings;
            V2SearchTier searchTier;
            string searchTierLabel;
            lock (s_Sync)
            {
                if (m_CancelGen != cancelGen)
                {
                    reason = "search cancelled";
                    return null;
                }
                currentSettings = m_Settings;
                workerSettings = m_WorkerSettings;
                searchTier = m_SearchTier;
                searchTierLabel = m_SearchTierLabel;
            }
            Stopwatch clock = Stopwatch.StartNew();
            ERequestType type = request.GetRequestType();
            Player seat = live.PlayerManager.GetPlayer(observer);
            List<string> keys = prefix.Select(step => step.Key).ToList();
            string fingerprint = Fingerprint.Of(live, observer, request, keys, currentSettings.GroupPlays, currentSettings.NeighbourSlots);
            string hidden = Fingerprint.Hidden(live, currentSettings);
            string context = game.Id + "/" + observer;
            int id = ++s_NextId;
            lock (s_Sync)
            {
                if (m_CancelGen != cancelGen)
                {
                    reason = "search cancelled";
                    return null;
                }
                m_ActiveId = id;
            }
            try
            {
                int[] seeds = TreeSeeds(currentSettings, seed, m_Workers.Count);
                V2SearchTiers.ResolveRequest(searchTier, searchTierLabel, currentSettings.Iterations, iterations,
                    isMulligan: type == ERequestType.Mulligan, isRanked: m_Ranked, rankedMulliganScale: currentSettings.MulliganScale,
                    out int resolvedWorlds, out int resolvedIters, out double resolvedCScale, out string resolvedTierName);
                double? wireCScale = V2SearchTiers.IsStandardName(resolvedTierName) ? (double?)null : resolvedCScale;
                List<string> moves = game.MoveTexts();
                if (MoveCount != null && MoveCount < moves.Count)
                {
                    moves.RemoveRange(MoveCount.Value, moves.Count - MoveCount.Value);
                }
                Belief setupBelief = new Belief(new List<DeckSpec>()) { ArenaDeck = m_Belief != null && m_Belief.ArenaDeck };
                List<Worker> sent = new List<Worker>();
                for (int index = 0; index < m_Workers.Count; index++)
                {
                    bool cancelledBeforeConnect;
                    lock (s_Sync)
                    {
                        cancelledBeforeConnect = m_CancelId == id || m_CancelGen != cancelGen;
                    }
                    if (cancelledBeforeConnect)
                    {
                        if (sent.Count == 0)
                        {
                            reason = "search cancelled";
                            return null;
                        }
                        break;
                    }
                    Worker worker = m_Workers[index];
                    if (!Connect(worker))
                    {
                        continue;
                    }
                    bool cancelledBeforeSend = false;
                    lock (s_Sync)
                    {
                        if (m_CancelId == id || m_CancelGen != cancelGen)
                        {
                            cancelledBeforeSend = true;
                        }
                        else
                        {
                            worker.Id = id;
                            worker.Ready = worker.Progress = worker.Done = worker.Error = null;
                        }
                    }
                    if (cancelledBeforeSend)
                    {
                        if (sent.Count == 0)
                        {
                            reason = "search cancelled";
                            return null;
                        }
                        break;
                    }
                    if (worker.Game != game.Id)
                    {
                        worker.Game = game.Id;
                        worker.Contexts.Clear();
                    }
                    if (!worker.Contexts.TryGetValue(context, out WorkerSearch sender) || sender != this)
                    {
                        worker.Contexts[context] = this;
                        Send(worker, new WorkerMessage
                        {
                            Type = WorkerMessage.Setup, Context = context, Seed = game.Seed, Starting = game.Starting, P1 = game.P1, P2 = game.P2,
                            Observer = observer.ToString(), Belief = setupBelief, Parameters = workerSettings,
                        });
                    }
                    Send(worker, new WorkerMessage
                    {
                        Type = WorkerMessage.Search, Id = id, Context = context, Moves = moves, Request = type.ToString(), Prefix = keys,
                        Remembered = WorkerMessage.RememberedList(m_Remembered), SearchSeed = seeds[index],
                        Iterations = resolvedIters, Ranked = m_Ranked ? (bool?)true : null,
                        Worlds = resolvedWorlds, CScale = wireCScale, SearchTier = resolvedTierName,
                        TimeBudgetMs = MaxWaitMs, Fingerprint = fingerprint, Hidden = hidden, Draws = live.RandomGenerator.NumTimesCalledSinceCreation,
                    });
                    if (!worker.Failed)
                    {
                        sent.Add(worker);
                    }
                }
                if (Abort != null)
                {
                    m_Yielding = sent;
                    m_YieldingId = id;
                }
                if (sent.Count == 0)
                {
                    reason = "no worker connected";
                    return null;
                }
                long deadline = clock.ElapsedMilliseconds + ReadyGraceMs;
                lock (s_Sync)
                {
                    while (sent.Any(worker => worker.Ready == null && worker.Error == null && !worker.Failed) && clock.ElapsedMilliseconds < deadline && !Aborted && m_CancelId != id)
                    {
                        Monitor.Wait(s_Sync, 50);
                    }
                }
                List<Worker> active = new List<Worker>();
                foreach (Worker worker in sent)
                {
                    if (worker.Ready != null && worker.Ready.Fingerprint == fingerprint && worker.Ready.Hidden == hidden)
                    {
                        active.Add(worker);
                    }
                    else if (worker.Ready != null)
                    {
                        if (m_Reported.Add(worker.Name + "/" + game.Id))
                        {
                            m_Log(worker.Ready.Fingerprint != fingerprint
                                ? $"Search worker {worker.Name} replayed a different position after {moves.Count} moves; not used for this decision (reported once per game)" +
                                  $"\n  live:   {fingerprint}\n  worker: {worker.Ready.Fingerprint}"
                                : $"Search worker {worker.Name} replayed other hidden cards after {moves.Count} moves; not used for this decision (reported once per game)" +
                                  $"\n  live:   {hidden}\n  worker: {worker.Ready.Hidden}");
                        }
                    }
                    else if (worker.Error != null)
                    {
                        m_Log($"Search worker {worker.Name}: {worker.Error.Message}");
                    }
                    else if (!worker.Failed)
                    {
                        if (!Aborted && m_CancelId != id)
                        {
                            m_Log($"Search worker {worker.Name} did not reach the position within {ReadyGraceMs} ms");
                        }
                        Send(worker, new WorkerMessage { Type = WorkerMessage.Stop, Id = id });
                    }
                }
                if (active.Count == 0)
                {
                    reason = "no worker reached the position";
                    return null;
                }
                AwaitDone(active, id, clock);
                List<WorkerMessage> finals;
                lock (s_Sync)
                {
                    finals = active.Select(worker => worker.Done ?? worker.Progress).Where(report => report != null).ToList();
                }
                if (finals.Count == 0)
                {
                    reason = "no worker reported statistics";
                    return null;
                }
                foreach (Worker worker in active.Where(worker => worker.Error != null))
                {
                    m_Log($"Search worker {worker.Name}: {worker.Error.Message}");
                }
                return Merge(currentSettings, finals, active.Count, seat, request, keys, clock, out reason);
            }
            finally
            {
                lock (s_Sync)
                {
                    if (m_ActiveId == id)
                    {
                        m_ActiveId = 0;
                    }
                }
            }
        }

        private void AwaitDone(List<Worker> active, int id, Stopwatch clock)
        {
            bool stopSent = false;
            long stopAt = 0;
            long waitUntil = clock.ElapsedMilliseconds + MaxWaitMs;
            while (true)
            {
                bool cancelled;
                lock (s_Sync)
                {
                    if (active.All(worker => worker.Done != null || worker.Error != null || worker.Failed))
                    {
                        break;
                    }
                    cancelled = m_CancelId == id;
                    if (stopSent || (!cancelled && !Aborted))
                    {
                        Monitor.Wait(s_Sync, 50);
                    }
                    cancelled = m_CancelId == id;
                }
                long now = clock.ElapsedMilliseconds;
                if (!stopSent && (cancelled || Aborted || now >= waitUntil))
                {
                    foreach (Worker worker in active.Where(worker => worker.Done == null && !worker.Failed))
                    {
                        Send(worker, new WorkerMessage { Type = WorkerMessage.Stop, Id = id });
                    }
                    stopSent = true;
                    stopAt = now;
                }
                else if (stopSent && now - stopAt > DoneGraceMs)
                {
                    m_Yielding = null;
                    break;
                }
            }
        }

        private static List<RootStat> RankRoots(IEnumerable<IEnumerable<RootStat>> searches)
        {
            Dictionary<string, RootStat> totals = new Dictionary<string, RootStat>();
            foreach (IEnumerable<RootStat> roots in searches)
            {
                foreach (RootStat root in roots)
                {
                    if (!totals.TryGetValue(root.Key, out RootStat total))
                    {
                        total = totals[root.Key] = new RootStat { Key = root.Key };
                    }
                    total.Visits += root.Visits;
                    total.Reward += root.Reward;
                    total.RewardSquares += root.RewardSquares;
                    total.Margin += root.Margin;
                    total.MarginSquares += root.MarginSquares;
                    total.MarginCount += root.MarginCount;
                    total.PriorSum += root.PriorSum;
                    total.PriorCount += root.PriorCount;
                }
            }
            return totals.Values.OrderByDescending(stat => stat.Visits).ThenByDescending(stat => stat.Mean)
                .ThenBy(stat => stat.Key, StringComparer.Ordinal).ToList();
        }

        private SearchResult Merge(SearchSettings currentSettings, List<WorkerMessage> finals, int active, Player seat, ARequestAction request, List<string> keys, Stopwatch clock,
                                   out string reason)
        {
            List<RootStat> ranked = RankRoots(finals.Select(report => RootReport.ToStats(report.Roots)));
            List<GameAction> legal = Actions.Legal(request, seat, keys, currentSettings.GroupPlays, neighbourSlots: currentSettings.NeighbourSlots);
            Actions.RemoveEarlyPass(legal, seat, currentSettings);
            if (ranked.Count == 0)
            {
                reason = $"no simulated game reached the {request.GetRequestType()} request on any worker ({legal.Count} legal steps)";
                return null;
            }
            GameAction action = legal.Find(candidate => candidate.Key == ranked[0].Key);
            if (action == null)
            {
                reason = $"the worker's step {ranked[0].Key} is not legal in the live game";
                return null;
            }
            foreach (RootStat stat in ranked)
            {
                stat.Children = RankRoots(finals.Select(report =>
                {
                    RootReport root = report.Roots.Find(candidate => candidate.Key == stat.Key);
                    return RootReport.ToStats(root?.Children);
                }));
            }
            SearchResult result = WorkerMessage.Counts(finals);
            result.Root = ranked;
            result.Source = $"worker {finals.Count(report => report.Type == WorkerMessage.Done)}/{active}/{m_Workers.Count} {clock.ElapsedMilliseconds} ms";
            result.Action = action;
            if (action.Move == null)
            {
                result.NextRoot = ranked[0].Children;
                RootStat next = result.NextRoot.FirstOrDefault();
                List<string> taken = new List<string>(keys) { result.Action.Key };
                result.Next = next == null ? null : Actions.Legal(request, seat, taken, currentSettings.GroupPlays, neighbourSlots: currentSettings.NeighbourSlots).Find(candidate => candidate.Key == next.Key);
            }
            reason = null;
            return result;
        }

        public static void CloseAll()
        {
            lock (s_Sync)
            {
                foreach (Worker worker in s_Pool.Values)
                {
                    worker.Failed = true;
                    worker.Client?.Close();
                    worker.Client = null;
                }
                Monitor.PulseAll(s_Sync);
            }
        }

        public static int[] TreeSeeds(SearchSettings settings, int seed, int count)
        {
            if (count == 1)
            {
                return new[] { seed };
            }
            Random seeds = settings.NewRandom(seed);
            return Enumerable.Range(0, count).Select(_ => seeds.Next()).ToArray();
        }

        private bool Connect(Worker worker)
        {
            if (worker.Client != null && !worker.Failed)
            {
                return true;
            }
            TcpClient old;
            lock (s_Sync)
            {
                old = worker.Client;
                worker.Client = null;
            }
            old?.Close();
            worker.Game = null;
            worker.Contexts.Clear();
            TcpClient client = new TcpClient();
            try
            {
                IAsyncResult pending = client.BeginConnect(worker.Host, worker.Port, null, null);
                if (!pending.AsyncWaitHandle.WaitOne(ConnectTimeoutMs, false))
                {
                    client.Close();
                    LogFailure(worker, $"could not connect: no answer in {ConnectTimeoutMs} ms");
                    return false;
                }
                client.EndConnect(pending);
                client.NoDelay = true;
            }
            catch (Exception ex)
            {
                client.Close();
                LogFailure(worker, "could not connect: " + ex.Message);
                return false;
            }
            NetworkStream stream = client.GetStream();
            worker.Client = client;
            worker.FailureLogged = false;
            worker.Out = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            worker.Failed = false;
            StreamReader reader = new StreamReader(stream, Encoding.UTF8);
            Thread thread = new Thread(() => Read(worker, client, reader)) { IsBackground = true, Name = "search worker " + worker.Name };
            thread.Start();
            return true;
        }

        private void Read(Worker worker, TcpClient client, StreamReader reader)
        {
            try
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    WorkerMessage message = WorkerMessage.Parse(line);
                    lock (s_Sync)
                    {
                        if (message.Id == worker.Id && worker.Client == client)
                        {
                            switch (message.Type)
                            {
                                case WorkerMessage.Ready: worker.Ready = message; break;
                                case WorkerMessage.Progress: worker.Progress = message; break;
                                case WorkerMessage.Done: worker.Done = message; break;
                                case WorkerMessage.Error: worker.Error = message; break;
                            }
                        }
                        Monitor.PulseAll(s_Sync);
                    }
                }
            }
            catch (Exception ex)
            {
                bool current;
                lock (s_Sync)
                {
                    current = worker.Client == client;
                }
                if (current)
                {
                    LogFailure(worker, "connection lost: " + ex.Message);
                }
            }
            lock (s_Sync)
            {
                if (worker.Client == client)
                {
                    worker.Failed = true;
                }
                Monitor.PulseAll(s_Sync);
            }
        }

        private void LogFailure(Worker worker, string what)
        {
            lock (s_Sync)
            {
                if (worker.FailureLogged)
                {
                    return;
                }
                worker.FailureLogged = true;
            }
            m_Log($"Search worker {worker.Name} {what}");
        }

        private void Send(Worker worker, WorkerMessage message)
        {
            try
            {
                worker.Out.WriteLine(message.Serialize());
            }
            catch (Exception ex)
            {
                m_Log($"Search worker {worker.Name} lost: {ex.Message}");
                lock (s_Sync)
                {
                    worker.Failed = true;
                    Monitor.PulseAll(s_Sync);
                }
            }
        }
    }
}

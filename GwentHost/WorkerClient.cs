using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using GwentAI.Learn;
using GwentAI.Practice;
using GwentAI.Search;
using GwentCore;
using GwentGameplay;
using Newtonsoft.Json.Linq;
using static GwentHost.BeliefDumps;

namespace GwentHost
{
    // `--self-test worker-client` (stage D): the coordinator's side of one search worker, for the
    // identity of a managed worker and a native one on recorded positions at a fixed iteration
    // count. It connects to the worker at WORKER_CLIENT_ENDPOINT (host:port), and for each
    // position of the recorded games sends the setup and the search as WorkerSearch does (the
    // fingerprint is the managed Replica's), then prints one line a search: the position, whether
    // the engine searched it (done.native), and every root statistic, doubles as bit patterns.
    // Two workers started with and without GWENT_NATIVE_WORKER=1 must print the same lines but
    // for the native column (the job compares them with the column removed).
    // Environment: WORKER_CLIENT_GAMES, WORKER_CLIENT_POSITIONS (default 40), WORKER_CLIENT_ITERATIONS
    // (default 300), WORKER_CLIENT_ARMS (comma list of default, sp5b, practice; default
    // default), SEARCH_DUMP_ROSTER, SEARCH_DUMP_LAYERS, SEARCH_DUMP_PRIOR (as search-dump).
    // every arm has :cx on (exact copies) but "plain", default with the plain managed copy, a power check that is read and not gated; "practice" is the same as default and kept as a name; "odr" adds :odr, which the engine refuses (the managed worker takes every decision);
    // WORKER_CLIENT_BREAK=1 sends a fingerprint no replay can match.
    // WORKER_CLIENT_AT=FILE:K[,FILE:K...] searches those moves of those games in WORKER_CLIENT_GAMES (the position before
    // move K, a play or pass of the seat that made it) instead of the picked positions.
    // The probe searches what FairAgent.Respond searches: a decision with one legal step (after the early-pass rule) is taken
    // without a search, so a position whose steps are all forced prints a "position" line and no search, and one that reaches a
    // choice after forced steps carries them as the prefix (SearchedAfter).
    internal static class WorkerClient
    {
        public static int Run(string client)
        {
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            string endpoint = Env("WORKER_CLIENT_ENDPOINT");
            int count = int.Parse(Environment.GetEnvironmentVariable("WORKER_CLIENT_POSITIONS") ?? "40", CultureInfo.InvariantCulture);
            int iterations = int.Parse(Environment.GetEnvironmentVariable("WORKER_CLIENT_ITERATIONS") ?? "300", CultureInfo.InvariantCulture);
            // WORKER_CLIENT_TIME_MS: a clocked search (the clock stops it; the cap is lifted, since Practice's 50000 binds on a
            // fast position and hides the speed-up), whose iterations a decision are the speed read.
            int clockMs = int.Parse(Environment.GetEnvironmentVariable("WORKER_CLIENT_TIME_MS") ?? "0", CultureInfo.InvariantCulture);
            if (clockMs > 0)
            {
                iterations = int.MaxValue / 2;
            }
            string[] arms = (Environment.GetEnvironmentVariable("WORKER_CLIENT_ARMS") ?? "default").Split(',');
            string at = Environment.GetEnvironmentVariable("WORKER_CLIENT_AT");
            List<Position> positions = Environment.GetEnvironmentVariable("WORKER_CLIENT_BENCH") != null ? BenchPositions(shared, logger)
                : at != null ? PinnedPositions(Env("WORKER_CLIENT_GAMES"), at) : Positions(Env("WORKER_CLIENT_GAMES"), count);
            Roster roster = Roster.Load(Env("SEARCH_DUMP_ROSTER"), Env("SEARCH_DUMP_LAYERS"));
            List<DeckSpec> prior = roster.Prior(null);
            byte[] sp5b = arms.Any(arm => arm.Contains("sp5b")) ? File.ReadAllBytes(Env("SEARCH_DUMP_PRIOR")) : null;
            int colon = endpoint.LastIndexOf(':');
            using (TcpClient tcp = new TcpClient(endpoint.Substring(0, colon), int.Parse(endpoint.Substring(colon + 1), CultureInfo.InvariantCulture)))
            {
                tcp.NoDelay = true;
                StreamReader reader = new StreamReader(tcp.GetStream(), Encoding.UTF8);
                StreamWriter writer = new StreamWriter(tcp.GetStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                int id = 0, native = 0, total = 0, failed = 0;
                bool broken = Environment.GetEnvironmentVariable("WORKER_CLIENT_BREAK") == "1";
                foreach (string arm in arms)
                {
                    // One setup a game and seat and arm, as the coordinator sends it: the worker keeps
                    // the context (and its engine agent) for every search of that game.
                    HashSet<string> sent = new HashSet<string>();
                    string sentGame = null;
                    for (int i = 0; i < positions.Count; i++)
                    {
                        Position position = positions[i];
                        string game = "wc-" + arm + "-" + position.File + "/";
                        string context = game + position.Seat;
                        SearchSettings settings = SearchDumps.Settings(arm == "practice" || arm == "odr" || arm == "plain" ? "default" : arm, iterations, sp5b, shared);
                        string fingerprint;
                        long draws;
                        List<string> prefix;
                        using (Replica replica = new Replica(shared, logger, position.Seed, position.Starting, position.P1, position.P2, position.Moves.Take(position.K)))
                        {
                            ARequestAction request = replica.Reach(position.Seat, position.Type, out string error);
                            if (request == null)
                            {
                                continue;
                            }
                            if (!SearchedAfter(request, replica.Game.PlayerManager.GetPlayer(position.Seat), settings, out List<GameAction> forced))
                            {
                                Console.WriteLine($"position i={i} game={position.File} k={position.K} arm={arm}: {forced.Count} forced step(s) and no decision with a choice, not searched");
                                continue;
                            }
                            prefix = forced.Select(step => step.Key).ToList();
                            fingerprint = Fingerprint.Of(replica.Game, position.Seat, request, prefix, settings.GroupPlays, settings.NeighbourSlots);
                            draws = replica.Game.RandomGenerator.NumTimesCalledSinceCreation;
                        }
                        if (sentGame != game)
                        {
                            sent.Clear();
                            sentGame = game;
                        }
                        // Exact game copies on every arm: the managed worker plays the repaired copy the engine's copy equals
                        // (the native worker clears the setting on its own). "plain" is the one arm with the plain managed copy:
                        // a power check, read and not gated (worker_identity.sh), where the two workers differ exactly at a clone gap.
                        settings.CloneExact = arm != "plain";
                        settings.TimeBudgetMs = clockMs;
                        if (sent.Add(context))
                        {
                            Belief belief = PracticeAI.DefaultBelief(prior);
                            belief.ShuffleOpponentDeck = arm.Contains("odr");
                            writer.WriteLine(new WorkerMessage
                            {
                                Type = WorkerMessage.Setup, Context = context, Seed = position.Seed, Starting = position.Starting, P1 = position.P1, P2 = position.P2,
                                Observer = position.Seat.ToString(), Prior = prior, Belief = belief, Parameters = settings,
                            }.Serialize());
                        }
                        writer.WriteLine(new WorkerMessage
                        {
                            Type = WorkerMessage.Search, Id = ++id, Context = context, Moves = position.Moves.Take(position.K).ToList(), Request = position.Type.ToString(),
                            Prefix = prefix, Remembered = position.Remembered == null ? null : WorkerMessage.RememberedList(position.Remembered), SearchSeed = 9000 + i, Iterations = iterations, TimeBudgetMs = clockMs, Draws = draws,
                            Fingerprint = broken ? fingerprint + " broken" : fingerprint,
                        }.Serialize());
                        WorkerMessage done = null, ready = null;
                        string line, why = "no result";
                        while (done == null && (line = reader.ReadLine()) != null)
                        {
                            WorkerMessage message = WorkerMessage.Parse(line);
                            if (message.Id != id) continue;
                            if (message.Type == WorkerMessage.Ready) ready = message;
                            if (message.Type == WorkerMessage.Done) done = message;
                            if (message.Type == WorkerMessage.Error) { why = "error " + message.Message; break; }
                            if (ready != null && broken) { why = "ready only (a fingerprint no replay matches)"; break; }
                            if (ready != null && ready.Fingerprint != fingerprint) { why = "worker fingerprint differs"; break; }
                        }
                        if (done == null)
                        {
                            // Counted, and compared between the two workers (worker_identity.sh): a position
                            // that fails on both is the same failure, one that fails on one is a difference.
                            failed++;
                            Console.WriteLine($"failed i={i} arm={arm}");
                            Console.WriteLine($"detail i={i} game={position.File} k={position.K} arm={arm}: {why} | {fingerprint}");
                            continue;
                        }
                        total++;
                        native += done.Native == true ? 1 : 0;
                        Console.WriteLine($"search i={i} game={position.File} k={position.K} seat={position.Seat} {position.Type} arm={arm} native={(done.Native == true ? 1 : 0)} " +
                                          $"iterations={done.Iterations} unfinished={done.Unfinished} evaluated={done.Evaluated} updates={done.Updates} prior_calls={done.PriorCalls} roots={Roots(done.Roots)}");
                    }
                }
                Console.WriteLine($"worker-client: {total} searches, {native} native, {failed} failed");
                return total > 0 ? 0 : 1;
            }
        }

        // Whether FairAgent.Respond searches this request, and the steps it takes first. It takes a decision with fewer than two
        // legal steps, once the early-pass rule has run (Actions.RemoveEarlyPass), without a search, and searches the first
        // decision with a choice, with those steps as its prefix. The search itself has no tree node for a forced step
        // (Ismcts.Decide returns it unrecorded), so at a root with one legal step its root statistics describe the next
        // decision and match no live step ("Searched step ... is not legal in the live game", issue 35). False when the
        // forced steps end the response; `forced` holds them either way.
        private static bool SearchedAfter(ARequestAction request, Player seat, SearchSettings settings, out List<GameAction> forced)
        {
            forced = new List<GameAction>();
            while (true)
            {
                List<GameAction> legal = Actions.Legal(request, seat, forced.Select(step => step.Key).ToList(), settings.GroupPlays, neighbourSlots: settings.NeighbourSlots);
                Actions.RemoveEarlyPass(legal, seat, settings);
                if (legal.Count > 1)
                {
                    return true;
                }
                if (legal.Count == 0)
                {
                    return false;
                }
                forced.Add(legal[0]);
                if (legal[0].Move != null && (legal[0].Move.EndsResponse || !SimPlayer.IsMultiStep(request)))
                {
                    return false;
                }
            }
        }

        private static ERequestType TypeOf(GwentAI.Sim.Move move)
        {
            switch (move.Kind)
            {
                case GwentAI.Sim.EMoveKind.Play: case GwentAI.Sim.EMoveKind.Pass: return ERequestType.PlayCard;
                case GwentAI.Sim.EMoveKind.Mulligan: case GwentAI.Sim.EMoveKind.FinishMulligan: return ERequestType.Mulligan;
                case GwentAI.Sim.EMoveKind.Target: case GwentAI.Sim.EMoveKind.Untarget: return ERequestType.TargetCards;
                case GwentAI.Sim.EMoveKind.TargetRow: case GwentAI.Sim.EMoveKind.UntargetRow: return ERequestType.TargetLocations;
                default: return ERequestType.Choice;
            }
        }

        private static string Roots(List<RootReport> roots)
        {
            return string.Join(";", (roots ?? new List<RootReport>()).OrderBy(root => root.Key, StringComparer.Ordinal).Select(root =>
                $"{root.Key},{root.Visits},{B(root.Reward)},{B(root.Squares)},{B(root.Margin)},{B(root.MarginSquares)},{root.MarginCount},{B(root.PriorSum)},{root.PriorCount}" +
                (root.Children == null ? "" : "[" + Roots(root.Children) + "]")).ToArray());
        }

        private static string B(double x)
        {
            return BitConverter.DoubleToInt64Bits(x).ToString("x16", CultureInfo.InvariantCulture);
        }

        // WORKER_CLIENT_BENCH (a bench directory with spec.json and traces/*.moves) and WORKER_CLIENT_BENCH_GAMES
        // (comma-separated game indexes): every decision of those self-play games, the games whose workers
        // searched differently in stage D's gate 2.
        private static List<Position> BenchPositions(GameSharedData shared, RedLogger.IRedLogger logger)
        {
            string directory = Environment.GetEnvironmentVariable("WORKER_CLIENT_BENCH");
            JObject bench = JObject.Parse(File.ReadAllText(Path.Combine(directory, "spec.json")));
            List<Position> positions = new List<Position>();
            foreach (string index in Env("WORKER_CLIENT_BENCH_GAMES").Split(','))
            {
                JObject match = bench["matches"].Cast<JObject>().First(candidate => ((string)candidate["id"]).EndsWith("-" + int.Parse(index, CultureInfo.InvariantCulture).ToString("D5", CultureInfo.InvariantCulture)));
                string id = (string)match["id"];
                List<string> moves = File.ReadAllLines(Path.Combine(Path.Combine(directory, "traces"), id + ".moves")).Where(line => line.Trim().Length > 0).ToList();
                DeckSpec p1 = match["p1"]["deck"].ToObject<DeckSpec>(), p2 = match["p2"]["deck"].ToObject<DeckSpec>();
                Dictionary<ushort, int>[] seen = { new Dictionary<ushort, int>(), new Dictionary<ushort, int>() };
                for (int k = 0; k < moves.Count; k++)
                {
                    GwentAI.Sim.Move move = GwentAI.Sim.Move.Parse(moves[k]);
                    // The seat remembers at every decision of its own, as FairAgent does (Belief.Remember at the start of
                    // Respond), whatever the request: so the replica at each of its moves is read, not only the plays.
                    using (Replica replica = new Replica(shared, logger, (int)match["seed"], (string)match["starting"], p1, p2, moves.Take(k)))
                    {
                        if (replica.Reach(move.Player, ERequestType.PlayCard, out string error) == null && replica.Reach(move.Player, TypeOf(move), out error) == null)
                        {
                            continue;
                        }
                        Belief.Remember(replica.Game, move.Player, seen[move.Player.ToIndex()]);
                    }
                    if (move.Kind != GwentAI.Sim.EMoveKind.Play && move.Kind != GwentAI.Sim.EMoveKind.Pass)
                    {
                        continue;
                    }
                    positions.Add(new Position
                    {
                        File = id + ".json", Seed = (int)match["seed"], Starting = (string)match["starting"], P1 = p1, P2 = p2, Moves = moves, K = k, Seat = move.Player,
                        Type = ERequestType.PlayCard, Remembered = new Dictionary<ushort, int>(seen[move.Player.ToIndex()]),
                    });
                }
            }
            return positions;
        }

        private sealed class Position
        {
            public string File, Starting;
            public int Seed, K;
            public DeckSpec P1, P2;
            public List<string> Moves;
            public EPlayerId Seat;
            public ERequestType Type;
            // What the seat remembered of the opponent's cards by then (Belief.Remember at each of its decisions up to this one).
            public Dictionary<ushort, int> Remembered;
        }

        // BeliefDumps.Select's picks, with the decks in deal order.
        private static List<Position> Positions(string directories, int count)
        {
            List<Position> all = new List<Position>();
            int g = 0;
            foreach (string path in directories.Split(':').SelectMany(directory => Directory.GetFiles(directory, "*.json").Where(file => !file.EndsWith(".transcript.json") && Path.GetFileName(file) != "session.json").OrderBy(file => file, StringComparer.Ordinal)))
            {
                JObject game = JObject.Parse(File.ReadAllText(path));
                List<string> moves = game["moves"].Select(move => (string)move["move"]).ToList();
                DeckSpec p1 = Deck((JObject)game["p1_deck"]), p2 = Deck((JObject)game["p2_deck"]);
                List<int> acts = Enumerable.Range(0, moves.Count).Where(k => { string[] w = moves[k].Split(' '); return w.Length >= 2 && (w[1] == "play" || w[1] == "pass"); }).ToList();
                Xor xor = new Xor((ulong)(g + 1));
                if (acts.Count >= 4)
                {
                    int half = acts.Count / 2;
                    foreach (int k in new[] { acts[xor.Next(half)], acts[half + xor.Next(acts.Count - half)] })
                    {
                        all.Add(Make(path, game, moves, p1, p2, k, moves[k].StartsWith("P1") ? EPlayerId.P1 : EPlayerId.P2, ERequestType.PlayCard));
                    }
                }
                if (g % 5 == 0)
                {
                    all.Add(Make(path, game, moves, p1, p2, 0, g % 2 == 0 ? EPlayerId.P1 : EPlayerId.P2, ERequestType.Mulligan));
                }
                g++;
            }
            List<Position> picked = new List<Position>();
            for (int i = 0; i < count && all.Count > 0; i++)
            {
                picked.Add(all[(int)((long)i * all.Count / count)]);
            }
            return picked.Distinct().ToList();
        }

        // WORKER_CLIENT_AT: the named moves of the named games, the position before each.
        private static List<Position> PinnedPositions(string directories, string at)
        {
            List<Position> pinned = new List<Position>();
            foreach (string pin in at.Split(','))
            {
                string name = pin.Substring(0, pin.LastIndexOf(':'));
                int k = int.Parse(pin.Substring(pin.LastIndexOf(':') + 1), CultureInfo.InvariantCulture);
                string path = directories.Split(':').Select(directory => Path.Combine(directory, name)).First(File.Exists);
                JObject game = JObject.Parse(File.ReadAllText(path));
                List<string> moves = game["moves"].Select(move => (string)move["move"]).ToList();
                pinned.Add(Make(path, game, moves, Deck((JObject)game["p1_deck"]), Deck((JObject)game["p2_deck"]), k, moves[k].StartsWith("P1") ? EPlayerId.P1 : EPlayerId.P2, ERequestType.PlayCard));
            }
            return pinned;
        }

        private static Position Make(string path, JObject game, List<string> moves, DeckSpec p1, DeckSpec p2, int k, EPlayerId seat, ERequestType type)
        {
            return new Position { File = Path.GetFileName(path), Seed = (int)game["seed"], Starting = (string)game["starting"], P1 = p1, P2 = p2, Moves = moves, K = k, Seat = seat, Type = type };
        }

        private static DeckSpec Deck(JObject deck)
        {
            return new DeckSpec
            {
                Name = (string)deck["name"], Faction = (string)deck["faction"], Leader = new CardRef { Id = (int)deck["leader"] },
                Cards = deck["cards"].Select(id => new CardRef { Id = (int)id, Count = 1 }).ToList(),
            };
        }
    }
}

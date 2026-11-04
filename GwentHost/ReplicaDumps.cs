using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using GwentAI.Native;
using GwentAI.Learn;
using GwentAI.Practice;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using Newtonsoft.Json.Linq;
using static GwentHost.BeliefDumps;

namespace GwentHost
{
    // `--self-test native-replica` (stage D gate 1, the search design):
    // at every decision of every recorded game, the position the managed Replica reaches and the
    // position NativeReplica reaches have the same fingerprint (the text a search worker's Ready
    // message carries) and the same count of random draws. A decision is the point before move
    // k: the seat of move k, the request type it answers, the first k moves replayed.
    // Environment: NATIVE_REPLICA_GAMES (':'-separated games directories), NATIVE_REPLICA_MAX
    // (games to check, default all), NATIVE_REPLICA_FIRST (index of the first game, default 0).
    // Prints the decisions checked and the mismatches; exit 1 on any mismatch or error.
    internal static class ReplicaDumps
    {
        public static int Run(string client)
        {
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            // NATIVE_REPLICA_BENCH: a bench directory (spec.json and traces/*.moves) in place of recorded
            // Practice games: the self-play games whose workers search natively (stage D gate 2).
            string benchDirectory = Environment.GetEnvironmentVariable("NATIVE_REPLICA_BENCH");
            List<string> files = benchDirectory != null
                ? Directory.GetFiles(Path.Combine(benchDirectory, "traces"), "*.moves").OrderBy(path => path, StringComparer.Ordinal).ToList()
                : GameFiles(Env("NATIVE_REPLICA_GAMES"));
            JObject bench = benchDirectory != null ? JObject.Parse(File.ReadAllText(Path.Combine(benchDirectory, "spec.json"))) : null;
            int first = int.Parse(Environment.GetEnvironmentVariable("NATIVE_REPLICA_FIRST") ?? "0", CultureInfo.InvariantCulture);
            int max = int.Parse(Environment.GetEnvironmentVariable("NATIVE_REPLICA_MAX") ?? "1000000", CultureInfo.InvariantCulture);
            int games = 0, checkedDecisions = 0, mismatches = 0, bothFailed = 0, skipped = 0;
            foreach (string file in files.Skip(first).Take(max))
            {
                List<string> moves;
                int seed;
                string starting;
                DeckSpec p1, p2;
                try
                {
                    if (bench != null)
                    {
                        JObject match = bench["matches"].Cast<JObject>().First(candidate => (string)candidate["id"] + ".moves" == Path.GetFileName(file).Substring(Path.GetFileName(file).IndexOf("id-", StringComparison.Ordinal)));
                        moves = File.ReadAllLines(file).Where(line => line.Trim().Length > 0).ToList();
                        seed = (int)match["seed"];
                        starting = (string)match["starting"];
                        p1 = match["p1"]["deck"].ToObject<DeckSpec>();
                        p2 = match["p2"]["deck"].ToObject<DeckSpec>();
                    }
                    else
                    {
                        JObject game = JObject.Parse(File.ReadAllText(file));
                        moves = game["moves"].Select(move => (string)move["move"]).ToList();
                        seed = (int)game["seed"];
                        starting = (string)game["starting"];
                        p1 = Deck((JObject)game["p1_deck"]);
                        p2 = Deck((JObject)game["p2_deck"]);
                    }
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"skipped {Path.GetFileName(file)}: {exception.GetType().Name}: {exception.Message}");
                    skipped++;
                    continue;
                }
                games++;
                for (int k = 0; k < moves.Count; k++)
                {
                    Move move = Move.Parse(moves[k]);
                    ERequestType type = TypeOf(moves, k);
                    string managed = ManagedFingerprint(shared, logger, seed, starting, p1, p2, moves.Take(k), move.Player, type, out string managedError, out uint managedRng);
                    string native = NativeFingerprintOf(seed, starting, p1, p2, moves.Take(k), move.Player, type, out string nativeError, out uint nativeRng);
                    checkedDecisions++;
                    if (managed == null && native == null)
                    {
                        bothFailed++;
                        continue;
                    }
                    if (managed != native || managedRng != nativeRng)
                    {
                        mismatches++;
                        Console.WriteLine($"MISMATCH {Path.GetFileName(file)} move {k} ({moves[k]}) {move.Player} {type}" +
                            (managed == null || native == null ? $"\n  managed: {managed ?? "none: " + managedError}\n  native:  {native ?? "none: " + nativeError}"
                                : $"\n  first difference: {FirstDifference(managed, native)}") + $"\n  rng managed {managedRng} native {nativeRng}");
                    }
                }
                Console.WriteLine($"{Path.GetFileName(file)}: {moves.Count} decisions");
            }
            Console.WriteLine($"native-replica: {games} games, {checkedDecisions} decisions checked, {mismatches} mismatches, {bothFailed} unreachable on both sides, {skipped} records skipped");
            return mismatches == 0 && games > 0 ? 0 : 1;
        }

        // `--self-test native-stale-step` (the :nb stale stamp, 2026-11-01): a step listed with the
        // neighbour slots (SearchSettings.NeighbourSlots) applies as itself after its list stopped
        // being the state's last one. The economy tie-break lists the root again after the search
        // chose its play (EconomyTieBreak.Native.cs), so the play's stamp is stale when the seat applies
        // it (FairAgent.Apply) and NState.Apply finds it again by its key; in a list without the slots a
        // slot beside a unit was missing ("Step ... is not legal", identity arm :nb of rh2, game 4). At the
        // first play of each recorded game where :nb lists a slot the row ends do not, the same [card,
        // play] is applied on two copies, once with the play's list the last one (by index) and once after
        // a new list of the root (by key); the boards after the play must be equal (NativeDigest).
        // Environment: NATIVE_REPLICA_GAMES (':'-separated games directories), NATIVE_STALE_POSITIONS
        // (positions to check, default 5). Exit 1 on a throw, a difference or no such position.
        public static int StaleStep(string client)
        {
            Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            int wanted = int.Parse(Environment.GetEnvironmentVariable("NATIVE_STALE_POSITIONS") ?? "5", CultureInfo.InvariantCulture);
            GwentAI.Search.FairAgent agent = new GwentAI.Search.FairAgent(new GwentAI.Search.SearchSettings { NeighbourSlots = true }, null, false, new NoSearch());
            int found = 0, failed = 0;
            foreach (string file in GameFiles(Env("NATIVE_REPLICA_GAMES")))
            {
                JObject game = JObject.Parse(File.ReadAllText(file));
                List<string> moves = game["moves"].Select(move => (string)move["move"]).ToList();
                int seed = (int)game["seed"];
                string starting = (string)game["starting"];
                DeckSpec p1 = Deck((JObject)game["p1_deck"]), p2 = Deck((JObject)game["p2_deck"]);
                for (int k = 0; k < moves.Count && found < wanted; k++)
                {
                    if (TypeOf(moves, k) != ERequestType.PlayCard)
                    {
                        continue;
                    }
                    EPlayerId seat = Move.Parse(moves[k]).Player;
                    using (NativeReplica replica = new NativeReplica(seed, starting, p1, p2, moves.Take(k)))
                    {
                        NRequest? reached = replica.Reach(seat, ERequestType.PlayCard, out string unreached);
                        if (reached == null || !NeighbourPlay(replica.State, reached.Value, out string card, out string play))
                        {
                            continue;
                        }
                        found++;
                        string byIndex = AppliedBoard(replica.State, reached.Value, agent, card, play, relist: false);
                        string byKey = AppliedBoard(replica.State, reached.Value, agent, card, play, relist: true);
                        bool same = byIndex == byKey;
                        failed += same ? 0 : 1;
                        Console.WriteLine($"{(same ? "ok" : "FAILED")} {Path.GetFileName(file)} move {k} {seat}: {card} > {play}" +
                                          (same ? "" : $"\n  by index: {Head(byIndex)}\n  by key:   {Head(byKey)}"));
                    }
                    // One position a game, so the positions span games and decks.
                    break;
                }
                if (found >= wanted)
                {
                    break;
                }
            }
            Console.WriteLine($"native-stale-step: {found} positions, {failed} failed");
            return found > 0 && failed == 0 ? 0 : 1;
        }

        // The first grouped play at the request whose slot only the neighbour slots list.
        private static bool NeighbourPlay(NState state, NRequest request, out string card, out string play)
        {
            foreach (GwentAI.Search.GameAction step in state.Legal(request, new List<string>(), true, neighbourSlots: true))
            {
                if (step.Move != null)
                {
                    continue;
                }
                List<string> taken = new List<string> { step.Key };
                HashSet<string> rowEnds = new HashSet<string>(state.Legal(request, taken, true).Select(slot => slot.Key));
                GwentAI.Search.GameAction beside = state.Legal(request, taken, true, neighbourSlots: true).Find(slot => slot.Move != null && !rowEnds.Contains(slot.Key));
                if (beside != null)
                {
                    card = step.Key;
                    play = beside.Key;
                    return true;
                }
            }
            card = play = null;
            return false;
        }

        // The board of a copy of the state once the seat has applied [card, play] (FairAgent.Apply) and
        // the play has resolved; relist: the root listed once more in between, as the economy tie-break
        // does. A throw is the board's text, so it differs from the other copy's.
        private static string AppliedBoard(NState state, NRequest request, GwentAI.Search.FairAgent agent, string card, string play, bool relist)
        {
            using (NState copy = NState.Clone(state, null))
            {
                try
                {
                    GwentAI.Search.GameAction cardStep = copy.Legal(request, new List<string>(), true, neighbourSlots: true).Find(step => step.Key == card);
                    GwentAI.Search.GameAction playStep = copy.Legal(request, new List<string> { card }, true, neighbourSlots: true).Find(step => step.Key == play);
                    if (relist)
                    {
                        copy.Legal(request, new List<string>(), true, neighbourSlots: true);
                    }
                    agent.Apply(copy, request, new List<GwentAI.Search.GameAction> { cardStep, playStep });
                    for (int update = 0; update < 50; update++)
                    {
                        int kind = copy.Run(1);
                        while (kind == NativeEngine.Delivered)
                        {
                            kind = copy.Run(1);
                        }
                        if (kind == NativeEngine.Ended || copy.Header.QueuedActions == 0)
                        {
                            break;
                        }
                    }
                    return NativeDigest(copy) + "\nrng " + copy.Header.RngCalls;
                }
                catch (Exception exception)
                {
                    return "threw " + exception.GetType().Name + ": " + exception.Message;
                }
            }
        }

        private static string Head(string text)
        {
            return text.Split('\n')[0];
        }

        // FairAgent's search in a self-test that only applies steps: never asked.
        private sealed class NoSearch : GwentAI.Search.ISearch
        {
            public IDictionary<ushort, int> Remembered { get; set; }

            public GwentAI.Search.SearchResult Search(GameController live, EPlayerId observer, ARequestAction request, List<GwentAI.Search.GameAction> prefix, int seed,
                                                      int iterations = 0)
            {
                throw new InvalidOperationException("native-stale-step searches nothing");
            }
        }

        // `--self-test native-lifetime` (needs GWENT_NATIVE=1 and GWENT_NATIVE_SEARCH=1, the roster
        // variables of search-dump): a search made for the native worker holds one engine agent,
        // Dispose frees it (a second free of its handle is an error), and an Ismcts not disposed
        // still holds it (the control: the same free succeeds). Also: a search with a play-out policy (the
        // vela-fold arm, which reads sp7a.pnet beside SEARCH_DUMP_PRIOR) is refused by NativeWorkerRefusal and
        // makes no agent (NativeRefusal.WorkerPolicy: no worker gate covers the policy yet).
        public static int Lifetime(string client)
        {
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            Roster roster = Roster.Load(Env("SEARCH_DUMP_ROSTER"), Env("SEARCH_DUMP_LAYERS"));
            List<DeckSpec> prior = roster.Prior(null);
            GwentAI.Search.Ismcts disposed = new GwentAI.Search.Ismcts(SearchDumps.Settings("default", 10, null, shared), PracticeAI.DefaultBelief(prior));
            GwentAI.Search.Ismcts kept = new GwentAI.Search.Ismcts(SearchDumps.Settings("default", 10, null, shared), PracticeAI.DefaultBelief(prior));
            string refused = disposed.NativeWorkerRefusal() ?? kept.NativeWorkerRefusal();
            if (refused != null)
            {
                Console.WriteLine("native-lifetime: the search is refused: " + refused);
                return 1;
            }
            uint first = disposed.AgentHandle, second = kept.AgentHandle;
            disposed.Dispose();
            IntPtr eng = NativeEngine.Eng;
            int again = NativeEngine.search_agent_free(eng, first);
            int control = NativeEngine.search_agent_free(eng, second);
            Console.WriteLine($"native-lifetime: agents {first} and {second}; free after Dispose {again} (an error), free of the undisposed {control} (0)");
            GwentAI.Search.Ismcts withPolicy = new GwentAI.Search.Ismcts(SearchDumps.Settings("vela-fold", 10, null, shared), PracticeAI.DefaultBelief(prior));
            string policyRefusal = withPolicy.NativeWorkerRefusal();
            Console.WriteLine($"native-lifetime: a play-out policy on the worker: {policyRefusal ?? "NOT refused"}; agent {(withPolicy.AgentHandle == uint.MaxValue ? "none" : withPolicy.AgentHandle.ToString())}");
            bool good = again < 0 && control == 0 && disposed.AgentHandle == uint.MaxValue &&
                        policyRefusal != null && policyRefusal.Contains("play-out policy") && withPolicy.AgentHandle == uint.MaxValue;
            Console.WriteLine(good ? "native-lifetime: ok" : "native-lifetime: FAILED");
            return good ? 0 : 1;
        }

        // `--self-test native-bits`: the refusals of the native search against Practice's deployed
        // form ismcts:1000:rh7:pisp5b:ps6.7:cx:odr with the overlay :t6:w6:ms20000, built from
        // PracticeAI.DefaultSettings as the bench builds a bare spec, as the search worker would see
        // it (WorkerSettings). Prints each of the 14 gap bits, :cx, the numbers st_search rejects
        // and the checkpoint and root-restriction state. Exit 0 always: it reports.
        public static int Bits(string client)
        {
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            byte[] sp5b = File.ReadAllBytes(Env("SEARCH_DUMP_PRIOR"));
            foreach (bool odr in new[] { false, true })
            {
                GwentAI.Search.SearchSettings sent = SearchDumps.Settings("sp5b", 1000, sp5b, shared);
                sent.CloneExact = true;
                sent.Trees = 6;
                sent.TimeBudgetMs = 20000;
                GwentAI.Search.SearchSettings worker = SearchWorker.WorkerSettings(sent, 1000, 20000);
                GwentAI.Search.Belief belief = PracticeAI.DefaultBelief(new List<DeckSpec>());
                belief.ShuffleOpponentDeck = odr;
                NativeGap gaps = GwentAI.Search.NativeRefusal.SearchGaps(worker.Oracle, worker.HandOracle, worker.ListOracle, worker.Worlds, worker.MastEpsilon >= 0,
                    worker.OpponentPolicy != null, worker.ClassBPolicy != null, worker.Cutoff > 0 || worker.Mid != null || worker.MidNet != null,
                    false, worker.SearchRandom, belief.ArenaDeck || belief.ArenaDraftModel);
                Console.WriteLine($"native-bits: form ismcts:1000:rh7:pisp5b:ps6.7:cx{(odr ? ":odr" : "")}:t6:w6:ms20000");
                Console.WriteLine($"  gap bits set: {(gaps == NativeGap.None ? "none" : GwentAI.Search.NativeRefusal.Describe(gaps) + " (" + (int)gaps + ")")}");
                Console.WriteLine($"  exact game copies (:cx): {GwentAI.Search.NativeRefusal.CloneExact(worker.CloneExact, null) ?? "not set"} (the native worker clears it on its own copy)");
                Console.WriteLine($"  numbers st_search rejects: {GwentAI.Search.NativeRefusal.SearchNumbers(worker.PriorTemperature, worker.PriorSamples) ?? "none"}");
                Console.WriteLine($"  work-budget checkpoints: {(worker.WorkBudgetMs > 0 ? "yes (refused)" : "no (a clocked search)")}; second look: {(worker.SecondLookGap >= 0 ? "on (root restriction, refused)" : "off")}; worker trees {worker.Trees}, extend {worker.Extend}");
            }
            return 0;
        }

        // The request type the move at k answers (a finish move ends the targeting the last
        // target move started).
        private static ERequestType TypeOf(List<string> moves, int k)
        {
            Move move = Move.Parse(moves[k]);
            switch (move.Kind)
            {
                case EMoveKind.Play: case EMoveKind.Pass: return ERequestType.PlayCard;
                case EMoveKind.Mulligan: case EMoveKind.FinishMulligan: return ERequestType.Mulligan;
                case EMoveKind.Target: case EMoveKind.Untarget: return ERequestType.TargetCards;
                case EMoveKind.TargetRow: case EMoveKind.UntargetRow: return ERequestType.TargetLocations;
                case EMoveKind.FinishTargets:
                    for (int i = k - 1; i >= 0; i--)
                    {
                        Move before = Move.Parse(moves[i]);
                        if (before.Kind == EMoveKind.TargetRow || before.Kind == EMoveKind.UntargetRow) return ERequestType.TargetLocations;
                        if (before.Kind == EMoveKind.Target || before.Kind == EMoveKind.Untarget) return ERequestType.TargetCards;
                    }
                    return ERequestType.TargetCards;
                default: return ERequestType.Choice;
            }
        }

        private static string ManagedFingerprint(GameSharedData shared, RedLogger.IRedLogger logger, int seed, string starting, DeckSpec p1, DeckSpec p2,
                                                 IEnumerable<string> moves, EPlayerId seat, ERequestType type, out string error, out uint rng)
        {
            rng = 0;
            try
            {
                using (Replica replica = new Replica(shared, logger, seed, starting, p1, p2, moves))
                {
                    ARequestAction request = replica.Reach(seat, type, out error);
                    if (request == null)
                    {
                        return null;
                    }
                    rng = (uint)replica.Game.RandomGenerator.NumTimesCalledSinceCreation;
                    return Fingerprint.Of(replica.Game, seat, request, new List<string>(), true) + "\n" + ManagedDigest(replica.Game);
                }
            }
            catch (Exception exception)
            {
                error = exception.GetType().Name + ": " + exception.Message;
                return null;
            }
        }

        private static string NativeFingerprintOf(int seed, string starting, DeckSpec p1, DeckSpec p2, IEnumerable<string> moves, EPlayerId seat,
                                                  ERequestType type, out string error, out uint rng)
        {
            rng = 0;
            try
            {
                using (NativeReplica replica = new NativeReplica(seed, starting, p1, p2, moves))
                {
                    NRequest? request = replica.Reach(seat, type, out error);
                    if (request == null)
                    {
                        return null;
                    }
                    rng = replica.State.Header.RngCalls;
                    return NativeFingerprint.Of(replica.State, seat, request.Value, new List<string>(), true) + "\n" + NativeDigest(replica.State);
                }
            }
            catch (Exception exception)
            {
                error = exception.GetType().Name + ": " + exception.Message;
                return null;
            }
        }

        private static readonly ELocation[] Zones =
        {
            ELocation.Leader, ELocation.Hand, ELocation.Melee, ELocation.Ranged, ELocation.Siege, ELocation.Graveyard, ELocation.Deck, ELocation.Void,
        };

        // Every zone of both sides, each card in list order with what decides its play: id, template,
        // power, armor. The fingerprint shows counts and scores; two boards with the same counts and
        // scores but another card, another order or another power differ here (stage D gate 2).
        private static string ManagedDigest(GameController game)
        {
            List<string> lines = new List<string>();
            foreach (EPlayerId side in new[] { EPlayerId.P1, EPlayerId.P2 })
            {
                foreach (ELocation zone in Zones)
                {
                    lines.Add($"{side} {zone}: " + string.Join(" ", game.CardManager.BoardManager.GetLocation(side, zone).Cards
                        .Select(card => $"{card.Id}/{card.Template.Id}/{card.Power}/{card.Armor}/v{(card.IsVisibleTo(EPlayerId.P1) ? 1 : 0)}{(card.IsVisibleTo(EPlayerId.P2) ? 1 : 0)}/{(card.IsInExecutionStack ? "s" : "")}{(card.IsWaitingToDie ? "d" : "")}").ToArray()));
                }
            }
            return string.Join("\n", lines.ToArray());
        }

        private static string NativeDigest(NState state)
        {
            NView view = state.View(EPlayerId.P1), view2 = state.View(EPlayerId.P2);
            List<string> lines = new List<string>();
            foreach (EPlayerId side in new[] { EPlayerId.P1, EPlayerId.P2 })
            {
                foreach (ELocation zone in Zones)
                {
                    lines.Add($"{side} {zone}: " + string.Join(" ", state.Zone(side, zone)
                        .Select(id =>
                        {
                            GwCard card = view.Card(id);
                            return $"{card.Id}/{card.TemplateId}/{card.Power}/{card.Armor}/v{(view.Visible(card) ? 1 : 0)}{(view2.Visible(view2.Card(id)) ? 1 : 0)}/" +
                                   $"{((card.Flags & NativeEngine.InExecutionStack) != 0 ? "s" : "")}{((card.Flags & NativeEngine.WaitingToDie) != 0 ? "d" : "")}";
                        }).ToArray()));
                }
            }
            return string.Join("\n", lines.ToArray());
        }

        private static string FirstDifference(string a, string b)
        {
            string[] x = a.Split('\n'), y = b.Split('\n');
            for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
            {
                string left = i < x.Length ? x[i] : "<none>", right = i < y.Length ? y[i] : "<none>";
                if (left != right)
                {
                    return $"managed {left}\n    native  {right}";
                }
            }
            return null;
        }

        // The deck as the game dealt it: one entry a card, in order (LiveGame.Deck).
        private static DeckSpec Deck(JObject deck)
        {
            return new DeckSpec
            {
                Name = (string)deck["name"], Faction = (string)deck["faction"], Leader = new CardRef { Id = (int)deck["leader"] },
                Cards = deck["cards"].Select(id => new CardRef { Id = (int)id, Count = 1 }).ToList(),
            };
        }

        private static List<string> GameFiles(string list)
        {
            List<string> all = new List<string>();
            foreach (string directory in list.Split(':'))
            {
                List<string> found = Directory.GetFiles(directory, "*.json").Where(path => !path.EndsWith(".transcript.json") && Path.GetFileName(path) != "session.json").ToList();
                found.Sort(StringComparer.Ordinal);
                all.AddRange(found);
            }
            return all;
        }
    }
}

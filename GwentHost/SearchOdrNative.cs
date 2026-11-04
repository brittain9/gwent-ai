using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GwentAI.Learn;
using GwentAI.Native;
using GwentAI.Practice;
using GwentAI.Search;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using Newtonsoft.Json.Linq;
using static GwentHost.BeliefDumps;

namespace GwentHost
{
    // `--self-test search-odr-native`: the managed tree on the native engine (GWENT_NATIVE=1, Belief.Native.cs and
    // the reorder of the opponent's deck in it) against the managed search, on the positions of a search-dump golden
    // (engine/fixtures/search-odr/golden.jsonl, the arms with :odr).
    //
    // Each position is rebuilt as a native state by replaying the record's moves (the native twin of Replica.Reach,
    // as engine/tests/c_common/replica.rs does for the Rust tests), then searched at the golden's seed and iteration
    // count with the golden's settings. The line's tail (the generator's state, the counters and every root child's
    // statistics, to the bit) must equal the golden's. With GWENT_NATIVE_SEARCH=1 the same run checks the native tree
    // instead; with "check" both.
    // The test replays any search-dump golden, not only the :odr one: the fold golden (engine/fixtures/search-fold,
    // the play-out policy through the managed tree on the native engine, Rollout.Native.cs) runs with SEARCH_ODR_ALL=1,
    // since its positions remember hidden cards by the dump's default rule (the arms find xi0 and sp7a next to
    // SEARCH_DUMP_PRIOR).
    // Environment: the dump's (SEARCH_DUMP_GAMES, SEARCH_DUMP_ROSTER, SEARCH_DUMP_LAYERS, SEARCH_DUMP_PRIOR) and
    //   SEARCH_ODR_GOLDEN   the golden to replay
    //   SEARCH_ODR_ALL      1: every search of the golden; default: those with a remembered card in the opponent's deck
    //   SEARCH_ODR_FLAG_OFF 1: run the arms without :odr (a control: the searches where :odr acts must then differ)
    //   SEARCH_ODR_NB_OFF   1: run the arms without :nb (a control: the searches at a position where :nb adds a step, the
    //                       golden's nb_acts, must then differ)
    //   SEARCH_ODR_LIMIT    at most this many searches
    internal static class SearchOdrNative
    {
        private const string Tail = ",\"pass_win\":";

        public static int Run(string client)
        {
            if (!NativeEngine.On)
            {
                Console.WriteLine($"search-odr-native needs {NativeEngine.Variable}=1");
                return 2;
            }
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            SearchPatches.Install(harmony);
            bool all = Environment.GetEnvironmentVariable("SEARCH_ODR_ALL") == "1";
            bool flagOff = Environment.GetEnvironmentVariable("SEARCH_ODR_FLAG_OFF") == "1" || Environment.GetEnvironmentVariable("SEARCH_ODR_NB_OFF") == "1";
            bool nbOff = Environment.GetEnvironmentVariable("SEARCH_ODR_NB_OFF") == "1";
            int limit = int.Parse(Environment.GetEnvironmentVariable("SEARCH_ODR_LIMIT") ?? "1000000");
            List<DeckSpec> prior = Roster.Load(Env("SEARCH_DUMP_ROSTER"), Env("SEARCH_DUMP_LAYERS")).Prior(null);
            byte[] sp5b = File.ReadAllBytes(Env("SEARCH_DUMP_PRIOR"));
            int equal = 0, differ = 0, unreachable = 0;
            List<string> differing = new List<string>();
            List<string> equalActive = new List<string>();
            foreach (string line in File.ReadAllLines(Env("SEARCH_ODR_GOLDEN")))
            {
                JObject golden = JObject.Parse(line);
                if ((int)golden["pass_win"] != 0 || (!all && (int)golden["recalled_in_deck"] == 0) || equal + differ >= limit)
                {
                    continue;
                }
                if (((string)golden["arm"]).Contains("cx"))
                {
                    // :cx stays refused under GWENT_NATIVE=1 (NativeRefusal.CloneExact); its golden arm equals the one without it.
                    continue;
                }
                string label = $"{golden["i"]} {golden["arm"]} {golden["iterations"]} {golden["type"]}";
                PositionSpec spec = Find(golden);
                if (spec == null)
                {
                    Console.WriteLine($"search {label}: the record is missing");
                    unreachable++;
                    continue;
                }
                string error;
                using (NState state = Reach(spec, out NRequest request, out error))
                {
                    if (state == null)
                    {
                        Console.WriteLine($"search {label}: {error}");
                        unreachable++;
                        continue;
                    }
                    string arm = (string)golden["arm"];
                    SearchSettings settings = SearchDumps.Settings(arm, (int)golden["iterations"], sp5b, shared);
                    Belief belief = SearchDumps.BeliefOf(arm, prior);
                    if (Environment.GetEnvironmentVariable("SEARCH_ODR_FLAG_OFF") == "1")
                    {
                        belief.ShuffleOpponentDeck = false;
                    }
                    if (nbOff)
                    {
                        settings.NeighbourSlots = false;
                    }
                    Dictionary<ushort, int> remembered = golden["remembered"].Type == JTokenType.Null ? null
                        : golden["remembered"].ToDictionary(pair => (ushort)(int)pair[0], pair => (int)pair[1]);
                    Ismcts search = new Ismcts(settings, belief) { Remembered = remembered };
                    SearchResult result = search.Search(state, spec.Seat, request, new List<GameAction>(), (int)golden["seed"]);
                    string got = SearchDumps.Tail(search, result);
                    string want = line.Substring(line.IndexOf(Tail, StringComparison.Ordinal));
                    want = want.Substring(0, want.Length - 1);
                    bool active = nbOff ? (golden["nb_acts"] != null && (int)golden["nb_acts"] > 0) : (int)golden["recalled_in_deck"] > 0;
                    if (got == want)
                    {
                        equal++;
                        if (active)
                        {
                            equalActive.Add(label);
                        }
                    }
                    else
                    {
                        differ++;
                        differing.Add(label + (active ? " (active)" : ""));
                        Console.WriteLine($"search {label}: differs at {FirstDifference(want, got)}");
                    }
                }
            }
            Console.WriteLine($"search-odr-native: {equal} equal, {differ} differ, {unreachable} unreachable" + (flagOff ? " (flag off: a control)" : ""));
            if (flagOff)
            {
                // The control: with :odr off, the searches where it acts must differ and none may be equal.
                Console.WriteLine($"flag-off control: {equalActive.Count} active searches still equal the :odr golden");
                return equalActive.Count == 0 && differ > 0 ? 0 : 1;
            }
            return differ == 0 && unreachable == 0 && equal > 0 ? 0 : 1;
        }

        private static string FirstDifference(string want, string got)
        {
            int n = 0;
            while (n < want.Length && n < got.Length && want[n] == got[n])
            {
                n++;
            }
            Func<string, string> around = text => text.Substring(Math.Max(0, n - 60), Math.Min(120, text.Length - Math.Max(0, n - 60)));
            return $"char {n}: want ...{around(want)}... got ...{around(got)}...";
        }

        // The position of a golden line: its record, opened by the line's folder (from the repository) and game
        // in the repository of each of the dump's games directories (usually one).
        private static PositionSpec Find(JObject golden)
        {
            foreach (string directory in Env("SEARCH_DUMP_GAMES").Split(':'))
            {
                string path = Path.Combine(Path.Combine(GameRecordPath.Repository(directory), (string)golden["folder"]), (string)golden["game"]);
                if (!File.Exists(path))
                {
                    continue;
                }
                JObject game = JObject.Parse(File.ReadAllText(path));
                return new PositionSpec
                {
                    File = (string)golden["game"], Folder = (string)golden["folder"], Seed = (int)game["seed"], Starting = (string)game["starting"],
                    P1 = DeckOf((JObject)game["p1_deck"]), P2 = DeckOf((JObject)game["p2_deck"]),
                    Moves = game["moves"].Select(move => (string)move["move"]).ToList(), K = (int)golden["k"], Seat = (EPlayerId)(int)golden["seat"],
                    Type = (ERequestType)Enum.Parse(typeof(ERequestType), (string)golden["type"]),
                };
            }
            return null;
        }

        private static DeckSpec DeckOf(JObject deck)
        {
            DeckSpec spec = new DeckSpec { Name = (string)deck["name"], Faction = (string)deck["faction"], Leader = new CardRef { Id = (int)deck["leader"] } };
            foreach (IGrouping<int, int> group in deck["cards"].Select(id => (int)id).GroupBy(id => id))
            {
                spec.Cards.Add(new CardRef { Id = group.Key, Count = group.Count() });
            }
            return spec;
        }

        private static JObject DeckJson(DeckSpec deck)
        {
            return new JObject
            {
                ["name"] = deck.Name, ["faction"] = deck.Faction, ["leader"] = new JObject { ["id"] = deck.Leader.Id },
                ["cards"] = new JArray(deck.Cards.Select(card => new JObject { ["id"] = card.Id, ["count"] = card.Count })),
            };
        }

        // The native twin of Replica.Reach: the record's seed, starting player and decks, its first K moves
        // answered by scripted seats, then updates until the seat's request of the wanted type is open and
        // nothing is queued. Null (and the reason) when the replay stalls or the game ends first.
        private static NState Reach(PositionSpec spec, out NRequest open, out string error)
        {
            open = default(NRequest);
            error = null;
            JObject settings = new JObject
            {
                ["id"] = "replica", ["starting"] = spec.Starting,
                ["p1"] = new JObject { ["deck"] = DeckJson(spec.P1) }, ["p2"] = new JObject { ["deck"] = DeckJson(spec.P2) },
            };
            NState state = NState.New(settings.ToString(Newtonsoft.Json.Formatting.None), spec.Seed, NativeDecks.Of(spec.P1.ToBattleDeck(), spec.P2.ToBattleDeck()));
            try
            {
                Script script = new Script(state, spec.Moves.Take(spec.K).Select(Move.Parse));
                int updates = 0, progressAt = 0, applied = -1;
                while (true)
                {
                    int kind = state.Run(1);
                    if (kind == NativeEngine.Delivered)
                    {
                        GwEv ev = state.Ev;
                        NRequestInfo info = state.Info(ev.RequestId, 0);
                        if (ev.Delivery == NativeEngine.DeliveryMulligan && info.Header.NumMulligans <= 0)
                        {
                            continue;
                        }
                        script.Answer((EPlayerId)ev.TargetPlayer, NRequest.Of(ev), info);
                        continue;
                    }
                    if (kind == NativeEngine.Ended)
                    {
                        error = $"the game ended after {script.Applied} moves";
                        state.Dispose();
                        return null;
                    }
                    updates++;
                    script.Pump();
                    if (script.Applied != applied)
                    {
                        applied = script.Applied;
                        progressAt = updates;
                    }
                    if (script.Done && state.Header.QueuedActions == 0)
                    {
                        foreach (NRequest request in state.Requests())
                        {
                            if (request.Player == spec.Seat && request.TargetPlayer == spec.Seat && !request.Expired && request.Type == spec.Type)
                            {
                                open = request;
                                return state;
                            }
                        }
                    }
                    if (updates - progressAt > Replica.StallUpdates)
                    {
                        error = $"stalled after {script.Applied} moves";
                        state.Dispose();
                        return null;
                    }
                }
            }
            catch (Exception exception)
            {
                error = exception.GetType().Name + ": " + exception.Message;
                state.Dispose();
                return null;
            }
        }

        // Replay.cs on a native state: a move list played in its recorded order on scripted seats.
        private sealed class Script
        {
            private readonly NState m_State;
            private readonly Queue<Move> m_Moves;

            public Script(NState state, IEnumerable<Move> moves)
            {
                m_State = state;
                m_Moves = new Queue<Move>(moves);
            }

            public int Applied { get; private set; }
            public bool Done => m_Moves.Count == 0;

            // Replay.Pump: the request the next move belongs to, if it is open.
            public void Pump()
            {
                if (m_Moves.Count == 0)
                {
                    return;
                }
                Move move = m_Moves.Peek();
                foreach (NRequest request in m_State.Requests())
                {
                    if (request.Player == move.Player && request.TargetPlayer == move.Player && !request.Expired && move.Answers(request.Type))
                    {
                        Answer(move.Player, request, m_State.Info(request.Id, 0));
                        return;
                    }
                }
            }

            // Replay.Answer.
            public void Answer(EPlayerId player, NRequest request, NRequestInfo info)
            {
                if (request.TargetPlayer != player || request.Expired)
                {
                    return;
                }
                ERequestType type = request.Type;
                bool targets = type == ERequestType.TargetCards || type == ERequestType.TargetLocations;
                int chosen = 0;
                int selected = targets ? info.Header.SelectedCount : 0;
                int maxTargets = targets ? info.Header.MaxCount : 0;
                int maxChoices = type == ERequestType.Choice ? info.Header.MaxCount : 0;
                while (m_Moves.Count > 0)
                {
                    Move move = m_Moves.Peek();
                    if (move.Player != player || !move.Answers(type))
                    {
                        return;
                    }
                    if (type == ERequestType.PlayCard && info.Header.CardIdToPlay != 0 && !AnswersForced(info.Header.CardIdToPlay, move))
                    {
                        return;
                    }
                    m_Moves.Dequeue();
                    m_State.ApplyMove(request, move);
                    Applied++;
                    switch (move.Kind)
                    {
                        case EMoveKind.Choose: chosen++; break;
                        case EMoveKind.Unchoose: chosen--; break;
                        case EMoveKind.Target: case EMoveKind.TargetRow: selected++; break;
                        case EMoveKind.Untarget: case EMoveKind.UntargetRow: selected--; break;
                    }
                    if (move.EndsResponse || (move.Kind == EMoveKind.Choose && chosen == maxChoices))
                    {
                        return;
                    }
                    if ((move.Kind == EMoveKind.Target || move.Kind == EMoveKind.TargetRow) && selected == maxTargets)
                    {
                        if (m_Moves.Count > 0 && m_Moves.Peek().Player == player && m_Moves.Peek().Kind == EMoveKind.FinishTargets)
                        {
                            m_State.ApplyMove(request, m_Moves.Dequeue());
                            Applied++;
                        }
                        return;
                    }
                }
            }

            private bool AnswersForced(int forced, Move move)
            {
                if (move.Kind == EMoveKind.Play)
                {
                    return move.CardId == forced;
                }
                if (move.Kind != EMoveKind.Pass)
                {
                    return true;
                }
                EPlayerId owner = (EPlayerId)m_State.View(EPlayerId.P1).Card(forced).Owner;
                List<CardPosition> positions = new List<CardPosition>();
                m_State.Positions(owner, forced, positions);
                return positions.Count == 0;
            }
        }
    }
}

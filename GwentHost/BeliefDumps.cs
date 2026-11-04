using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using GwentAI.Practice;
using GwentAI.Search;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using Newtonsoft.Json.Linq;

namespace GwentHost
{
    // `--self-test belief-dump` and `--self-test eval-dump`: the shipped AI's own
    // belief (GwentAI/Search/Belief.cs) and round and mid-round evaluators on
    // recorded positions, for the native search's belief.rs and eval.rs (plan
    // 2026-10-19, stage C). A position is a point of a recorded human game
    // (data/human-games: seed, decks and moves), rebuilt by Replica; the belief
    // draws from a SplitMixRandom with a fixed seed, and the file records the
    // observer's view the draw reads, the Preparation, the stream's state and
    // every sampled card. Environment:
    //   BELIEF_DUMP_GAMES   data/human-games[:data/human-games...] (recorded games; ':' separates directories)
    //   BELIEF_DUMP_ROSTER  data/decks/roster, BELIEF_DUMP_LAYERS data/decks/layers.json (the meta prior)
    //   BELIEF_DUMP_OUT     output file (JSON lines)
    //   BELIEF_DUMP_POSITIONS (default 200), BELIEF_DUMP_DRAWS (default 3)
    //   eval-dump also: BELIEF_DUMP_ROUND (data/eval/round.json), BELIEF_DUMP_MID (data/eval/mid3.json)
    //   BELIEF_DUMP_CREATED=1: every config also guesses a created face-down card from its creator's
    //     ambushes (Belief.CreatedFaceDown, :fdc); BELIEF_DUMP_ARMED=1: every config keeps the face-down
    //     cards armed (Belief.ArmedFaceDown, :fda), and each draw lists the opponent's face-down cards
    //     whose ambush can trigger in the copy (Card.IsAmbushWaitingToTrigger); BELIEF_DUMP_WEIGHTED=1
    //     (with BELIEF_DUMP_CREATED=1): the created card is guessed as often as its creator's player
    //     takes each ambush (Belief.WeightedFaceDown, :fdw). The native belief ports none of them:
    //     the goldens are written without them, and their rows name them in their config
    // Doubles are IEEE bit patterns (16 hex digits); every other number is decimal.
    internal static class BeliefDumps
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private const ELocation Seen = ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege | ELocation.Graveyard | ELocation.Void;
        private const ELocation Hidden = ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege;

        public static int Run(string name, string client)
        {
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            string output = Env("BELIEF_DUMP_OUT");
            int count = int.Parse(Environment.GetEnvironmentVariable("BELIEF_DUMP_POSITIONS") ?? "200", CultureInfo.InvariantCulture);
            List<PositionSpec> specs = Select(Env("BELIEF_DUMP_GAMES"), count);
            List<string> lines = new List<string>();
            int done = 0;
            if (name == "belief-dump")
            {
                int draws = int.Parse(Environment.GetEnvironmentVariable("BELIEF_DUMP_DRAWS") ?? "3", CultureInfo.InvariantCulture);
                Roster roster = Roster.Load(Env("BELIEF_DUMP_ROSTER"), Env("BELIEF_DUMP_LAYERS"));
                List<DeckSpec> prior = roster.Prior(null);
                lines.Add(PriorLine(prior));
                bool tables = false;
                for (int i = 0; i < specs.Count; i++)
                {
                    using (Replica replica = new Replica(shared, logger, specs[i].Seed, specs[i].Starting, specs[i].P1, specs[i].P2, specs[i].Moves.Take(specs[i].K)))
                    {
                        ARequestAction request = replica.Reach(specs[i].Seat, specs[i].Type, out string error);
                        if (request == null)
                        {
                            Console.WriteLine($"position {i} ({specs[i].File} k {specs[i].K}): {error}");
                            continue;
                        }
                        if (!tables)
                        {
                            lines.Add(TablesLine(shared, replica.Game));
                            tables = true;
                        }
                        lines.Add(BeliefPosition(i, specs[i], replica.Game, prior, draws));
                        done++;
                    }
                }
            }
            else
            {
                lines.Add(EvalHeader(Env("BELIEF_DUMP_ROUND"), Env("BELIEF_DUMP_MID")));
                Evaluator round = Evaluator.Load(Env("BELIEF_DUMP_ROUND"));
                MidEvaluator mid = MidEvaluator.Load(Env("BELIEF_DUMP_MID"));
                for (int i = 0; i < specs.Count; i++)
                {
                    using (Replica replica = new Replica(shared, logger, specs[i].Seed, specs[i].Starting, specs[i].P1, specs[i].P2, specs[i].Moves.Take(specs[i].K)))
                    {
                        ARequestAction request = replica.Reach(specs[i].Seat, specs[i].Type, out string error);
                        if (request == null)
                        {
                            Console.WriteLine($"position {i} ({specs[i].File} k {specs[i].K}): {error}");
                            continue;
                        }
                        lines.AddRange(EvalPosition(i, specs[i], replica.Game, round, mid));
                        done++;
                    }
                }
                lines.AddRange(MixLines());
            }
            File.WriteAllText(output, string.Join("\n", lines.ToArray()) + "\n");
            Console.WriteLine($"{name}: {done} of {specs.Count} positions, {lines.Count} lines to {output}");
            return done > 0 ? 0 : 1;
        }

        internal static string Env(string name)
        {
            string value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(value)) throw new ArgumentException("set " + name);
            return value;
        }

        // --- positions ---------------------------------------------------

        internal sealed class PositionSpec
        {
            public string File;
            // The directory the record came from, from the repository ("data/human-games",
            // "data/human-games", GameRecordPath.Folder): with File it opens the record by path alone, also
            // for a file name that two directories share.
            public string Folder;
            public int Seed;
            public string Starting;
            public DeckSpec P1, P2;
            public List<string> Moves;
            public int K;
            public EPlayerId Seat;
            public ERequestType Type;
        }

        // Xorshift: the same picks on every runtime.
        internal sealed class Xor
        {
            private ulong m_State;
            public Xor(ulong seed) { m_State = seed * 2685821657736338717UL + 1442695040888963407UL; }
            public int Next(int bound)
            {
                m_State ^= m_State << 13;
                m_State ^= m_State >> 7;
                m_State ^= m_State << 17;
                return (int)((m_State >> 33) % (ulong)bound);
            }
        }

        // Two plays or passes of each recorded game (from its first and its
        // second half), and the opening mulligan of every fifth; then every
        // n-th of those, so the sample spans the games.
        internal static List<PositionSpec> Select(string directory, int count)
        {
            List<PositionSpec> all = new List<PositionSpec>();
            List<string> files = GameFiles(directory);
            for (int g = 0; g < files.Count; g++)
            {
                PositionSpec basis;
                List<string> moves;
                // Outside the try: a games directory the dump cannot name stops it, it does not skip every record.
                string folder = GameRecordPath.Folder(files[g]);
                try
                {
                    JObject game = JObject.Parse(File.ReadAllText(files[g]));
                    moves = game["moves"].Select(move => (string)move["move"]).ToList();
                    basis = new PositionSpec
                    {
                        File = Path.GetFileName(files[g]), Folder = folder, Seed = (int)game["seed"], Starting = (string)game["starting"],
                        P1 = Deck((JObject)game["p1_deck"]), P2 = Deck((JObject)game["p2_deck"]), Moves = moves,
                    };
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"position (skipped record {files[g]}): {exception.GetType().Name}");
                    continue;
                }
                List<int> acts = new List<int>();
                for (int k = 0; k < moves.Count; k++)
                {
                    string[] words = moves[k].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length >= 2 && (words[1] == "play" || words[1] == "pass") && (words[0] == "P1" || words[0] == "P2"))
                    {
                        acts.Add(k);
                    }
                }
                Xor xor = new Xor((ulong)(g + 1));
                if (acts.Count >= 4)
                {
                    int half = acts.Count / 2;
                    foreach (int k in new[] { acts[xor.Next(half)], acts[half + xor.Next(acts.Count - half)] })
                    {
                        all.Add(Copy(basis, k, moves[k].StartsWith("P1") ? EPlayerId.P1 : EPlayerId.P2, ERequestType.PlayCard));
                    }
                }
                if (g % 5 == 0)
                {
                    all.Add(Copy(basis, 0, g % 2 == 0 ? EPlayerId.P1 : EPlayerId.P2, ERequestType.Mulligan));
                }
            }
            List<PositionSpec> picked = new List<PositionSpec>();
            for (int i = 0; i < count && all.Count > 0; i++)
            {
                picked.Add(all[(int)((long)i * all.Count / count)]);
            }
            return picked.Distinct().ToList();
        }

        // Every play or pass of the recorded games, as a position of the playing seat (the cut is the move's own
        // index: the moves before it are applied). Only records whose text holds `contains` (a card name; null: all).
        internal static List<PositionSpec> Plays(string directory, string contains)
        {
            List<PositionSpec> all = new List<PositionSpec>();
            foreach (string path in GameFiles(directory))
            {
                string text = File.ReadAllText(path);
                if (contains != null && !text.Contains(contains))
                {
                    continue;
                }
                PositionSpec basis;
                List<string> moves;
                try
                {
                    JObject game = JObject.Parse(text);
                    moves = game["moves"].Select(move => (string)move["move"]).ToList();
                    basis = new PositionSpec
                    {
                        File = Path.GetFileName(path), Folder = GameRecordPath.Folder(path), Seed = (int)game["seed"], Starting = (string)game["starting"],
                        P1 = Deck((JObject)game["p1_deck"]), P2 = Deck((JObject)game["p2_deck"]), Moves = moves,
                    };
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"position (skipped record {path}): {exception.GetType().Name}");
                    continue;
                }
                for (int k = 0; k < moves.Count; k++)
                {
                    string[] words = moves[k].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length >= 2 && (words[1] == "play" || words[1] == "pass") && (words[0] == "P1" || words[0] == "P2"))
                    {
                        all.Add(Copy(basis, k, words[0] == "P1" ? EPlayerId.P1 : EPlayerId.P2, ERequestType.PlayCard));
                    }
                }
            }
            return all;
        }

        // The game records of a ':'-separated list of directories (a directory's own records, then those of
        // its subdirectories), each directory in ordinal order; non-game transcripts and session files are not games.
        private static List<string> GameFiles(string list)
        {
            List<string> all = new List<string>();
            foreach (string directory in list.Split(':'))
            {
                List<string> found = Directory.GetFiles(directory, "*.json").ToList();
                foreach (string sub in Directory.GetDirectories(directory))
                {
                    found.AddRange(Directory.GetFiles(sub, "*.json"));
                }
                found = found.Where(path => !path.EndsWith(".transcript.json") && Path.GetFileName(path) != "session.json").ToList();
                found.Sort(StringComparer.Ordinal);
                all.AddRange(found);
            }
            return all;
        }

        private static PositionSpec Copy(PositionSpec basis, int k, EPlayerId seat, ERequestType type)
        {
            return new PositionSpec { File = basis.File, Folder = basis.Folder, Seed = basis.Seed, Starting = basis.Starting, P1 = basis.P1, P2 = basis.P2, Moves = basis.Moves, K = k, Seat = seat, Type = type };
        }

        private static DeckSpec Deck(JObject deck)
        {
            DeckSpec spec = new DeckSpec { Name = (string)deck["name"], Faction = (string)deck["faction"], Leader = new CardRef { Id = (int)deck["leader"] } };
            foreach (IGrouping<int, int> group in deck["cards"].Select(id => (int)id).GroupBy(id => id))
            {
                spec.Cards.Add(new CardRef { Id = group.Key, Count = group.Count() });
            }
            return spec;
        }

        // --- JSON text ---------------------------------------------------

        internal static string I(int x) { return x.ToString(CultureInfo.InvariantCulture); }
        internal static string B(double x) { return "\"" + BitConverter.DoubleToInt64Bits(x).ToString("x16", CultureInfo.InvariantCulture) + "\""; }
        internal static string Flag(bool x) { return x ? "1" : "0"; }
        internal static string Str(string s) { return s == null ? "null" : "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\""; }
        internal static string Arr(IEnumerable<string> items) { return "[" + string.Join(",", items.ToArray()) + "]"; }
        internal static string Ints(IEnumerable<int> items) { return Arr(items.Select(I)); }
        private static string Pairs(IEnumerable<KeyValuePair<int, int>> items) { return Arr(items.Select(pair => "[" + I(pair.Key) + "," + I(pair.Value) + "]")); }
        private static string Sorted(Dictionary<int, int> counts) { return Pairs(counts.OrderBy(pair => pair.Key)); }

        private static string PriorLine(List<DeckSpec> prior)
        {
            return "{\"kind\":\"prior\",\"decks\":" + Arr(prior.Select(deck => "{\"name\":" + Str(deck.Name) + ",\"faction\":" + Str(deck.Faction) + ",\"leader\":" + I(deck.Leader.Id) +
                ",\"weight\":" + B(deck.Weight) + ",\"cards\":" + Pairs(deck.Cards.GroupBy(card => card.Id).Select(group => new KeyValuePair<int, int>(group.Key, group.Sum(card => card.Count)))) + "}")) + "}";
        }

        // Templates, pools, the placeholder and each template's copy rule.
        private static string TablesLine(GameSharedData shared, GameController game)
        {
            List<CardTemplate> templates = shared.SharedRuntimeTemplates.Values.Select(runtime => runtime.Template).OrderBy(template => template.Id).ToList();
            MethodInfo pool = typeof(Belief).GetMethod("Pool", PrivateStatic);
            Type kindType = typeof(Belief).GetNestedType("PoolKind", BindingFlags.NonPublic);
            StringBuilder pools = new StringBuilder("{");
            bool first = true;
            foreach (EFactionId faction in new[] { EFactionId.Neutral, EFactionId.Monsters, EFactionId.Nilfgaard, EFactionId.NorthernRealms, EFactionId.Scoiatael, EFactionId.Skellige })
            {
                for (int kind = 0; kind < 5; kind++)
                {
                    List<CardTemplate> list = (List<CardTemplate>)pool.Invoke(null, new object[] { faction, Enum.ToObject(kindType, kind) });
                    pools.Append(first ? "" : ",").Append("\"").Append(I((int)faction)).Append("_").Append(I(kind)).Append("\":").Append(Ints(list.Select(template => template.Id)));
                    first = false;
                }
            }
            pools.Append("}");
            // The managed overload (Belief.cs); Belief.Native.cs has one for the native state too.
            MethodInfo copyRule = typeof(Belief).GetMethod("CopyRule", PrivateStatic, null, new[] { typeof(GameController), typeof(Dictionary<int, int>) }, null);
            List<string> rules = new List<string>();
            foreach (CardTemplate template in templates)
            {
                Dictionary<int, int> known = new Dictionary<int, int> { { template.Id, 1 } };
                rules.Add("[" + I(template.Id) + "," + I((int)copyRule.Invoke(null, new object[] { game, known })) + "]");
            }
            int placeholder = (int)typeof(Belief).GetMethod("Placeholder", PrivateStatic).Invoke(null, new object[0]);
            return "{\"kind\":\"tables\",\"templates\":" + Arr(templates.Select(t => "[" + I(t.Id) + "," + I((int)t.Tier) + "," + I((int)t.FactionId) + "," + I((int)t.Availability) + "," + I((int)t.Kind) +
                       "," + Flag(t.IsAmbush) + "]")) + ",\"pools\":" + pools + ",\"arena\":{\"gold\":" + Ints(Belief.ArenaPool(ECardTier.Gold).Select(t => t.Id)) + ",\"silver\":" +
                   Ints(Belief.ArenaPool(ECardTier.Silver).Select(t => t.Id)) + ",\"bronze\":" + Ints(Belief.ArenaPool(ECardTier.Bronze).Select(t => t.Id)) + "},\"placeholder\":" + I(placeholder) +
                   ",\"copy_rules\":" + Arr(rules) + "}";
        }

        // --- the belief --------------------------------------------------

        private sealed class Config
        {
            public string Name;
            public bool Prior = true, Posterior = true, KeepDeckState = true, OpponentStyle = true, SelfPlayStyle, Arena, ShuffleOpponentDeck, HandOracle, ListOracle;
            public double HandBias = 1, AnswerBias = 1;
        }

        // The default player's belief for half the positions, then the variants of
        // every path the port covers.
        private static Config ConfigFor(int index)
        {
            switch (index % 10)
            {
                case 4: return new Config { Name = "best-fits", Posterior = false, OpponentStyle = false, HandBias = 1.2 };
                case 5: return new Config { Name = "no-prior", Prior = false, Posterior = false, OpponentStyle = false, HandBias = 1.5 };
                case 6: return new Config { Name = "no-prior-posterior-selfplay", Prior = false, SelfPlayStyle = true, AnswerBias = 2 };
                case 7: return new Config { Name = "hand-oracle-odr", HandOracle = true, ShuffleOpponentDeck = true };
                case 8: return new Config { Name = "list-oracle-reshuffle", ListOracle = true, KeepDeckState = false };
                case 9: return new Config { Name = "arena", Arena = true, OpponentStyle = false, HandBias = 1.3 };
                default: return new Config { Name = "default" };
            }
        }

        private static string BeliefPosition(int index, PositionSpec spec, GameController game, List<DeckSpec> prior, int draws)
        {
            Config config = ConfigFor(index);
            Belief belief = new Belief(config.Prior ? prior : null)
            {
                HandBias = config.HandBias, AnswerBias = config.AnswerBias, OpponentStyle = config.OpponentStyle, SelfPlayStyle = config.SelfPlayStyle,
                KeepDeckState = config.KeepDeckState, PosteriorDecks = config.Posterior, ArenaDeck = config.Arena, ShuffleOpponentDeck = config.ShuffleOpponentDeck,
                CreatedFaceDown = Environment.GetEnvironmentVariable("BELIEF_DUMP_CREATED") == "1",
                WeightedFaceDown = Environment.GetEnvironmentVariable("BELIEF_DUMP_WEIGHTED") == "1",
                ArmedFaceDown = Environment.GetEnvironmentVariable("BELIEF_DUMP_ARMED") == "1",
            };
            if (belief.WeightedFaceDown && !belief.CreatedFaceDown)
            {
                throw new InvalidOperationException("BELIEF_DUMP_WEIGHTED=1 weights the created face-down guess; it needs BELIEF_DUMP_CREATED=1");
            }
            EPlayerId seat = spec.Seat;
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(seat);
            BoardManager board = game.CardManager.BoardManager;
            Xor xor = new Xor((ulong)(index + 1000));
            // A quarter of the positions remember 1 to 3 hidden opponent cards by their real templates, as if seen before.
            Dictionary<ushort, int> remembered = null;
            if (index % 4 == 1)
            {
                remembered = new Dictionary<ushort, int>();
                List<Card> hiddenCards = board.GetCardsInLocation(opponent, Hidden).Where(card => !card.IsVisibleTo(seat)).ToList();
                for (int n = 0; n < 1 + xor.Next(3) && hiddenCards.Count > 0; n++)
                {
                    Card card = hiddenCards[xor.Next(hiddenCards.Count)];
                    remembered[card.Id] = card.Template.Id;
                }
            }
            Belief.Preparation prepared = belief.Prepare(game, seat, remembered, config.HandOracle, null, config.ListOracle);
            // Every third position shows 2 own deck cards (an open choice): their templates are kept.
            if (index % 3 == 2)
            {
                Dictionary<ushort, int> shown = new Dictionary<ushort, int>((Dictionary<ushort, int>)typeof(Belief.Preparation).GetField("Shown", Private).GetValue(prepared));
                List<Card> own = board.GetLocation(seat, ELocation.Deck).Cards;
                for (int n = 0; n < 2 && own.Count > 0; n++)
                {
                    Card card = own[xor.Next(own.Count)];
                    if (!shown.ContainsKey(card.Id))
                    {
                        shown[card.Id] = card.Definition.TemplateId;
                    }
                }
                typeof(Belief.Preparation).GetField("Shown", Private).SetValue(prepared, shown);
            }
            Dictionary<ushort, int> shownMap = (Dictionary<ushort, int>)typeof(Belief.Preparation).GetField("Shown", Private).GetValue(prepared);
            StringBuilder text = new StringBuilder("{\"kind\":\"belief\",\"i\":" + I(index) + ",\"game\":" + Str(spec.File) + ",\"k\":" + I(spec.K) + ",\"seat\":" + I((int)seat));
            text.Append(",\"cfg\":{\"name\":").Append(Str(config.Name)).Append(",\"prior\":").Append(Flag(config.Prior)).Append(",\"posterior\":").Append(Flag(config.Posterior))
                .Append(",\"keep_deck_state\":").Append(Flag(config.KeepDeckState)).Append(",\"opponent_style\":").Append(Flag(config.OpponentStyle))
                .Append(",\"self_play_style\":").Append(Flag(config.SelfPlayStyle)).Append(",\"arena\":").Append(Flag(config.Arena))
                .Append(",\"shuffle_opponent_deck\":").Append(Flag(config.ShuffleOpponentDeck)).Append(",\"hand_oracle\":").Append(Flag(config.HandOracle))
                .Append(",\"list_oracle\":").Append(Flag(config.ListOracle)).Append(",\"hand_bias\":").Append(B(config.HandBias)).Append(",\"answer_bias\":").Append(B(config.AnswerBias))
                .Append(belief.CreatedFaceDown ? ",\"created_face_down\":1" : "")
                .Append(belief.WeightedFaceDown ? ",\"weighted_face_down\":1" : "")
                .Append(belief.ArmedFaceDown ? ",\"armed_face_down\":1" : "").Append("}");
            // The hold weights the config's style uses, and the answer cards (removal or weather).
            OpponentStyle.Fit fit = OpponentStyle.Select(config.SelfPlayStyle);
            text.Append(",\"hold\":").Append(Arr(new[] { ECardTier.Gold, ECardTier.Silver }.Select(tier => Arr(new[] { 0, 1, 2 }.Select(round => B(fit.HoldWeight(tier, round)))))));
            text.Append(",\"answers\":").Append(Ints(game.GameInstance.SharedData.SharedRuntimeTemplates.Keys.OrderBy(id => id).Where(id => CardRoles.Has(id, "removal") || CardRoles.Has(id, "weather"))));
            // The view.
            text.Append(",\"view\":{\"round\":").Append(I(game.RoundManager.CurrentRoundIndex));
            text.Append(",\"opp_faction\":").Append(I((int)game.PlayerManager.GetPlayer(opponent).FactionId));
            text.Append(",\"opp_leader\":").Append(I(game.GameInstance.Settings.GetPlayerSettings(opponent).Deck.Leader.TemplateId));
            text.Append(",\"p1_deck\":").Append(I(game.GameInstance.Settings.GetPlayerSettings(EPlayerId.P1).Deck.Cards.Count));
            text.Append(",\"p2_deck\":").Append(I(game.GameInstance.Settings.GetPlayerSettings(EPlayerId.P2).Deck.Cards.Count));
            text.Append(",\"seen\":").Append(Arr(board.GetCardsInLocation(EPlayerId.P1 | EPlayerId.P2, Seen).Select(card => CardRow(card, seat, false))));
            text.Append(",\"opp\":").Append(Arr(board.GetCardsInLocation(opponent, Hidden).Select(card => CardRow(card, seat, true))));
            text.Append(",\"own\":").Append(Arr(board.GetLocation(seat, ELocation.Deck).Cards.Select(card => "[" + I(card.Id) + "," + I(card.Definition.TemplateId) + "," + I(card.Power) + "," +
                I(card.Armor) + "," + Flag(InMotion(card)) + "]")));
            text.Append(",\"opp_deck\":").Append(Arr(board.GetLocation(opponent, ELocation.Deck).Cards.Select(card => "[" + I(card.Id) + "," + I(card.IsVisibleTo(seat) ? card.Template.Id : 0) + "," +
                Flag(InMotion(card)) + "]")));
            text.Append(",\"shown\":").Append(Pairs(shownMap.OrderBy(pair => pair.Key).Select(pair => new KeyValuePair<int, int>(pair.Key, pair.Value))));
            text.Append(",\"remembered\":").Append(remembered == null ? "null" : Pairs(remembered.OrderBy(pair => pair.Key).Select(pair => new KeyValuePair<int, int>(pair.Key, pair.Value))));
            Dictionary<int, int> trueList = (Dictionary<int, int>)typeof(Belief.Preparation).GetField("TrueList", Private).GetValue(prepared);
            text.Append(",\"true_list\":").Append(trueList == null ? "null" : "{\"name\":" + Str((string)typeof(Belief.Preparation).GetField("TrueListName", Private).GetValue(prepared)) +
                ",\"counts\":" + Sorted(trueList) + "}");
            text.Append("}");
            text.Append(",\"prep\":").Append(PrepLine(prepared));
            SplitMixRandom random = new SplitMixRandom(7000 + index);
            text.Append(",\"seed\":").Append(I(7000 + index)).Append(",\"rng0\":").Append(State(random));
            List<string> drawn = new List<string>();
            for (int d = 0; d < draws; d++)
            {
                Playout copy = Playout.Clone(game, (players, id) => new Player(players, id));
                Determinization result = belief.Determinize(copy.Game, seat, random, prepared);
                // The deck the copy's abilities now read for the opponent, and the seed of its new generator.
                BattleDeck[] initial = (BattleDeck[])typeof(SearchPatches).GetField("s_Decks", PrivateStatic).GetValue(null);
                List<int> believed = initial[opponent.ToIndex()].Cards.Select(definition => definition.TemplateId).ToList();
                int reseed = copy.Game.RandomGenerator.InitialSeed;
                SearchPatches.OverrideInitialDecks(null, null);
                BoardManager after = copy.Game.CardManager.BoardManager;
                drawn.Add("{\"deck\":" + Str(result.Deck) + ",\"mismatches\":" + I(result.Mismatches) + ",\"hidden\":" + I(result.Hidden) + ",\"invented\":" + I(result.Invented) +
                          ",\"rng\":" + State(random) + ",\"believed\":" + Ints(believed) + ",\"reseed\":" + I(reseed) +
                          ",\"opp\":" + Arr(board.GetCardsInLocation(opponent, Hidden).Select(card => "[" + I(card.Id) + "," + I(copy.Game.CardManager.GetCard(card.Id).Definition.TemplateId) + "]")) +
                          ",\"own_deck\":" + Arr(after.GetLocation(seat, ELocation.Deck).Cards.Select(card => "[" + I(card.Id) + "," + I(card.Definition.TemplateId) + "]")) +
                          ",\"opp_deck\":" + Ints(after.GetLocation(opponent, ELocation.Deck).Cards.Select(card => (int)card.Id)) +
                          (belief.ArmedFaceDown ? ",\"armed\":" + Ints(after.GetCardsInLocation(opponent, ELocation.Melee | ELocation.Ranged | ELocation.Siege)
                              .Where(card => card.IsAmbushWaitingToTrigger).Select(card => (int)card.Id)) : "") + "}");
            }
            text.Append(",\"draws\":").Append(Arr(drawn)).Append("}");
            return text.ToString();
        }

        // A card on its way out of the deck (in the execution stack, or dying): Location.GetCards leaves it out,
        // and a reorder keeps it in its place.
        private static bool InMotion(Card card)
        {
            return card.IsInExecutionStack || card.IsWaitingToDie;
        }

        // A card of the view: id, the side it lies on, its location, visible to the observer, its template when visible (0 else);
        // with the real template last, for the oracles.
        private static string CardRow(Card card, EPlayerId seat, bool real)
        {
            bool visible = card.IsVisibleTo(seat);
            return "[" + I(card.Id) + "," + I((int)card.Position.PlayerId) + "," + I((int)card.Position.Location) + "," + Flag(visible) + "," + I(visible ? card.Template.Id : 0) +
                   (real ? "," + I(card.Template.Id) : "") + "]";
        }

        internal static string State(Random random)
        {
            object source = typeof(SplitMixRandom).GetField("m_Source", Private).GetValue(random);
            ulong state = (ulong)typeof(SplitMix64).GetField("m_State", Private).GetValue(source);
            return "\"" + state.ToString("x16", CultureInfo.InvariantCulture) + "\"";
        }

        private static string PrepLine(Belief.Preparation prepared)
        {
            Func<string, object> get = field => typeof(Belief.Preparation).GetField(field, Private).GetValue(prepared);
            Func<object, List<string>> names = decks => decks == null ? null : ((System.Collections.IEnumerable)decks).Cast<object>().Select(deck => (string)deck.GetType().GetField("Name").GetValue(deck)).ToList();
            Dictionary<int, int> known = (Dictionary<int, int>)get("Known");
            Dictionary<ushort, int> recalled = (Dictionary<ushort, int>)get("Recalled");
            List<string> fits = names(get("Fits")), candidates = names(get("Candidates"));
            int[] misses = (int[])get("Misses");
            double[] weights = (double[])get("Weights");
            List<int> remaining = (List<int>)get("TrueRemaining");
            return "{\"known\":" + Sorted(known) + ",\"recalled\":" + Pairs(recalled.OrderBy(pair => pair.Key).Select(pair => new KeyValuePair<int, int>(pair.Key, pair.Value))) +
                   ",\"fits\":" + (fits == null ? "null" : Arr(fits.Select(Str))) + ",\"mismatches\":" + I((int)get("Mismatches")) +
                   ",\"candidates\":" + (candidates == null ? "null" : Arr(candidates.Select(Str))) + ",\"misses\":" + (misses == null ? "null" : Ints(misses)) +
                   ",\"weights\":" + (weights == null ? "null" : Arr(weights.Select(B))) + ",\"weight_sum\":" + B((double)get("WeightSum")) +
                   ",\"true_remaining\":" + (remaining == null ? "null" : Ints(remaining)) + "}";
        }

        // --- the evaluators ----------------------------------------------

        // The evaluators' parsed weights as C# reads them, and the synthetic
        // per-card model that exercises the Cards path.
        private static string CardsModelJson;
        private static string MidSynthJson;

        private static string EvalHeader(string roundPath, string midPath)
        {
            Xor xor = new Xor(99);
            // Weights for templates of the collectible range, in the shape of a fitted card table.
            StringBuilder cards = new StringBuilder("{");
            foreach (int id in new[] { 112102, 113201, 113316, 122403, 142203, 142304, 152105, 152305, 162105, 162202, 200032, 200053, 200102, 200135, 200139, 200164, 200212, 201610, 201617, 201661, 201704 })
            {
                cards.Append(cards.Length > 1 ? "," : "").Append("\"").Append(I(id)).Append("\":").Append(((xor.Next(2001) - 1000) / 1000.0).ToString("R", CultureInfo.InvariantCulture));
            }
            cards.Append("}");
            CardsModelJson = cards.ToString();
            string round = AddCards(File.ReadAllText(roundPath));
            string mid = AddCards(File.ReadAllText(midPath));
            // A mid-round model with nonzero weights of 16 to 17 digits in every state (mid3.json's "00" and "10"
            // are zeros), alone and with the card table.
            StringBuilder synth = new StringBuilder("{");
            foreach (string state in new[] { "00", "10", "11" })
            {
                List<string> weights = new List<string>();
                for (int n = 0; n < MidEvaluator.Names.Length; n++)
                {
                    weights.Add(((xor.Next(2000000001) - 1000000000) / 7.0e8 * 1.0000000001).ToString("R", CultureInfo.InvariantCulture));
                }
                synth.Append(synth.Length > 1 ? "," : "").Append("\"" + state + "\":{\"Bias\":").Append(((xor.Next(2000001) - 1000000) / 3.0e6).ToString("R", CultureInfo.InvariantCulture))
                     .Append(",\"Weights\":[").Append(string.Join(",", weights.ToArray())).Append("]}");
            }
            synth.Append("}");
            MidSynthJson = synth.ToString();
            string midSynthCards = AddCards(MidSynthJson);
            return "{\"kind\":\"models\",\"mid_synth\":" + Str(MidSynthJson) + ",\"mid_synth_cards\":" + Str(midSynthCards) + ",\"round\":" + Str(File.ReadAllText(roundPath)) + ",\"mid\":" + Str(File.ReadAllText(midPath)) + ",\"round_cards\":" + Str(round) + ",\"mid_cards\":" + Str(mid) +
                   ",\"parsed\":" + Arr(new[] { Evaluator.Parse(File.ReadAllText(roundPath)), Evaluator.Parse(round) }.Select(e => ModelBits(e, typeof(Evaluator))).Concat(
                       new[] { MidEvaluator.Parse(File.ReadAllText(midPath)), MidEvaluator.Parse(mid), MidEvaluator.Parse(MidSynthJson), MidEvaluator.Parse(midSynthCards) }.Select(e => ModelBits(e, typeof(MidEvaluator))))) + "}";
        }

        private static string AddCards(string json)
        {
            JObject models = JObject.Parse(json);
            foreach (JProperty model in models.Properties())
            {
                ((JObject)model.Value)["Cards"] = JObject.Parse(CardsModelJson);
            }
            return models.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string ModelBits(object evaluator, Type type)
        {
            System.Collections.IDictionary models = (System.Collections.IDictionary)type.GetField("m_Models", Private).GetValue(evaluator);
            List<string> rows = new List<string>();
            foreach (string key in models.Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal))
            {
                object model = models[key];
                double bias = (double)model.GetType().GetField("Bias").GetValue(model);
                double[] weights = (double[])model.GetType().GetField("Weights").GetValue(model);
                Dictionary<int, double> cards = (Dictionary<int, double>)model.GetType().GetField("Cards").GetValue(model);
                rows.Add("{\"key\":" + Str(key) + ",\"bias\":" + B(bias) + ",\"weights\":" + Arr(weights.Select(B)) + ",\"cards\":" +
                         (cards == null ? "null" : Arr(cards.OrderBy(pair => pair.Key).Select(pair => "[" + I(pair.Key) + "," + B(pair.Value) + "]"))) + "}");
            }
            return Arr(rows);
        }

        // Each position: the live game and two determinizations of it, from
        // both seats, through the round evaluator and the mid-round one (each
        // with and without a card table).
        private static List<string> EvalPosition(int index, PositionSpec spec, GameController game, Evaluator round, MidEvaluator mid)
        {
            Evaluator roundCards = Evaluator.Parse(AddCards(round.Json));
            MidEvaluator midCards = MidEvaluator.Parse(AddCards(mid.Json));
            MidEvaluator midSynth = MidEvaluator.Parse(MidSynthJson), midSynthCards = MidEvaluator.Parse(AddCards(MidSynthJson));
            Belief belief = new Belief(null) { OpponentStyle = true, KeepDeckState = true, PosteriorDecks = true };
            SplitMixRandom random = new SplitMixRandom(9000 + index);
            Belief.Preparation prepared = belief.Prepare(game, spec.Seat, null);
            List<string> lines = new List<string>();
            for (int state = 0; state < 3; state++)
            {
                GameController at = game;
                Playout copy = null;
                if (state > 0)
                {
                    copy = Playout.Clone(game, (players, id) => new Player(players, id));
                    belief.Determinize(copy.Game, spec.Seat, random, prepared);
                    SearchPatches.OverrideInitialDecks(null, null);
                    at = copy.Game;
                }
                foreach (EPlayerId seat in new[] { EPlayerId.P1, EPlayerId.P2 })
                {
                    Player player = at.PlayerManager.GetPlayer(seat);
                    lines.Add("{\"kind\":\"eval\",\"i\":" + I(index) + ",\"state\":" + I(state) + ",\"seat\":" + I((int)seat) + ",\"view\":" + EvalView(at, seat) +
                              ",\"round_features\":" + Arr(Evaluator.Features(at, seat).Select(B)) + ",\"mid_features\":" + Arr(MidEvaluator.Features(at, seat).Select(B)) +
                              ",\"round\":" + B(round.WinProbability(at, seat)) + ",\"round_cards\":" + B(roundCards.WinProbability(at, seat)) +
                              ",\"mid\":" + B(mid.WinProbability(at, seat)) + ",\"mid_cards\":" + B(midCards.WinProbability(at, seat)) +
                              ",\"mid_synth\":" + B(midSynth.WinProbability(at, seat)) + ",\"mid_synth_cards\":" + B(midSynthCards.WinProbability(at, seat)) + "}");
                }
            }
            return lines;
        }

        private static string EvalView(GameController game, EPlayerId seat)
        {
            Player player = game.PlayerManager.GetPlayer(seat);
            Player opponent = player.OpponentPlayer;
            return "{\"round_index\":" + I(game.RoundManager.CurrentRoundIndex) + ",\"crowns\":[" + I(player.Crowns) + "," + I(opponent.Crowns) + "],\"current\":" +
                   I(game.PlayerManager.CurrentPlayerId == seat ? 1 : game.PlayerManager.CurrentPlayerId == opponent.Id ? -1 : 0) + ",\"sides\":[" + Side(player) + "," + Side(opponent) + "]}";
        }

        // Hand cards as [template, tier, power]; the playable leader as [template]; the deck count; the score; passed.
        private static string Side(Player player)
        {
            return "{\"hand\":" + Arr(player.GetCardsInLocation(ELocation.Hand).Select(card => "[" + I(card.Template.Id) + "," + I((int)card.Template.Tier) + "," + I(card.Power) + "]")) +
                   ",\"leader\":" + Ints(player.GetCardsInLocation(ELocation.Leader, includeOnlyCardsThatCanBePlayed: true).Select(card => card.Template.Id)) +
                   ",\"deck\":" + I(player.GetCardsInLocation(ELocation.Deck).Count) + ",\"score\":" + I(player.CurrentScore) + ",\"passed\":" + Flag(player.HasPassed) + "}";
        }

        // BlendEvaluator.Mix on probabilities across the range and its edges, and RoundGate.UsesNet on a grid.
        private static List<string> MixLines()
        {
            Xor xor = new Xor(31337);
            List<double> probabilities = new List<double> { 0, 1, 1e-9, 1 - 1e-9, 1e-6, 1 - 1e-6, 0.5, 0.25, 0.9999995 };
            for (int n = 0; n < 60; n++)
            {
                probabilities.Add(xor.Next(1000000) / 1000000.0);
            }
            double[] weights = { 0, 0.25, 0.5, 0.75, 1, 0.33 };
            List<string> rows = new List<string>();
            foreach (double linear in probabilities)
            {
                foreach (double net in new[] { probabilities[xor.Next(probabilities.Count)], probabilities[xor.Next(probabilities.Count)] })
                {
                    double weight = weights[xor.Next(weights.Length)];
                    rows.Add("[" + B(linear) + "," + B(net) + "," + B(weight) + "," + B(BlendEvaluator.Mix(linear, net, weight)) + "]");
                }
            }
            List<string> gate = new List<string>();
            for (int roundIndex = 0; roundIndex <= 3; roundIndex++)
            {
                for (int from = 2; from <= 3; from++)
                {
                    for (int own = 0; own <= 2; own++)
                    {
                        for (int other = 0; other <= 2; other++)
                        {
                            gate.Add("[" + I(roundIndex) + "," + I(from) + "," + I(own) + "," + I(other) + "," + Flag(RoundGate.UsesNet(roundIndex, from, own, other)) + "]");
                        }
                    }
                }
            }
            return new List<string> { "{\"kind\":\"mix\",\"rows\":" + Arr(rows) + ",\"gate\":" + Arr(gate) + "}" };
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using GwentAI.Learn;
using GwentAI.Practice;
using GwentAI.Search;
using GwentCore;
using GwentGameplay;
using static GwentHost.BeliefDumps;

namespace GwentHost
{
    // `--self-test search-dump`: the shipped AI's own managed search
    // (GwentAI/Search/Ismcts.cs) at a fixed seed and a fixed iteration count on
    // recorded positions, for the native search's tree (engine/src/search;
    // plan 2026-10-19, stage C). A position is a point of a recorded game
    // (BeliefDumps.Select: seed, decks and moves, rebuilt by Replica; records
    // that do not parse are skipped). Each position is searched under two arms,
    //   default  the bare Practice settings, as `ismcts:N:rh7` plays them
    //   sp5b         the same with the sp5b policy prior at temperature 6.7, as
    //                `ismcts:N:rh7:pisp5b:ps6.7` plays them
    // with Extend 1 and no clock, so the result depends on the seed alone. One
    // JSON line a search: the settings in effect, the seed, the iteration count,
    // every root child's key, visits and sums (doubles as decimal text and as
    // IEEE bit patterns, 16 hex digits), the root children's own children (the
    // positions under a card), the chosen step, the counters, and the search
    // generator's state before and after. The line names its game record by
    // `folder` (the directory from the repository, GameRecordPath.Folder:
    // data/human-games, data/human-games) and `game` (the file name):
    // the repository's folder/game is the record, with no search.
    // Environment:
    //   SEARCH_DUMP_GAMES       data/human-games[:data/human-games...] (':' separates directories)
    //   SEARCH_DUMP_ROSTER      data/decks/roster, SEARCH_DUMP_LAYERS data/decks/layers.json (the meta prior)
    //   SEARCH_DUMP_PRIOR       data/eval/sp5b.pnet (the second arm's prior)
    //   SEARCH_DUMP_OUT         output file (JSON lines)
    //   SEARCH_DUMP_POSITIONS   default 200
    //   SEARCH_DUMP_ITERATIONS  default "300,1000": every position is searched at the first count; every
    //                           fourth position (i % 4 == 0) also at each further count
    //   SEARCH_DUMP_ARMS        default "default,sp5b"; the odr golden: "odr,sp5b-odr,sp5b-cx-odr". An arm is the
    //                           default player's bare settings, plus the parts its name holds: "sp5b" (the sp5b prior at
    //                           temperature 6.7), "cx" (:cx, exact game copies), "odr" (:odr, the opponent-deck reorder),
    //                           "nods" (KeepDeckState off: the own deck is reshuffled in the plan, not reordered)
    //                           The fold golden (fixtures/search-fold) adds the play-out policy arms: "xi0-fold" (:pixi0:ps1:vxi0:nf2:poxi0:fold,
    //                           expert-iteration round 0's net as the prior, the leaf and the play-out policy, ONE PolicyNet instance as the bench
    //                           loads a path once), "vela-fold" (:posp7a:fold, round 7's net as the folded play-out policy, no prior) and
    //                           "sp5b-p2pt" (:pisp5b:ps6.7 with sp7a as a separate, plain-scored play-out policy from round 2 at temperature 0.7:
    //                           :p2sp7a:pt0.7)
    //   SEARCH_DUMP_REMEMBER    "deck": the positions with an even index remember 1 to 3 of the opponent's deck cards
    //                           (so :odr has a recalled card in the deck to act on, also at the further iteration
    //                           counts of every fourth position); default: a quarter of the positions remember hidden
    //                           opponent cards anywhere
    //   SEARCH_DUMP_SELECT      "nb": the positions are the plays and passes of the recorded games at which the neighbour
    //                           slots (:nb) add a step for some playable card, spread over the games (default: Select's
    //                           two plays a game); an arm whose name holds "nb" is searched with SearchSettings.NeighbourSlots
    //                           (the :nb golden: SEARCH_DUMP_ARMS=nb,sp5b-nb,sp5b-nb-odr SEARCH_DUMP_REMEMBER=deck)
    //   SEARCH_DUMP_CONTAINS    with "nb" selection, only records whose text holds this card name (default: all)
    internal static class SearchDumps
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        private const ELocation Hidden = ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege;
        public static readonly double SpTemperature = double.Parse(Environment.GetEnvironmentVariable("SEARCH_DUMP_PRIOR_TEMPERATURE") ?? "6.7", CultureInfo.InvariantCulture);

        public static int Run(string client)
        {
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            string output = Env("SEARCH_DUMP_OUT");
            int count = int.Parse(Environment.GetEnvironmentVariable("SEARCH_DUMP_POSITIONS") ?? "200", CultureInfo.InvariantCulture);
            int[] counts = (Environment.GetEnvironmentVariable("SEARCH_DUMP_ITERATIONS") ?? "300,1000").Split(',').Select(text => int.Parse(text, CultureInfo.InvariantCulture)).ToArray();
            List<PositionSpec> specs = Environment.GetEnvironmentVariable("SEARCH_DUMP_SELECT") == "nb"
                ? ActingNeighbourSlots(shared, logger, Env("SEARCH_DUMP_GAMES"), Environment.GetEnvironmentVariable("SEARCH_DUMP_CONTAINS"), count)
                : Select(Env("SEARCH_DUMP_GAMES"), count);
            Roster roster = Roster.Load(Env("SEARCH_DUMP_ROSTER"), Env("SEARCH_DUMP_LAYERS"));
            List<DeckSpec> prior = roster.Prior(null);
            byte[] sp5b = File.ReadAllBytes(Env("SEARCH_DUMP_PRIOR"));
            string[] arms = (Environment.GetEnvironmentVariable("SEARCH_DUMP_ARMS") ?? "default,sp5b").Split(',');
            bool deckOnly = Environment.GetEnvironmentVariable("SEARCH_DUMP_REMEMBER") == "deck";
            List<string> lines = new List<string>();
            int done = 0;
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
                    // FairAgent searches only a decision with two or more steps to choose from.
                    List<GameAction> legal = Actions.Legal(request, replica.Game.PlayerManager.GetPlayer(specs[i].Seat), new List<string>(), true);
                    Actions.RemoveEarlyPass(legal, replica.Game.PlayerManager.GetPlayer(specs[i].Seat), PracticeAI.DefaultSettings(typeof(PracticeAI).Assembly));
                    if (legal.Count < 2)
                    {
                        Console.WriteLine($"position {i} ({specs[i].File} k {specs[i].K}): {legal.Count} legal step, not searched");
                        continue;
                    }
                    Dictionary<ushort, int> remembered = Remembered(i, replica.Game, specs[i].Seat, deckOnly);
                    for (int c = 0; c < counts.Length; c++)
                    {
                        if (c > 0 && i % 4 != 0)
                        {
                            break;
                        }
                        foreach (string arm in arms)
                        {
                            SearchSettings settings = Settings(arm, counts[c], sp5b, shared);
                            Belief belief = BeliefOf(arm, prior);
                            lines.Add(Position(i, c, specs[i], arm, replica.Game, request, settings, belief, remembered));
                        }
                    }
                    done++;
                }
            }
            File.WriteAllText(output, string.Join("\n", lines.ToArray()) + "\n");
            Console.WriteLine($"search-dump: {done} of {specs.Count} positions, {lines.Count} searches to {output}");
            return done > 0 ? 0 : 1;
        }

        // The plays and passes of the recorded games at which the neighbour slots add a step for some playable card,
        // `count` of them spread over the list (the :nb golden's positions).
        private static List<PositionSpec> ActingNeighbourSlots(GameSharedData shared, RedLogger.IRedLogger logger, string games, string contains, int count)
        {
            List<PositionSpec> acting = new List<PositionSpec>();
            foreach (PositionSpec spec in Plays(games, contains))
            {
                using (Replica replica = new Replica(shared, logger, spec.Seed, spec.Starting, spec.P1, spec.P2, spec.Moves.Take(spec.K)))
                {
                    RequestPlayCardAction play = replica.Reach(spec.Seat, spec.Type, out string error) as RequestPlayCardAction;
                    if (play == null)
                    {
                        continue;
                    }
                    if (NeighbourActs(play, replica.Game.PlayerManager.GetPlayer(spec.Seat)) > 0)
                    {
                        acting.Add(spec);
                    }
                }
            }
            List<PositionSpec> picked = new List<PositionSpec>();
            for (int i = 0; i < count && acting.Count > 0; i++)
            {
                picked.Add(acting[(int)((long)i * acting.Count / count)]);
            }
            Console.WriteLine($"search-dump: {acting.Count} positions where the neighbour slots add a step, {picked.Distinct().Count()} picked");
            return picked.Distinct().ToList();
        }

        // The playable cards for which the neighbour slots add a position at this play request.
        private static int NeighbourActs(RequestPlayCardAction play, Player player)
        {
            List<CardPosition> off = new List<CardPosition>(), on = new List<CardPosition>();
            int acts = 0;
            foreach (Card card in Actions.PlayableCards(play, player, out bool canPass))
            {
                Actions.Positions(card, player, off);
                Actions.Positions(card, player, on, neighbourSlots: true);
                acts += on.Count != off.Count ? 1 : 0;
            }
            return acts;
        }

        // The belief of an arm: Practice's, plus :odr and KeepDeckState off by the arm's name.
        public static Belief BeliefOf(string arm, List<DeckSpec> prior)
        {
            Belief belief = PracticeAI.DefaultBelief(prior);
            belief.ShuffleOpponentDeck = arm.Contains("odr");
            belief.KeepDeckState = !arm.Contains("nods");
            return belief;
        }

        // The settings of an arm at a fixed budget: the bench's `ismcts:N:rh7` (no clock, no extension, a mulligan at
        // a play's budget) on Practice's defaults, which the bare spec means on this build.
        public static SearchSettings Settings(string arm, int iterations, byte[] sp5b, GameSharedData shared)
        {
            SearchSettings settings = PracticeAI.DefaultSettings(typeof(PracticeAI).Assembly);
            settings.Iterations = iterations;
            settings.TimeBudgetMs = 0;
            settings.WorkBudgetMs = 0;
            settings.Extend = 1;
            settings.MulliganScale = 1;
            settings.CloneExact = arm.Contains("cx");
            settings.NeighbourSlots = arm.Contains("nb");
            if (arm.Contains("sp5b"))
            {
                settings.Prior = PolicyNet.FromBytes(PolicyModel.Complete(sp5b, shared), "sp5b");
                settings.PriorTemperature = SpTemperature;
                settings.OpponentTemperature = SpTemperature;
            }
            if (arm.Contains("xi0"))
            {
                // :pixi0:ps1:vxi0:nf2:poxi0:fold. The bench loads a net once a path, so the prior and the play-out policy are one
                // PolicyNet instance (their calls and fallbacks count together); the leaf's net gates in from round 2 over the
                // default linear evaluator.
                PolicyNet xi0 = PolicyNet.FromBytes(File.ReadAllBytes(Net("xi0.pnet")), "xi0");
                settings.Prior = xi0;
                settings.PriorTemperature = 1;
                settings.OpponentTemperature = 1;
                ValueNet leaf = ValueNet.FromBytes(File.ReadAllBytes(Net("xi0.vnet")), "xi0");
                settings.Evaluator = new RoundGateEvaluator(((RoundGateEvaluator)settings.Evaluator).Linear, leaf, 2);
                settings.RolloutPolicy = xi0;
                settings.RolloutFolded = true;
            }
            if (arm.Contains("vela"))
            {
                settings.RolloutPolicy = PolicyNet.FromBytes(File.ReadAllBytes(Net("sp7a.pnet")), "sp7a");
                settings.RolloutFolded = true;
            }
            if (arm.Contains("p2pt"))
            {
                settings.RolloutPolicy = PolicyNet.FromBytes(File.ReadAllBytes(Net("sp7a.pnet")), "sp7a");
                settings.RolloutPolicyFromRound = 1;
                settings.RolloutTemperature = 0.7;
            }
            return settings;
        }

        // A fitted net of data/eval, next to the sp5b prior's file.
        private static string Net(string name)
        {
            return Path.Combine(Path.GetDirectoryName(Env("SEARCH_DUMP_PRIOR")), name);
        }

        // A quarter of the positions remember 1 to 3 hidden opponent cards by their real templates, as if seen before.
        private static Dictionary<ushort, int> Remembered(int index, GameController game, EPlayerId seat, bool deckOnly)
        {
            if (deckOnly ? index % 2 != 0 : index % 4 != 1)
            {
                return null;
            }
            Dictionary<ushort, int> remembered = new Dictionary<ushort, int>();
            Xor xor = new Xor((ulong)(index + 1000));
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(seat);
            List<Card> hidden = game.CardManager.BoardManager.GetCardsInLocation(opponent, deckOnly ? ELocation.Deck : Hidden).Where(card => !card.IsVisibleTo(seat)).ToList();
            for (int n = 0; n < 1 + xor.Next(3) && hidden.Count > 0; n++)
            {
                Card card = hidden[xor.Next(hidden.Count)];
                remembered[card.Id] = card.Template.Id;
            }
            return remembered;
        }

        private static string Position(int index, int countIndex, PositionSpec spec, string arm, GameController game, ARequestAction request,
                                       SearchSettings settings, Belief belief, Dictionary<ushort, int> remembered)
        {
            int seed = 8000 + index;
            Ismcts search = new Ismcts(settings, belief) { Remembered = remembered == null ? null : new Dictionary<ushort, int>(remembered) };
            SearchResult result = search.Search(game, spec.Seat, request, new List<GameAction>(), seed);
            StringBuilder text = new StringBuilder("{\"kind\":\"search\",\"i\":" + I(index) + ",\"folder\":" + Str(spec.Folder) + ",\"game\":" + Str(spec.File) + ",\"k\":" + I(spec.K) + ",\"seat\":" + I((int)spec.Seat));
            text.Append(",\"type\":").Append(Str(spec.Type.ToString())).Append(",\"arm\":").Append(Str(arm));
            text.Append(",\"spec\":").Append(Str("ismcts:" + settings.Iterations + ":rh7" + (arm.Contains("xi0") ? ":pixi0:ps1:vxi0:nf2:poxi0:fold" : arm.Contains("vela") ? ":posp7a:fold" : arm.Contains("p2pt") ? ":pisp5b:ps6.7:p2sp7a:pt0.7" : arm.Contains("sp5b") ? ":pisp5b:ps6.7" : "") + (arm.Contains("cx") ? ":cx" : "") + (arm.Contains("nods") ? ":nods" : "") + (arm.Contains("odr") ? ":odr" : "") + (arm.Contains("nb") ? ":nb" : "")));
            // :odr acts when a remembered card sits in the opponent's deck (Belief.Determinize): the count of those
            // positions is the golden's coverage of the reorder.
            EPlayerId opponentSeat = game.PlayerManager.GetOpponentPlayerId(spec.Seat);
            int recalledInDeck = remembered == null ? 0 : game.CardManager.BoardManager.GetCardsInLocation(opponentSeat, ELocation.Deck)
                .Count(card => remembered.ContainsKey(card.Id) && !card.IsVisibleTo(spec.Seat));
            text.Append(",\"recalled_in_deck\":").Append(I(recalledInDeck));
            // :nb acts when a playable card gains a position: the searches of such a position hold steps a flag-off tree never offers.
            text.Append(",\"nb_acts\":").Append(I(request is RequestPlayCardAction playRequest ? NeighbourActs(playRequest, game.PlayerManager.GetPlayer(spec.Seat)) : 0));
            text.Append(",\"seed\":").Append(I(seed)).Append(",\"iterations\":").Append(I(settings.Iterations));
            text.Append(",\"remembered\":").Append(remembered == null ? "null" : Arr(remembered.OrderBy(pair => pair.Key).Select(pair => "[" + I(pair.Key) + "," + I(pair.Value) + "]")));
            text.Append(",\"settings\":").Append(SettingsJson(settings, belief));
            text.Append(Tail(search, result)).Append("}");
            return text.ToString();
        }

        // The line's tail, from the pass-to-win flag: the generator after the search (Explore leaves it where the last
        // draw did; Finish draws nothing), the counters and the root statistics. The native self-test compares it.
        internal static string Tail(Ismcts search, SearchResult result)
        {
            Random random = (Random)typeof(Ismcts).GetField("m_Random", Private).GetValue(search);
            bool passWin = result.Source == Ismcts.PassWinSource;
            StringBuilder body = new StringBuilder();
            body.Append(",\"pass_win\":").Append(Flag(passWin));
            body.Append(",\"rng\":").Append(passWin || !(random is SplitMixRandom) ? "null" : State(random));
            body.Append(",\"result\":{\"iterations\":").Append(I(result.Iterations)).Append(",\"unfinished\":").Append(I(result.Unfinished))
                .Append(",\"evaluated\":").Append(I(result.Evaluated)).Append(",\"updates\":").Append(result.Updates.ToString(CultureInfo.InvariantCulture))
                .Append(",\"prior_calls\":").Append(result.PriorCalls.ToString(CultureInfo.InvariantCulture))
                .Append(",\"hidden_fallbacks\":").Append(result.HiddenFallbacks.ToString(CultureInfo.InvariantCulture))
                .Append(",\"actions\":").Append((result.Work == null ? 0 : result.Work.Actions).ToString(CultureInfo.InvariantCulture))
                .Append(",\"chosen\":").Append(Str(result.Action.Key)).Append(",\"tie_break\":").Append(Str(result.TieBreak)).Append("}");
            body.Append(",\"root\":").Append(Stats(result.Root, true));
            return body.ToString();
        }

        private static string Stats(List<RootStat> stats, bool children)
        {
            return Arr(stats.Select(stat => "{\"key\":" + Str(stat.Key) + ",\"visits\":" + I(stat.Visits) +
                ",\"reward\":" + D(stat.Reward) + ",\"reward_squares\":" + D(stat.RewardSquares) +
                ",\"margin\":" + D(stat.Margin) + ",\"margin_squares\":" + D(stat.MarginSquares) + ",\"margin_count\":" + I(stat.MarginCount) +
                ",\"prior_sum\":" + D(stat.PriorSum) + ",\"prior_count\":" + I(stat.PriorCount) +
                (children && stat.Children != null ? ",\"children\":" + Stats(stat.Children, false) : "") + "}"));
        }

        // A double as {"v": the shortest round-trip decimal, "b": bit pattern}.
        private static string D(double x)
        {
            return "{\"v\":\"" + x.ToString("R", CultureInfo.InvariantCulture) + "\",\"b\":" + B(x) + "}";
        }

        // Every public field of the settings (a model by its type and name) and the belief's switches.
        private static string SettingsJson(SearchSettings settings, Belief belief)
        {
            List<string> items = new List<string>();
            foreach (FieldInfo field in typeof(SearchSettings).GetFields(BindingFlags.Public | BindingFlags.Instance).OrderBy(field => field.Name, StringComparer.Ordinal))
            {
                object value = field.GetValue(settings);
                string text;
                if (value == null) text = "null";
                else if (value is bool flag) text = Flag(flag);
                else if (value is int number) text = I(number);
                else if (value is double real) text = D(real);
                else if (value is PolicyNet policy) text = Str("PolicyNet " + policy.Name);
                else if (value is ValueNet net) text = Str("ValueNet " + net.Name);
                else if (value is RoundGateEvaluator gate) text = Str("RoundGateEvaluator from round " + gate.FromRound + ": " + gate.Linear.GetType().Name + ", " + (gate.Net is ValueNet gated ? "ValueNet " + gated.Name : gate.Net.GetType().Name));
                else text = Str(value.GetType().Name);
                items.Add(Str(field.Name) + ":" + text);
            }
            foreach (string name in new[] { "KeepDeckState", "OpponentStyle", "SelfPlayStyle", "PosteriorDecks", "ArenaDeck", "ShuffleOpponentDeck" })
            {
                items.Add(Str("belief." + name) + ":" + Flag((bool)typeof(Belief).GetField(name).GetValue(belief)));
            }
            return "{" + string.Join(",", items.ToArray()) + "}";
        }
    }
}

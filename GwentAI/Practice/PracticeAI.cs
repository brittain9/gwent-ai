using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using GwentAI.Learn;
using GwentAI.Search;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using GwentGameplay.Settings;
using GwentGameplay.AI;
using HarmonyLib;
using Newtonsoft.Json;

namespace GwentAI.Practice
{
    // Practice against the fair search instead of the client's AI.
    //
    // The client's AIPlayer stays in its seat, since the visuals expect one,
    // but its requests go to a FairAgent and its own decision code never
    // starts. Like the stock AI, the agent searches on a worker thread: the
    // live game is copied on the main thread when a request opens, the
    // agent answers from that copy, and the answer is applied on the main
    // thread once it is ready and a short, varied think time has passed.
    // Frames never wait on the search.
    //
    // Every game is recorded to GWENT_GAMES_DIR (see GameRecord).
    //
    // With GWENT_SEARCH_WORKERS set (scripts/local_session.py starts the
    // workers), each decision is searched by those worker processes at once
    // and their root statistics summed (WorkerSearch); without them, or when
    // they fail, the search runs on the worker thread here.
    //
    // Configure, before Install, replaces the defaults: the search settings,
    // the belief, or the seat's player (IPracticeSeat), which then answers
    // from the same copy of the live game, on the worker thread, while the
    // client waits. Practice has no turn timer (the engine's state timers
    // and timeouts run only in multiplayer: AGameState.SetupTimer,
    // TurnGameState), so nothing passes for the seat while it thinks.
    public static class PracticeAI
    {
        private static readonly Dictionary<AIPlayer, Seat> s_Seats = new Dictionary<AIPlayer, Seat>();
        private static SearchSettings s_Settings;
        private static Roster s_Roster;
        private static bool s_RosterDecks;
        // GWENT_AI_TIER and GWENT_AI_DEAL, read at Install (null and roster
        // without them: Practice as before); the personality the tier wears;
        // the current game's deal as its record names it.
        private static Tier s_Tier;
        private static DealMode s_Deal;
        private static string s_Personality;
        private static string s_Dealt;
        // The local profile's name: a deck tagged with it (DeckSpec.Owner) is
        // never in the AI's prior when that profile plays.
        private static readonly string Human = Environment.GetEnvironmentVariable("GWENT_PLAYER") ?? "player";
        private static Belief s_Belief;
        // With GWENT_AI_ARENA=1: the belief for a drafted opponent
        // (Belief.ArenaDeck, no meta decks), and whether the current game is
        // an arena game (ArenaMatch).
        private static Belief s_ArenaBelief;
        private static bool s_ArenaGame;
        private static Action<string> s_Log;
        private static string s_GamesDir;
        private static readonly System.Random s_Random = new System.Random();
        private static GameRecord s_Record;
        // The current game's taunts (PracticeEmotes); null unless GWENT_AI_EMOTES=1.
        private static PracticeEmotes s_Emotes;
        // The AI seat's look this game (GWENT_AI_PROFILES=1), or null.
        private static Profiles.Look s_Look;
        private static WorkerSearch s_Workers;
        // The workers with the arena belief, for arena games; null without
        // workers or arena. Each game's setup carries its seat's belief
        // (SearchProtocol), so the workers hold the arena belief for an
        // arena game only.
        private static WorkerSearch s_ArenaWorkers;
        private static PracticeOptions s_Options = new PracticeOptions();
        private static int s_ThinkMs = DefaultThinkMs;
        // The think clock the settings page set for the next game (SettingsPage); 0: none.
        private static int s_NextThinkMs;
        // False: the mod leaves Practice to the client's own AI.
        public static bool Enabled = true;
        // The next game's seed when set (code that drives the AI can set
        // it); otherwise drawn.
        public static int? NextGameSeed;
        // The next game's round-1 starter when set; otherwise Starter(seed).
        // Practice draws the starter instead of the client's fixed Top (the AI).
        public static EStartingPlayer? NextGameStarter;

        // A fair coin from the game's seed, so the record replays: even
        // seeds start with the bottom seat (P1), odd with the top (P2). It
        // uses no draw of the game's random generator.
        public static EStartingPlayer Starter(int seed)
        {
            return (seed & 1) == 0 ? EStartingPlayer.Bottom : EStartingPlayer.Top;
        }
        // At most this many simulated games per decision, and about ThinkMs
        // of search for a play; time binds first. Under
        // 10 s is typical; longer only for big plays, up to 30 s.
        private const int DefaultIterations = 50000;
        // A play decision stops at the floor, half of ThinkMs, in most cases.
        // A 10 s budget gives a 5 s floor; open decisions run on to
        // ThinkExtend times it (15 s). GWENT_AI_THINK_MS overrides the budget.
        private const int DefaultThinkMs = 10000;
        // The adaptive budget (settled decisions stop from half of ThinkMs, open
        // ones run on to DefaultPlay.ThinkExtend times it) and the mulligan's
        // scale (DefaultPlay.ThinkMulliganScale) are PracticeBudget's.
        // No first pass in round 1 before the AI has played a card (SearchSettings.NoEarlyPass).
        private const bool NoEarlyPass = false;
        // In round 1, while the opponent has not passed, no pass while the AI holds more than this many cards (0: off).
        private const int EarlyPassHand = 7;
        // Exploration at the opponent's nodes (negative: the same constant as the AI's own).
        private const double OpponentExploration = -1;
        // Rollouts keep golds and the leader in rounds they can afford to lose (negative: off).
        private const double KeepPremium = -1;
        // The own deck is reshuffled by moving cards, which keep their buffs (Belief.KeepDeckState).
        private const bool KeepDeckState = true;
        // Rollouts answer a threat with removal or weather at this chance (0: off).
        private const double ThreatAware = DefaultPlay.ThreatAware;
        // Ties among the best plays go to the economical step within this gap (negative: off).
        private const double EconomyTieBreak = DefaultPlay.EconomyTieBreak;
        // No resigning pass in a lost round 3 (SearchSettings.NoResign).
        private const bool NoResign = DefaultPlay.NoResign;
        // The search's prior is the policy net embedded in the mod (PUCT; PracticeBudget.LoadDefaultPrior).
        private const bool PolicyPrior = true;
        // A match-winning pass is taken at once, with no search (SearchSettings.PassToWin).
        private const bool PassToWin = true;
        // Every draw the search makes comes from SplitMix64 (SearchSettings.SearchRandom).
        private const bool SearchRandom = true;
        // The opponent's deck is drawn from a posterior over the known decks (Belief.PosteriorDecks).
        private const bool PosteriorDecks = true;
        // The score margin's weight in a finished simulation's reward (0: off).
        private const double Margin = DefaultPlay.Margin;
        // A card that may aim at either side aims a damage at the opponent and a boost at itself.
        private const bool RolloutAim = true;
        // The round-1 winner's chance to pass a dry round in a rollout.
        private const double DryPass = DefaultPlay.DryPass;
        // The PUCT constant (SearchSettings.CPuct).
        private const double CPuct = DefaultPlay.CPuct;
        // The embedded value net scores the leaf cuts from round DefaultPlay.NetFromRound on.
        private const bool UseDefaultValueNet = true;
        // The softmax temperature of the policy prior (SearchSettings.PriorTemperature).
        private const double PriorTemperature = DefaultPlay.PriorTemperature;
        // A tie at a target or choice goes to the step that ends the round with the better score margin.
        private const bool TieMargin = true;
        // The opponent's deck order is sampled too, so a card put back at random is not drawn at its real place.
        private const bool ShuffleOpponentDeck = true;
        // A play's steps also list the slots beside the AI's own units that read their neighbours.
        private const bool NeighbourSlots = true;
        public static bool Installed => s_Settings != null;

        // Replaces the defaults (DefaultSettings, DefaultBelief, the search's
        // seat) for this process; before Install.
        public static void Configure(PracticeOptions options)
        {
            if (Installed)
            {
                throw new InvalidOperationException("Practice is configured before it is installed");
            }
            s_Options = options ?? new PracticeOptions();
        }

        public static void Install(HarmonyLib.Harmony harmony, Action<string> log)
        {
            if (Installed)
            {
                return;
            }
            s_Log = log;
            // Every installer, including a configured seat, needs a complete
            // local card table before any game hooks are applied.
            _ = CardRoles.Loaded;
            Assembly assembly = typeof(PracticeAI).Assembly;
            s_ThinkMs = ThinkMs();
            s_Settings = s_Options.Settings ?? DefaultSettings(assembly);
            // A tier is a budget on the loaded agent, set before the workers take the settings.
            s_Tier = Tiers.Current;
            s_Deal = DealModes.Current;
            Tiers.Apply(s_Tier, s_Settings);
            if (s_Tier != null)
            {
                s_ThinkMs = s_Settings.TimeBudgetMs;
            }
            s_Personality = Tiers.WearPersonality(s_Tier);
            if (Rivals.Enabled && !Tiers.RivalsPlay(s_Tier, s_Deal))
            {
                s_Log($"Rivals: none this session: only a hard or impossible tier with the roster deal counts in the ladder (tier {Tiers.RecordName(s_Tier)}, deal {DealModes.Name(s_Deal)})");
            }
            // local_session.py sets the directory; without it, the project's
            // games directory, as Wine sees it.
            s_GamesDir = Environment.GetEnvironmentVariable("GWENT_GAMES_DIR");
            string project = Environment.GetEnvironmentVariable("GWENT_PROJECT_ROOT");
            if (string.IsNullOrEmpty(s_GamesDir) && !string.IsNullOrEmpty(project))
            {
                s_GamesDir = WinePath(project, ".runtime/human-games");
            }
            // The deck population, installed beside the mod by
            // the roster tool (it includes decks derived from
            // the user's own client, which stay in the client folder).
            string mods = Path.GetDirectoryName(assembly.Location);
            s_Roster = Roster.Load(Path.Combine(mods, "GwentAI-roster"), Path.Combine(mods, "GwentAI-layers.json"));
            s_RosterDecks = s_Roster.Count > 0 && Environment.GetEnvironmentVariable("GWENT_PRACTICE_DECKS") != "practice";
            List<DeckSpec> prior = s_Options.NoMeta ? new List<DeckSpec>() : s_Roster.Prior(Human);
            s_Belief = s_Options.Belief != null ? s_Options.Belief(prior) : DefaultBelief(prior);
            List<string> workers = WorkerSearch.Endpoints();
            if (workers.Count > 0)
            {
                s_Workers = new WorkerSearch(workers, s_Settings, s_Belief, prior, log);
            }
            // The start line before any patch, so nothing after the seat's
            // patches can fail.
            string start = s_Options.SeatLabel != null
                ? $"Practice AI: {s_Options.SeatLabel}; {s_Roster.Count} roster decks ({(s_RosterDecks ? "AI decks drawn from them" : "client Practice decks")}); " +
                  $"games recorded to {s_GamesDir ?? "(nowhere)"}"
                : $"Practice AI: fair search{(s_Options.Label == null ? "" : " " + s_Options.Label)}, up to {s_Settings.Iterations} iterations or {s_ThinkMs} ms per decision (hard ones up to {s_ThinkMs * s_Settings.Extend} ms); " +
                  $"{s_Roster.Count} roster decks ({(s_RosterDecks ? "AI decks drawn from them" : "client Practice decks")}); " +
                  $"belief over {prior.Count} prior decks{(s_Belief.PosteriorDecks ? " (posterior decks)" : "")}{(s_Belief.OpponentStyle ? " (opponent style hand)" : "")}; " +
                  (s_Settings.OpponentStyle ? (s_Settings.OpponentAnswers ? "opponent style rollouts with answers; " : "opponent style rollouts; ") : "") +
                  $"games recorded to {s_GamesDir ?? "(nowhere)"}; " +
                  (s_Workers == null ? "search in this process" : $"search on {s_Workers.Count} worker processes ({string.Join(", ", workers.ToArray())})") +
                  "; " + PriorLine(s_Settings.Prior);
            start += Tiers.Describe(s_Tier, s_Settings, s_Personality) + DealModes.Describe(s_Deal);
            if (ArenaMatch.Enabled)
            {
                // A failed arena install must not take the search patches
                // below down with it: Practice then plays without arena.
                try
                {
                    s_ArenaBelief = DefaultBelief(new List<DeckSpec>());
                    s_ArenaBelief.ArenaDeck = true;
                    s_ArenaBelief.ArenaDraftModel = ArenaDraft.BeliefSelected(Environment.GetEnvironmentVariable(ArenaDraft.BeliefVariable), out double draftTemperature);
                    s_ArenaBelief.ArenaDraftTemperature = s_ArenaBelief.ArenaDraftModel ? draftTemperature : 0;
                    if (s_ArenaBelief.ArenaDraftModel)
                    {
                        // Built here, so a missing rating fails the install, not a game.
                        ArenaDecks.DraftSampler(s_ArenaBelief.ArenaDraftTemperature);
                    }
                    if (s_Workers != null)
                    {
                        s_ArenaWorkers = new WorkerSearch(workers, s_Settings, s_ArenaBelief, new List<DeckSpec>(), log);
                    }
                    ArenaMatch.Install(harmony, log);
                }
                catch (Exception ex)
                {
                    s_ArenaBelief = null;
                    s_ArenaWorkers = null;
                    log("Arena: not installed (Practice plays without it): " + ex);
                }
            }
            // Casual against the search (Casual) and the good-game exchange
            // (GoodGames): each one's failure leaves the client's own Casual
            // pane or end screen, and Practice plays on.
            if (Casual.Enabled)
            {
                try
                {
                    CasualMatch.Install(harmony, log);
                }
                catch (Exception ex)
                {
                    log("Casual: not installed (the Casual pane searches as the client does): " + ex);
                }
            }
            if (GoodGames.Enabled)
            {
                try
                {
                    PracticeGoodGame.Install(harmony, log);
                }
                catch (Exception ex)
                {
                    log("Good game: not installed (end screens stay the client's): " + ex);
                }
            }
            SearchPatches.Install(harmony);
            MoveLog.Install(harmony);
            AnswerLog.Install(harmony);
            PatchSeat(harmony);
            CasualMatch.Activate();
            log(start);
            // With GWENT_AI_COACH=1, the coach searches the human's seat while the human thinks (PracticeCoach); off, nothing is patched or allocated.
            if (Coach.Enabled)
            {
                PracticeCoach.Install(harmony, log, prior, () => s_Record == null ? null : (Action<string, object>)s_Record.Add, () => s_ArenaGame);
            }
        }

        // The patches that hand the AI seat's requests to the search, last:
        // with them in and Update not running, the AI would wait for ever. A
        // failed patch takes out the ones applied before it, and the client's
        // own AI plays Practice.
        private static void PatchSeat(HarmonyLib.Harmony harmony)
        {
            MethodBase[] originals =
            {
                AccessTools.Method(typeof(AIPlayer), nameof(AIPlayer.OnRequestReceived)),
                AccessTools.Method(typeof(AIPlayer), nameof(AIPlayer.OnCardMulligan)),
                AccessTools.Method(typeof(GameController), nameof(GameController.SetupHumanVsAI)),
            };
            MethodInfo[] patches =
            {
                AccessTools.Method(typeof(PracticeAI), nameof(OnRequestReceivedPrefix)),
                AccessTools.Method(typeof(PracticeAI), nameof(OnCardMulliganPrefix)),
                AccessTools.Method(typeof(PracticeAI), nameof(SetupHumanVsAIPostfix)),
            };
            int applied = 0;
            try
            {
                harmony.Patch(originals[0], prefix: new HarmonyMethod(patches[0]));
                applied++;
                harmony.Patch(originals[1], prefix: new HarmonyMethod(patches[1]));
                applied++;
                harmony.Patch(originals[2], postfix: new HarmonyMethod(patches[2]));
            }
            catch (Exception)
            {
                // Only this class's patches: the harmony instance may hold
                // the host's own.
                for (int index = 0; index < applied; index++)
                {
                    try
                    {
                        harmony.Unpatch(originals[index], patches[index]);
                    }
                    catch (Exception ex)
                    {
                        s_Log($"Practice AI: could not take out the patch of {originals[index].Name}: {ex.Message}");
                    }
                }
                throw;
            }
        }

        // The prior's name and the first 16 hex digits of the sha256 of the
        // bytes it was read from: for the default prior, the embedded net
        // after its card columns are filled (PolicyModel), which must equal
        // the fitted file's.
        private static string PriorLine(PolicyNet prior)
        {
            if (prior == null)
            {
                return "no policy prior";
            }
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            {
                string hex = BitConverter.ToString(sha.ComputeHash(prior.Bytes)).Replace("-", "").ToLowerInvariant();
                return $"policy prior {prior.Name} sha256 {hex.Substring(0, 16)}";
            }
        }

        // The time budget per decision: GWENT_AI_THINK_MS, else DefaultThinkMs.
        public static int ThinkMs()
        {
            string thinkMs = Environment.GetEnvironmentVariable("GWENT_AI_THINK_MS");
            return string.IsNullOrEmpty(thinkMs) ? DefaultThinkMs : int.Parse(thinkMs);
        }

        // The simulation cap per decision: GWENT_AI_ITERATIONS, else DefaultIterations.
        public static int Iterations()
        {
            string iterations = Environment.GetEnvironmentVariable("GWENT_AI_ITERATIONS");
            return string.IsNullOrEmpty(iterations) ? DefaultIterations : int.Parse(iterations);
        }

        // The round evaluator, with the embedded value net from the default round on unless
        // UseDefaultValueNet is off. DefaultSettings calls it.
        private static IRoundEvaluator Scoring(Evaluator round)
        {
            return UseDefaultValueNet ? PracticeBudget.WithDefaultValueNet(round, loaded => { }) : round;
        }

        // The default search settings: Practice's own budget and the
        // defaults above.
        public static SearchSettings DefaultSettings(Assembly assembly)
        {
            return new SearchSettings
            {
                Iterations = Iterations(),
                TimeBudgetMs = ThinkMs(),
                Extend = DefaultPlay.ThinkExtend,
                MulliganScale = DefaultPlay.ThinkMulliganScale,
                NoEarlyPass = NoEarlyPass,
                EarlyPassHand = EarlyPassHand,
                EarlyPassMargin = -1,
                OpponentExploration = OpponentExploration,
                KeepPremium = KeepPremium,
                ThreatAware = ThreatAware,
                EconomyTieBreak = EconomyTieBreak,
                NoResign = NoResign,
                PassToWin = PassToWin,
                SearchRandom = SearchRandom,
                OpponentStyle = (DefaultPlay.OpponentStyle & 2) != 0,
                OpponentAnswers = (DefaultPlay.OpponentStyle & 4) != 0,
                SelfPlayStyle = (DefaultPlay.OpponentStyle & 8) != 0,
                Margin = Margin,
                RolloutAim = RolloutAim,
                DryPass = DryPass,
                CPuct = CPuct,
                PriorTemperature = PriorTemperature,
                TieMargin = TieMargin,
                NeighbourSlots = NeighbourSlots,
                Evaluator = Scoring(Evaluator.Parse(Resource(assembly, "eval/round.json"))),
                Prior = PolicyPrior ? PracticeBudget.LoadDefaultPrior() : null,
            };
        }

        // The opponent style's bits (DefaultPlay.OpponentStyle: 1 the
        // belief's hold weights, 2 the opponent seat's rollout play, 4 its
        // answer cards, 8 the self-play fitted set in place of the recorded
        // games'): DefaultSettings and DefaultBelief both read them.
        public static Belief DefaultBelief(List<DeckSpec> prior)
        {
            return new Belief(prior)
            {
                KeepDeckState = KeepDeckState,
                OpponentStyle = (DefaultPlay.OpponentStyle & 1) != 0,
                SelfPlayStyle = (DefaultPlay.OpponentStyle & 8) != 0,
                PosteriorDecks = PosteriorDecks,
                ShuffleOpponentDeck = ShuffleOpponentDeck,
            };
        }

        // The settings page's think clock, set at the next game's start
        // (SetupHumanVsAIPostfix), so a game's record and all its decisions
        // keep one clock. Main thread.
        public static void ThinkMsFromNextGame(int ms)
        {
            s_NextThinkMs = ms;
        }

        // The spec of the agent in Practice's seat (null: Practice's
        // defaults), and whether its search is bounded by work units, which
        // ignore the clock; for the settings page.
        public static string Label => s_Options.Label;
        public static bool WorkBudget => s_Settings != null && s_Settings.WorkBudgetMs > 0;

        // The installed search settings, belief and worker search (null:
        // none), for a seat that Configure's SeatFactory builds.
        public static SearchSettings Settings => s_Settings;
        // The difficulty tier this process plays (GWENT_AI_TIER at start); null: none, today's form.
        public static Tier Tier => s_Tier;
        public static Belief BeliefModel => s_Belief;
        public static ISearch Workers => s_Workers;
        // The current game's record file name; null when none is recorded.
        public static string RecordFile => s_Record?.FileName;

        // Retain a game stopped by its host before the controller is disposed.
        // A completed game's winner and end reason remain the ones it emitted.
        public static void CloseRecord(GameController game, string reason)
        {
            s_Record?.Close(game, reason);
        }

        private static string WinePath(string project, string relative)
        {
            return "Z:" + (project + "/" + relative).Replace('/', '\\');
        }

        // Call once per frame, on the main thread.
        public static void Update()
        {
            CasualMatch.Update();
            PracticeGoodGame.Update();
            PracticeRivals.Update();
            // A personality's reply or reaction whose time has come, before
            // the seats, so a seat that waits for it (Seat.Start) can start in
            // this frame.
            if (s_Emotes != null && s_Emotes.Character != null)
            {
                bool busy = false;
                foreach (Seat seat in s_Seats.Values)
                {
                    busy |= seat.Busy;
                }
                s_Emotes.Tick(busy);
            }
            PracticeCoach.Update();
            foreach (KeyValuePair<AIPlayer, Seat> entry in s_Seats.ToList())
            {
                if (entry.Value.Finished)
                {
                    s_Seats.Remove(entry.Key);
                    continue;
                }
                entry.Value.Tick();
            }
        }

        // A text resource embedded in the mod.
        public static string Resource(Assembly assembly, string name)
        {
            using (Stream stream = assembly.GetManifestResourceStream(name))
            using (StreamReader reader = new StreamReader(stream))
            {
                return reader.ReadToEnd();
            }
        }

        // The workers that search for the current game's seat.
        private static WorkerSearch SeatWorkers => s_ArenaGame ? s_ArenaWorkers : s_Workers;

        private static Seat SeatOf(AIPlayer player)
        {
            if (!player.CurrentGameController.IsMainController)
            {
                return null;
            }
            if (!s_Seats.TryGetValue(player, out Seat seat))
            {
                seat = s_Seats[player] = s_Options.SeatFactory != null
                    ? new Seat(player, s_Options.SeatFactory(player))
                    : new Seat(player, new FairSeat(new FairAgent(s_Settings, s_ArenaGame ? s_ArenaBelief : s_Belief, checkFairness: false, SeatWorkers)));
            }
            return seat;
        }

        // A seat's deck as dealt: name, faction, leader and cards in deal order.
        public static Dictionary<string, object> DeckOf(GameController game, EPlayerId id)
        {
            BattleDeck deck = game.GameInstance.Settings.GetPlayerSettings(id).Deck;
            return new Dictionary<string, object>
            {
                ["name"] = deck.Name,
                ["faction"] = deck.FactionId.ToString(),
                ["leader"] = deck.Leader.TemplateId,
                ["cards"] = deck.Cards.Select(card => card.TemplateId).ToList(),
            };
        }

        private static bool OnRequestReceivedPrefix(AIPlayer __instance, ARequestAction requestAction)
        {
            Seat seat = SeatOf(__instance);
            if (seat == null)
            {
                return true;
            }
            if (requestAction.TargetPlayer == __instance.Id)
            {
                seat.Pending = requestAction;
            }
            return false;
        }

        private static bool OnCardMulliganPrefix(AIPlayer __instance, RequestMulliganAction currentRequest)
        {
            Seat seat = SeatOf(__instance);
            if (seat == null)
            {
                return true;
            }
            if (currentRequest.NumMulligans > 0)
            {
                seat.Pending = currentRequest;
            }
            return false;
        }

        // A new Practice game: seed its random generator so the record can be
        // replayed, and start recording.
        private static void SetupHumanVsAIPostfix(GameController __instance, EPlayerId humanPlayerID)
        {
            if (!__instance.IsMainController)
            {
                return;
            }
            int seed;
            EStartingPlayer starter;
            lock (s_Random)
            {
                seed = NextGameSeed ?? s_Random.Next();
                starter = NextGameStarter ?? Starter(seed);
                NextGameSeed = null;
                NextGameStarter = null;
            }
            __instance.RandomGenerator.Copy(new MersenneTwisterRandom(seed));
            // Before LiveGame.Begin, which records the starter.
            __instance.GameInstance.Settings.StartingPlayer = starter;
            // An arena match (ArenaMatch, GWENT_AI_ARENA=1): the run's
            // drafted deck in the human's seat, a drafted deck in the AI's.
            ArenaMatch.Game arena = s_ArenaBelief != null ? ArenaMatch.TakeNext() : null;
            s_ArenaGame = arena != null;
            // A casual match (CasualMatch, GWENT_AI_CASUAL=1): Practice's game
            // from the multiplayer menu, the look always on, recorded as casual.
            CasualMatch.Game casual = CasualMatch.TakeNext();
            if (casual != null)
            {
                __instance.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) => CasualMatch.RestoreIntro());
                s_Log($"Casual game: searched {casual.SearchSeconds:0.0} s; the AI plays as in Practice");
            }
            // With GWENT_AI_RIVALS=1, the game's rival (PracticeRivals), chosen before the deal.
            PracticeRivals.Game rival = null;
            if (arena != null)
            {
                EPlayerId ai = __instance.PlayerManager.GetOpponentPlayerId(humanPlayerID);
                __instance.GameInstance.Settings.GetPlayerSettings(humanPlayerID).Deck = arena.HumanDeck;
                __instance.GameInstance.Settings.GetPlayerSettings(ai).Deck = arena.AiDeck.ToBattleDeck();
                s_Log($"Arena AI deck: {arena.AiDeck.Name}, {arena.AiDeck.Cards.Sum(card => card.Count)} cards");
            }
            else
            {
                // The AI's deck by the deal mode (DealModes), before the game
                // deals it. A rival (GWENT_AI_RIVALS=1) takes only a roster
                // deal of a full-strength tier (Tiers.RivalsPlay), so Easy,
                // Normal, mirror and surprise games never count in its ladder;
                // its taste picks the deck family.
                if (s_Deal == DealMode.Roster && s_RosterDecks && Tiers.RivalsPlay(s_Tier, s_Deal))
                {
                    rival = PracticeRivals.Choose(seed, s_Roster, Human, s_Log);
                }
                s_Dealt = DealModes.DealAiDeck(s_Deal, __instance, humanPlayerID, s_Roster, s_RosterDecks, s_Random, Human, s_Log, rival?.Taste);
            }
            // A game that never reached its end (left without a result) is
            // closed here: its record written as abandoned, its seat dropped.
            s_Record?.End(null, "Abandoned");
            foreach (Seat left in s_Seats.Values)
            {
                left.Leave();
            }
            s_Seats.Clear();
            // The settings page's clock: after the left game's record is
            // closed, before this game's first decision; a tier scales it.
            if (s_NextThinkMs > 0)
            {
                s_Settings.TimeBudgetMs = s_ThinkMs = Tiers.Clock(s_Tier, s_NextThinkMs);
                s_NextThinkMs = 0;
                s_Log($"Practice AI: think time {s_ThinkMs} ms per decision from this game on (settings page)");
            }
            LiveGame live = LiveGame.Begin(__instance, seed);
            // Before the record, whose game-end listener then sees the last taunt;
            // a rival speaks with its own personality.
            s_Emotes = PracticeEmotes.Begin(__instance, humanPlayerID, seed, s_Log, rival?.Rival.Personality);
            // Before the record, whose game-end listener then sees the rating.
            PracticeRivals.Begin(rival, __instance, humanPlayerID, seed, s_Log);
            // Before the board is built, which shows the look; a rival wears its own.
            s_Look = rival != null ? rival.Look : PracticeProfiles.Apply(__instance, humanPlayerID, seed, s_Log, force: casual != null);
            if (s_GamesDir != null)
            {
                s_Record = new GameRecord(__instance, humanPlayerID, live, s_GamesDir, s_Settings, s_Seats, s_Emotes, s_Look, s_Log, arena, casual);
                s_Record.Begin();
            }
            // With GWENT_AI_GG=1: the end screen's good-game exchange, added to the record after its end.
            GameRecord recorded = s_Record;
            PracticeGoodGame.Begin(__instance, humanPlayerID, seed, recorded == null ? (Action<string, object>)null : recorded.Add);
            if (arena != null)
            {
                // After the record's listener: the record file is named by then.
                GameRecord written = s_Record;
                string record = written?.FileName;
                string opponent = s_Look?.Name ?? ArenaMatch.OpponentName;
                __instance.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) =>
                    ArenaMatch.Report(winner, humanPlayerID, seed, record, opponent, status => written?.Add("arena_post", status)));
            }
        }

        private static int NextSeed()
        {
            lock (s_Random)
            {
                return s_Random.Next();
            }
        }

        private class Seat
        {
            private readonly AIPlayer m_Player;
            // Who answers: the search (FairSeat) or Configure's seat.
            public readonly IPracticeSeat Answerer;
            public ARequestAction Pending;
            private Job m_Job;
            private bool m_ReportedStall;
            // Failed answers for the open request.
            private int m_Retries;

            public bool Finished { get; private set; }
            // The seat is thinking: from its search's start to its answer showing.
            public bool Busy => m_Job != null;
            // Requests answered by FirstLegal after the seat failed, for the
            // game record.
            public int Fallbacks { get; private set; }

            public Seat(AIPlayer player, IPracticeSeat answerer)
            {
                m_Player = player;
                Answerer = answerer;
                player.CurrentGameController.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) =>
                {
                    Finished = true;
                    answerer.GameEnded(winner);
                });
            }

            // Its game was left without a result.
            public void Leave()
            {
                if (Finished)
                {
                    return;
                }
                Finished = true;
                Answerer.Left();
            }

            private class Job
            {
                public ARequestAction Request;
                public readonly Stopwatch Clock = Stopwatch.StartNew();
                public TimeSpan ThinkTime;
                // A personality has shaped ThinkTime (PracticeEmotes.Pause).
                public bool Paced;
                public List<Move> Moves;
                public Exception Error;
                public volatile bool Done;
            }

            public void Tick()
            {
                if (m_Job == null)
                {
                    Start();
                }
                else if (m_Job.Done)
                {
                    // With a personality, its pause replaces ThinkTime once the
                    // answer is ready (the search's own time is known then).
                    if (!m_Job.Paced)
                    {
                        m_Job.Paced = true;
                        TimeSpan? paced = s_Emotes?.Pause(m_Player, m_Job.Request, m_Job.Moves, Answerer.Stats?.LastOrDefault(),
                            m_Job.Clock.Elapsed, m_Job.ThinkTime, s_ThinkMs, s_Settings.Extend);
                        if (paced.HasValue)
                        {
                            m_Job.ThinkTime = paced.Value;
                        }
                    }
                    if (m_Job.Clock.Elapsed >= m_Job.ThinkTime)
                    {
                        Finish();
                    }
                }
            }

            private void Start()
            {
                ARequestAction request = Pending;
                GameController live = m_Player.CurrentGameController;
                if (request == null)
                {
                    return;
                }
                if (request.Expired || !live.RequestManager.Requests.Contains(request))
                {
                    Pending = null;
                    m_Retries = 0;
                    return;
                }
                // As the stock AI does: some effects briefly forbid both
                // playing and passing; wait them out.
                BattleRestrictions restrictions = m_Player.Restrictions;
                if (request is RequestPlayCardAction && !restrictions.CanMakePlayableAction && !restrictions.ForcePass)
                {
                    return;
                }
                // The request can open while the engine still holds queued
                // actions (Replay.Settled). The workers replay the game with
                // them applied, so decide from the same position.
                if (!Replay.Settled(live))
                {
                    return;
                }
                // A personality that opts in to QuietWhileThinking (none does
                // by default) shows a pending reply or reaction before the
                // search starts: at most Personality.HoldMax of waiting, and
                // the wait counts as part of its pause.
                if (s_Emotes != null && s_Emotes.Holds())
                {
                    return;
                }
                Pending = null;
                if (SeatWorkers != null)
                {
                    SeatWorkers.MoveCount = LiveGame.Current?.Moves.Count;
                }
                Playout snapshot;
                ARequestAction copy;
                Player seat;
                try
                {
                    // The seat's search copies this snapshot, so with :cx
                    // (SearchSettings.CloneExact) it is an exact copy too.
                    snapshot = Playout.Clone(live, (players, id) => new Player(players, id), s_Settings.CloneExact);
                    copy = snapshot.Game.RequestManager.Requests.First(open => open.Id == request.Id && open.TargetPlayer == m_Player.Id);
                    seat = snapshot.Game.PlayerManager.GetPlayer(m_Player.Id);
                }
                catch (Exception ex)
                {
                    // A failed answer, so Finish asks again or plays the
                    // fallback; the request is never dropped.
                    m_Job = new Job { Request = request, Error = ex, Done = true };
                    return;
                }
                Job job = m_Job = new Job { Request = request, ThinkTime = ThinkTime(request) };
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        job.Moves = Answerer.Answer(snapshot.Game, seat, copy, decision => NextSeed());
                    }
                    catch (Exception ex)
                    {
                        job.Error = ex;
                    }
                    job.Done = true;
                });
            }

            private void Finish()
            {
                Job job = m_Job;
                m_Job = null;
                ARequestAction request = job.Request;
                if (request.Expired || !m_Player.CurrentGameController.RequestManager.Requests.Contains(request))
                {
                    m_Retries = 0;
                    return;
                }
                List<Move> moves = job.Moves;
                if (job.Error != null && m_Retries++ < Answerer.Retries)
                {
                    // Ask again rather than play for the seat's player.
                    s_Log("Practice AI: the seat's decision failed; asking again: " + job.Error);
                    Pending = request;
                    return;
                }
                m_Retries = 0;
                if (job.Error != null)
                {
                    // Keep the game going and leave the failure in the log.
                    s_Log("Practice AI search failed; playing the first legal answer: " + job.Error);
                    Fallbacks++;
                    moves = FirstLegal(request);
                }
                // A taunt, if the persona has one for this moment, before the play shows.
                s_Emotes?.Decided(m_Player, request, moves, Answerer.Stats?.LastOrDefault(), job.Clock.Elapsed);
                foreach (Move move in moves)
                {
                    move.Apply(m_Player, request);
                }
                DecisionStat last = Answerer.Stats?.LastOrDefault();
                if (!m_ReportedStall && last != null && last.Stall != null)
                {
                    m_ReportedStall = true;
                    s_Log($"Practice AI: {last.Unfinished}/{last.Iterations} simulations did not finish; first: {last.Stall}");
                }
            }

            // The first legal step at each point of the response, a play
            // before the pass, which would give up the round.
            private List<Move> FirstLegal(ARequestAction request)
            {
                List<string> taken = new List<string>();
                List<Move> moves = new List<Move>();
                while (true)
                {
                    List<GameAction> legal = Actions.Legal(request, m_Player, taken);
                    if (legal.Count == 0)
                    {
                        return moves;
                    }
                    GameAction step = legal.Find(action => action.Kind != OptionKind.Pass) ?? legal[0];
                    taken.Add(step.Key);
                    moves.Add(step.Move);
                    if (step.Move.EndsResponse || !SimPlayer.IsMultiStep(request))
                    {
                        return moves;
                    }
                }
            }

            // A short, varied pause, so quick answers do not tell anything
            // and the game does not feel instant.
            private static TimeSpan ThinkTime(ARequestAction request)
            {
                double seconds;
                lock (s_Random)
                {
                    seconds = request is RequestPlayCardAction ? 0.8 + s_Random.NextDouble() * 1.4 : 0.4 + s_Random.NextDouble() * 0.6;
                }
                return TimeSpan.FromSeconds(seconds);
            }
        }

        // One human-vs-AI Practice game: each is one self-contained file with
        // everything needed to replay it, plus a line in index.jsonl.
        //
        // Format (schema 1): seats; both decks in deal order (the order
        // decides the shuffle and the card instance ids); seed and match
        // settings; every move in Move text form with its round; result;
        // the AI's build, settings and decisions.
        private class GameRecord
        {
            private const int Schema = 1;
            private readonly GameController m_Game;
            private readonly EPlayerId m_Human;
            private readonly LiveGame m_Live;
            private readonly string m_Directory;
            private readonly string m_Name;
            private readonly SearchSettings m_Settings;
            private readonly Dictionary<AIPlayer, Seat> m_Seats;
            private readonly PracticeEmotes m_Emotes;
            private readonly Profiles.Look m_Look;
            private readonly Action<string> m_Log;
            // The arena match, or null for a Practice game.
            private readonly ArenaMatch.Game m_Arena;
            // The casual match, or null.
            private readonly CasualMatch.Game m_Casual;
            // The game's rival (GWENT_AI_RIVALS=1), or null: the record is made after PracticeRivals.Begin.
            private readonly PracticeRivals.Game m_Rival = PracticeRivals.Current;
            private readonly DateTime m_Started = DateTime.UtcNow;
            // The tier and the deal of the game this record began with
            // (Tiers.RecordName, DealModes): taken when the game starts, so a
            // record closed at the next game's start keeps its own.
            private readonly string m_Tier = Tiers.RecordName(s_Tier);
            private readonly string m_Deal = s_Dealt;
            private bool m_Ended;
            // The record's text as End wrote it, for Add; null before.
            private string m_Written;
            private readonly List<Dictionary<string, object>> m_Answers = new List<Dictionary<string, object>>();

            public GameRecord(GameController game, EPlayerId human, LiveGame live, string directory, SearchSettings settings,
                              Dictionary<AIPlayer, Seat> seats, PracticeEmotes emotes, Profiles.Look look, Action<string> log, ArenaMatch.Game arena,
                              CasualMatch.Game casual)
            {
                m_Arena = arena;
                m_Casual = casual;
                m_Emotes = emotes;
                m_Look = look;
                m_Game = game;
                m_Human = human;
                m_Live = live;
                m_Settings = settings;
                m_Seats = seats;
                m_Log = log;
                m_Directory = directory;
                Directory.CreateDirectory(directory);
                m_Name = m_Started.ToString("yyyyMMdd-HHmmss") + "-" + live.Seed;
            }

            public string FileName => m_Name + ".json";

            public void Begin()
            {
                m_Game.EventManager.OnGameEnded.CoreEvent.AddListener(OnGameEnded);
                AnswerLog.Reset();
                AnswerLog.Logged += OnAnswer;
            }

            // Attacks on units, for measuring answers (AnswerLog).
            private void OnAnswer(Dictionary<string, object> entry)
            {
                lock (m_Answers)
                {
                    m_Answers.Add(entry);
                }
            }

            private void OnGameEnded(EPlayerId winner, EEndGameReason reason)
            {
                End(winner == EPlayerId.AllPlayers ? "draw" : winner.ToString(), reason.ToString());
            }

            public void Close(GameController game, string reason)
            {
                if (m_Game == game)
                {
                    End(null, reason);
                }
            }

            // Writes the record once. Winner: "P1", "P2", "draw", or null for
            // a game left without a result.
            public void End(string winner, string reason)
            {
                if (m_Ended)
                {
                    return;
                }
                m_Ended = true;
                AnswerLog.Logged -= OnAnswer;
                try
                {
                    Dictionary<string, object> game = Game(winner, reason);
                    string text = JsonConvert.SerializeObject(game, Formatting.Indented);
                    lock (this)
                    {
                        File.WriteAllText(Path.Combine(m_Directory, m_Name + ".json"), text);
                        m_Written = text;
                    }
                    File.AppendAllText(Path.Combine(m_Directory, "index.jsonl"), JsonConvert.SerializeObject(Index(game)) + "\n");
                }
                catch (Exception ex)
                {
                    m_Log("Could not record the Practice game: " + ex);
                }
            }

            // A field that arrives after the game's end (the arena post's
            // outcome), added to the record as End wrote it; from any thread.
            public void Add(string key, object value)
            {
                try
                {
                    lock (this)
                    {
                        if (m_Written == null)
                        {
                            m_Log($"Practice record {FileName}: {key} came before the record was written; not recorded");
                            return;
                        }
                        // Text stays text: "started" is not read as a date.
                        Newtonsoft.Json.Linq.JObject record;
                        using (JsonTextReader reader = new JsonTextReader(new StringReader(m_Written)) { DateParseHandling = DateParseHandling.None })
                        {
                            record = Newtonsoft.Json.Linq.JObject.Load(reader);
                        }
                        record[key] = Newtonsoft.Json.Linq.JToken.FromObject(value);
                        m_Written = record.ToString(Formatting.Indented);
                        File.WriteAllText(Path.Combine(m_Directory, m_Name + ".json"), m_Written);
                    }
                }
                catch (Exception ex)
                {
                    m_Log($"Could not add {key} to the Practice record {FileName}: " + ex);
                }
            }

            private Dictionary<string, object> Game(string winner, string reason)
            {
                GwentGameplay.Settings.BattleSettings settings = m_Game.GameInstance.Settings;
                Seat ai = m_Seats.Where(entry => entry.Key.CurrentGameController == m_Game).Select(entry => entry.Value).FirstOrDefault();
                Assembly build = typeof(PracticeAI).Assembly;
                Dictionary<string, object> search = SearchAgent(build);
                List<Dictionary<string, object>> answers;
                lock (m_Answers)
                {
                    answers = new List<Dictionary<string, object>>(m_Answers);
                }
                Dictionary<string, object> game = new Dictionary<string, object>
                {
                    ["schema"] = Schema,
                    ["kind"] = Casual.RecordKind(m_Arena != null, m_Casual != null),
                    ["file"] = m_Name + ".json",
                    ["started"] = m_Started.ToString("o"),
                    ["human"] = m_Human.ToString(),
                    ["ai"] = m_Game.PlayerManager.GetOpponentPlayerId(m_Human).ToString(),
                    ["seed"] = m_Live.Seed,
                    ["starting"] = settings.StartingPlayer.ToString(),
                    ["p1_deck"] = Deck(EPlayerId.P1),
                    ["p2_deck"] = Deck(EPlayerId.P2),
                    ["moves"] = m_Live.Moves.Select(entry => new Dictionary<string, object> { ["round"] = entry.Round, ["move"] = entry.Move }).ToList(),
                    ["winner"] = winner,
                    ["end_reason"] = reason,
                    ["round_scores"] = m_Game.RoundManager.Rounds.Where(round => round != null && round.Finished).Select(round => round.PlayerScores).ToList(),
                    ["round_winners"] = m_Game.RoundManager.Rounds.Where(round => round != null && round.Finished).Select(round => round.WinnerId.ToString()).ToList(),
                    ["tier"] = m_Tier,
                    ["deal"] = m_Arena != null ? DealModes.ArenaDeal : m_Deal,
                    // No seat yet: the search's entry, unless Configure replaced the seat.
                    ["agent"] = ai != null ? ai.Answerer.RecordAgent(search) : s_Options.SeatFactory == null ? search : null,
                    ["ai_decisions"] = ai?.Answerer.Stats,
                    ["ai_fallbacks"] = ai?.Fallbacks,
                    ["answers"] = answers,
                };
                // With emotes on: the persona and the taunts ("taunts").
                m_Emotes?.Record(game);
                // With profiles on: the AI seat's look.
                if (m_Look != null)
                {
                    game["opponent"] = m_Look.Record();
                }
                // With rivals on: the rival's id and the human's rating ("rival", "rating").
                m_Rival?.Record(game);
                // An arena match: the run before it and both drafts (both
                // dealt decks are p1_deck and p2_deck).
                if (m_Arena != null)
                {
                    game["arena"] = m_Arena.Record();
                }
                // A casual match: its search time and the battle asset's own intro setting.
                else if (m_Casual != null)
                {
                    game["casual"] = m_Casual.Record();
                }
                return game;
            }

            // The search's entry in the record ("agent").
            private Dictionary<string, object> SearchAgent(Assembly build)
            {
                return new Dictionary<string, object>
                {
                    ["build"] = build.ManifestModule.ModuleVersionId.ToString(),
                    ["spec"] = s_Options.Label,
                    ["iterations"] = m_Settings.Iterations,
                    ["time_budget_ms"] = m_Settings.TimeBudgetMs,
                    ["extend"] = m_Settings.Extend,
                    ["exploration"] = m_Settings.Exploration,
                    ["group_plays"] = m_Settings.GroupPlays,
                    ["no_early_pass"] = m_Settings.NoEarlyPass,
                    ["early_pass_hand"] = m_Settings.EarlyPassHand,
                    ["early_pass_margin"] = m_Settings.EarlyPassMargin,
                    ["no_resign"] = m_Settings.NoResign,
                    ["pass_to_win"] = m_Settings.PassToWin,
                    ["economy_tie_break"] = m_Settings.EconomyTieBreak,
                    ["two_round_horizon"] = m_Settings.TwoRoundHorizon,
                    ["search_random"] = m_Settings.SearchRandom,
                    ["tie_margin"] = m_Settings.TieMargin,
                    ["rollout_aim"] = m_Settings.RolloutAim,
                    ["opponent_exploration"] = m_Settings.OpponentExploration,
                    ["keep_premium"] = m_Settings.KeepPremium,
                    ["neighbour_slots"] = m_Settings.NeighbourSlots,
                    ["prior_temperature"] = m_Settings.PriorTemperature,
                    ["opponent_temperature"] = m_Settings.OpponentTemperature,
                    ["opponent_policy"] = m_Settings.OpponentPolicy == null ? null : m_Settings.OpponentPolicy.Name,
                    ["class_b_policy"] = m_Settings.ClassBPolicy == null ? null : m_Settings.ClassBPolicy.Name,
                    ["c_puct"] = m_Settings.CPuct,
                    ["dry_pass"] = m_Settings.DryPass,
                    ["margin"] = m_Settings.Margin,
                    ["threat_aware"] = m_Settings.ThreatAware,
                    ["policy_prior"] = m_Settings.Prior == null ? null : m_Settings.Prior.Name,
                    ["opponent_prior"] = m_Settings.OpponentPrior == null ? null : m_Settings.OpponentPrior.Name,
                    ["deck_state"] = s_Belief.KeepDeckState,
                    ["posterior_decks"] = s_Belief.PosteriorDecks,
                    ["shuffle_opponent_deck"] = s_Belief.ShuffleOpponentDeck,
                    ["clone_exact"] = m_Settings.CloneExact,
                    ["policy_pull"] = m_Settings.PolicyPull,
                    ["root_sample"] = m_Settings.RootSample,
                    ["early_stop"] = m_Settings.EarlyStop,
                    ["early_stop_shadow"] = m_Settings.EarlyStopShadow,
                    ["opponent_style"] = (s_Belief.OpponentStyle ? 1 : 0) | (m_Settings.OpponentStyle ? 2 : 0) | (m_Settings.OpponentAnswers ? 4 : 0) | (m_Settings.SelfPlayStyle ? 8 : 0),
                    ["workers"] = s_Workers == null ? 0 : s_Workers.Count,
                };
            }

            // One line per game for quick statistics.
            private static Dictionary<string, object> Index(Dictionary<string, object> game)
            {
                string human = (string)game["human"];
                Dictionary<string, object> mine = (Dictionary<string, object>)game[human == "P1" ? "p1_deck" : "p2_deck"];
                Dictionary<string, object> theirs = (Dictionary<string, object>)game[human == "P1" ? "p2_deck" : "p1_deck"];
                string winner = (string)game["winner"];
                Dictionary<string, object> row = new Dictionary<string, object>
                {
                    ["file"] = game["file"],
                    ["started"] = game["started"],
                    ["result"] = winner == null ? "abandoned" : winner == "draw" ? "draw" : winner == human ? "human" : "ai",
                    ["human_faction"] = mine["faction"],
                    ["human_leader"] = mine["leader"],
                    ["ai_faction"] = theirs["faction"],
                    ["ai_leader"] = theirs["leader"],
                    ["tier"] = game["tier"],
                    ["deal"] = game["deal"],
                    ["round_scores"] = game["round_scores"],
                    ["agent"] = game["agent"],
                };
                // Arena and casual rows say so; Practice rows keep their shape.
                if ((string)game["kind"] != Casual.PracticeKind)
                {
                    row["kind"] = game["kind"];
                }
                return row;
            }

            private Dictionary<string, object> Deck(EPlayerId id)
            {
                return DeckOf(m_Game, id);
            }
        }
    }
}

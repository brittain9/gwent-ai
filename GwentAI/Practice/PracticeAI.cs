using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using GameplayVisuals.Battle;
using GwentAI.Search;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using GwentGameplay.Settings;
using GwentGameplay.AI;
using GwentTools;
using GwentVisuals;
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
        private static string s_Dealt;
        // The local profile's name: a deck tagged with it (DeckSpec.Owner) is
        // never in the AI's prior when that profile plays.
        private static readonly string Human = Environment.GetEnvironmentVariable("GWENT_PLAYER") ?? "player";
        private static Belief s_Belief;
        // With GWENT_AI_ARENA=1: the belief for a drafted opponent
        // (Belief.ArenaDeck, no meta decks), and whether the current game is
        // an arena game (ArenaMatch).
        private static Belief s_ArenaBelief;
        private static SearchSettings s_ArenaSettings;
        private static List<DeckSpec> s_PracticePrior;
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
        private static List<string> s_WorkerEndpoints;
        private static HashSet<string> s_RankedDeckNames;
        private static List<DeckSpec> s_RankedPrior;
        private static Belief s_RankedBelief;
        private static SearchSettings s_BaseSettings;
        private static SearchSettings s_RankedSettings;
        private static WorkerSearch s_RankedWorkers;
        private static V2SearchTier s_SearchBudget;
        private static V2SearchTier s_ArenaBudget;
        private static PracticeOptions s_Options = new PracticeOptions();
        private const int DefaultThinkMs = 10000;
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
        private const bool NoEarlyPass = false;
        private const int EarlyPassHand = 7;
        private const bool KeepDeckState = true;
        private const bool NoResign = true;
        private const bool SearchRandom = true;
        private const bool PosteriorDecks = true;
        private const bool ShuffleOpponentDeck = true;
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
            List<string> workers = s_WorkerEndpoints = WorkerSearch.Endpoints();
            s_SearchBudget = V2SearchTiers.Current;
            s_Settings = s_Options.Settings ?? DefaultSettings();
            s_BaseSettings = s_Settings.Clone();
            s_Tier = PracticeTier();
            Tiers.Apply(s_Tier, s_Settings, s_SearchBudget);
            string personality = Tiers.WearPersonality(s_Tier);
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
            List<DeckSpec> prior = s_PracticePrior = s_Options.NoMeta ? new List<DeckSpec>() : s_Roster.Prior(Human);
            s_Belief = s_Options.Belief != null ? s_Options.Belief(prior) : DefaultBelief(prior);
            if (workers.Count > 0)
            {
                s_Workers = new WorkerSearch(workers, s_Settings, s_Belief, log, ranked: false,
                    tier: s_SearchBudget, tierLabel: PracticeTierLabel(s_Tier, s_SearchBudget));
            }
            // The start line before any patch, so nothing after the seat's
            // patches can fail.
            string start;
            if (s_Options.SeatLabel != null)
            {
                start = $"Practice AI: {s_Options.SeatLabel}; {s_Roster.Count} roster decks ({(s_RosterDecks ? "AI decks drawn from them" : "client Practice decks")}); " +
                        $"games recorded to {s_GamesDir ?? "(nowhere)"}" +
                        Tiers.Describe(s_Tier, s_Settings, personality) + DealModes.Describe(DealModes.Current);
            }
            else
            {
                string tierNote = s_Tier != null ? $", difficulty {s_Tier.Name}" : "";
                string personalityNote = personality != null ? $", personality {personality}" : "";
                start = $"Practice AI: neural search, budget {s_SearchBudget.Label} ({s_SearchBudget.Worlds}w x {s_SearchBudget.IterationsPerWorld}i){tierNote}{personalityNote}; " +
                        $"{s_Roster.Count} roster decks ({(s_RosterDecks ? "AI decks drawn from them" : "client Practice decks")}); " +
                        $"games recorded to {s_GamesDir ?? "(nowhere)"}; " +
                        (workers.Count > 0 ? $"worker ({string.Join(", ", workers.ToArray())})" : "no worker configured") +
                        DealModes.Describe(DealModes.Current);
            }
            if (ArenaMatch.Enabled)
            {
                // A failed arena install must not take the search patches
                // below down with it: Practice then plays without arena.
                try
                {
                    s_ArenaSettings = s_BaseSettings.Clone();
                    s_ArenaBudget = s_SearchBudget;
                    s_ArenaSettings.Iterations = s_ArenaBudget.Iterations;
                    s_ArenaSettings.Extend = 1;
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
                        s_ArenaWorkers = new WorkerSearch(workers, s_ArenaSettings, s_ArenaBelief, log, ranked: false,
                            tier: s_ArenaBudget, tierLabel: s_ArenaBudget.Name);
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
            if (LocalProgression.Enabled)
            {
                try
                {
                    s_RankedDeckNames = Roster.RankedDeckNames(Resource(assembly, "decks/development-folds.json"));
                }
                catch (Exception ex)
                {
                    s_RankedDeckNames = new HashSet<string>(StringComparer.Ordinal);
                    log("Ranked: development roster unavailable, using local client decks: " + ex);
                }
                s_RankedPrior = s_Options.NoMeta ? new List<DeckSpec>() : s_Roster.RankedPrior(Human, s_RankedDeckNames);
                s_RankedBelief = DefaultBelief(s_RankedPrior);
            }
            // Local matchmaking and the good-game exchange are independent
            // of the search used in the Practice menu.
            if (Casual.Enabled || LocalProgression.Enabled)
            {
                try
                {
                    CasualMatch.Install(harmony, log);
                }
                catch (Exception ex)
                {
                    log("Local matchmaking could not be installed: " + ex);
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
            MethodBase factory = AccessTools.Method(typeof(BattleSetupFactory), nameof(BattleSetupFactory.CreateVsAI));
            MethodInfo enter = AccessTools.Method(typeof(PracticeAI), nameof(CreateVsAIPrefix));
            MethodInfo leave = AccessTools.Method(typeof(PracticeAI), nameof(CreateVsAIFinalizer));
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
                harmony.Patch(factory, prefix: new HarmonyMethod(enter), finalizer: new HarmonyMethod(leave));
                harmony.Patch(originals[0], prefix: new HarmonyMethod(patches[0]));
                applied++;
                harmony.Patch(originals[1], prefix: new HarmonyMethod(patches[1]));
                applied++;
                harmony.Patch(originals[2], postfix: new HarmonyMethod(patches[2]));
            }
            catch (Exception)
            {
                harmony.Unpatch(factory, enter);
                harmony.Unpatch(factory, leave);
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

        private static void CreateVsAIPrefix(BattleDefinition definition, out bool? __state)
        {
            // If the client cannot provide its Practice asset list, leave the
            // battle to its own AI rather than alter a potentially scripted one.
            __state = PracticeBattleScope.Enter(false);
            try
            {
                BattleDefinitionHolder holder = ASingleton<BattleDefinitionHolder>.Instance;
                bool scripted = definition != null && (definition.BattleType == BattleDefinition.EBattleType.Challenges ||
                                                       definition.BattleType == BattleDefinition.EBattleType.HolidayEvent);
                bool eligible = PracticeBattleScope.IsPracticeAsset(definition, holder == null ? null : holder.PracticeBattles, scripted);
                PracticeBattleScope.Enter(eligible);
            }
            catch (Exception ex)
            {
                s_Log("Practice AI: could not identify the battle; leaving it to the client: " + ex.Message);
            }
        }

        private static Exception CreateVsAIFinalizer(Exception __exception, bool? __state)
        {
            PracticeBattleScope.Leave(__state);
            return __exception;
        }

        public static SearchSettings DefaultSettings()
        {
            return new SearchSettings
            {
                Iterations = V2SearchTiers.Current.Iterations,
                TimeBudgetMs = DefaultThinkMs,
                Extend = 1,
                MulliganScale = 1,
                NoEarlyPass = NoEarlyPass,
                EarlyPassHand = EarlyPassHand,
                EarlyPassMargin = -1,
                NoResign = NoResign,
                PassToWin = false,
                SearchRandom = SearchRandom,
                NeighbourSlots = NeighbourSlots,
            };
        }

        public static Belief DefaultBelief(List<DeckSpec> prior)
        {
            return new Belief(prior)
            {
                KeepDeckState = KeepDeckState,
                PosteriorDecks = PosteriorDecks,
                ShuffleOpponentDeck = ShuffleOpponentDeck,
            };
        }

        public static string Label => s_Options.Label;
        public static SearchSettings Settings => s_Settings;
        public static Tier Tier => s_Tier;
        public static Belief BeliefModel => s_Belief;
        public static ISearch Workers => s_Workers;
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

        // Each seat keeps the settings and worker context chosen for its match.
        private static Seat SeatOf(AIPlayer player)
        {
            if (!player.CurrentGameController.IsMainController || !PracticeBattleScope.Allows(player.CurrentGameController))
            {
                return null;
            }
            if (!s_Seats.TryGetValue(player, out Seat seat))
            {
                SearchSettings settings = s_RankedSettings ?? (s_ArenaGame ? s_ArenaSettings : s_Settings);
                WorkerSearch workers = s_RankedSettings != null ? s_RankedWorkers : s_ArenaGame ? s_ArenaWorkers : s_Workers;
                Belief belief = s_RankedSettings != null ? s_RankedBelief : s_ArenaGame ? s_ArenaBelief : s_Belief;
                IPracticeSeat answerer = s_RankedSettings == null && s_Options.SeatFactory != null
                    ? s_Options.SeatFactory(player)
                    : new FairSeat(new FairAgent(settings, belief, checkFairness: false, workers));
                seat = s_Seats[player] = new Seat(player, answerer, settings, workers, DefaultThinkMs);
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
            PracticeBattleScope.Remember(__instance);
            if (!PracticeBattleScope.Allows(__instance))
            {
                s_Record?.End(null, "Abandoned");
                s_Record = null;
                foreach (Seat left in s_Seats.Values) left.Leave();
                s_Seats.Clear();
                LiveGame.Current?.End();
                s_Emotes = null;
                s_Look = null;
                s_ArenaGame = false;
                s_RankedSettings = null;
                PracticeGoodGame.Clear();
                DevOverlay.EndMatch();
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
            // Local multiplayer also uses the same underlying Practice battle.
            CasualMatch.Game casual = CasualMatch.TakeNext();
            LocalProgression.Track(__instance, arena != null, casual);
            RankedOpponent ranked = arena == null && casual?.IsRanked == true ? RankedOpponent.ForRank(casual.PlayerRank) : null;
            if (casual != null)
            {
                __instance.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) => CasualMatch.RestoreIntro());
                s_Log(ranked == null
                    ? $"Casual game: searched {casual.SearchSeconds:0.0} s; the AI plays as in Practice"
                    : $"Ranked game at rank {casual.PlayerRank} against a {ranked.Name} opponent ({ranked.Iterations} sims)");
            }
            if (arena != null)
            {
                EPlayerId ai = __instance.PlayerManager.GetOpponentPlayerId(humanPlayerID);
                __instance.GameInstance.Settings.GetPlayerSettings(humanPlayerID).Deck = arena.HumanDeck;
                __instance.GameInstance.Settings.GetPlayerSettings(ai).Deck = arena.AiDeck.ToBattleDeck();
                s_Log($"Arena AI deck: {arena.AiDeck.Name}, {arena.AiDeck.Cards.Sum(card => card.Count)} cards");
            }
            else if (ranked != null)
            {
                s_Dealt = DealModes.DealRankedDeck(__instance, humanPlayerID, s_Roster, s_Random, Human, ranked, s_RankedDeckNames, s_Log);
            }
            else
            {
                // The AI's deck by the deal mode (DealModes), before the game
                // deals it.
                s_Dealt = DealModes.DealAiDeck(DealModes.Current, __instance, humanPlayerID, s_Roster, s_RosterDecks, s_Random, Human, s_Log);
            }
            // A game that never reached its end (left without a result) is
            // closed here: its record written as abandoned, its seat dropped.
            s_Record?.End(null, "Abandoned");
            foreach (Seat left in s_Seats.Values)
            {
                left.Leave();
            }
            s_Seats.Clear();
            RefreshPracticeDifficulty();
            RefreshArenaBudget();
            s_RankedSettings = ranked == null ? null : RankedSettings(ranked);
            if (ranked != null && s_WorkerEndpoints.Count > 0)
            {
                if (s_RankedWorkers == null)
                {
                    s_RankedWorkers = new WorkerSearch(s_WorkerEndpoints, s_RankedSettings, s_RankedBelief, s_Log,
                        ranked: true, tier: V2SearchTiers.Default, tierLabel: ranked.Name);
                }
                else
                {
                    s_RankedWorkers.UpdateSettings(s_RankedSettings, V2SearchTiers.Default, ranked.Name);
                }
            }
            LiveGame live = LiveGame.Begin(__instance, seed);
            EPlayerId aiSeat = __instance.PlayerManager.GetOpponentPlayerId(humanPlayerID);
            string aiDeckName = __instance.GameInstance.Settings.GetPlayerSettings(aiSeat).Deck?.Name;
            DevOverlay.BeginMatch("Gwent AI", OverlayTierLabel(arena != null, ranked), aiDeckName);
            __instance.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) => DevOverlay.EndMatch());
            // Before the record, whose game-end listener then sees the last taunt.
            s_Emotes = PracticeEmotes.Begin(__instance, humanPlayerID, seed, s_Log);
            // Before the board is built, which shows the look.
            s_Look = PracticeProfiles.Apply(__instance, humanPlayerID, seed, s_Log, force: casual != null);
            if (s_GamesDir != null)
            {
                s_Record = new GameRecord(__instance, humanPlayerID, live, s_GamesDir, s_RankedSettings ?? (s_ArenaGame ? s_ArenaSettings : s_Settings),
                    s_Seats, s_Emotes, s_Look, s_Log, arena, casual, ranked);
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

        // Plain desktop sessions start on Hard. Headless searches can supply a
        // complete budget without selecting a tier.
        private static Tier PracticeTier() =>
            Tiers.Current ?? (string.IsNullOrEmpty(ModSettings.EnabledPlaytestFile) ? null : Tiers.Hard);

        private static string PracticeTierLabel(Tier tier, V2SearchTier budget)
        {
            if (tier == Tiers.Easy)
            {
                return Tiers.Easy.Name;
            }
            if (tier == Tiers.Medium)
            {
                return Tiers.Medium.Name;
            }
            return (budget ?? V2SearchTiers.Default).Name;
        }

        private static string OverlayTierLabel(bool isArena, RankedOpponent ranked)
        {
            if (ranked != null)
            {
                return $"{ranked.Name}/{ranked.Iterations}";
            }
            V2SearchTier activeBudget = isArena ? (s_ArenaBudget ?? V2SearchTiers.Current) : (s_SearchBudget ?? V2SearchTiers.Current);
            if (isArena)
            {
                return activeBudget.Name;
            }
            if (s_Tier == Tiers.Easy)
            {
                return "Easy/128";
            }
            if (s_Tier == Tiers.Medium)
            {
                return $"Med/{Math.Min(512, activeBudget.Iterations)}";
            }
            return activeBudget.Name;
        }

        private static void RefreshPracticeDifficulty()
        {
            Tier tier = PracticeTier();
            V2SearchTier budget = V2SearchTiers.Current;
            if (tier == s_Tier && budget == s_SearchBudget)
            {
                return;
            }

            SearchSettings settings = s_BaseSettings.Clone();
            Tiers.Apply(tier, settings, budget);
            string tierLabel = PracticeTierLabel(tier, budget);
            if (s_Workers != null)
            {
                s_Workers.UpdateSettings(settings, budget, tierLabel);
            }
            else if (s_WorkerEndpoints.Count > 0)
            {
                s_Workers = new WorkerSearch(s_WorkerEndpoints, settings, s_Belief, s_Log, ranked: false,
                    tier: budget, tierLabel: tierLabel);
            }
            s_Settings = settings;
            s_Tier = tier;
            s_SearchBudget = budget;
        }

        private static void RefreshArenaBudget()
        {
            if (s_ArenaSettings == null)
            {
                return;
            }
            V2SearchTier budget = V2SearchTiers.Current;
            if (budget == s_ArenaBudget && s_ArenaSettings.Iterations == budget.Iterations)
            {
                return;
            }
            SearchSettings settings = s_ArenaSettings.Clone();
            settings.Iterations = budget.Iterations;
            settings.Extend = 1;
            s_ArenaSettings = settings;
            s_ArenaBudget = budget;
            s_ArenaWorkers?.UpdateSettings(settings, budget, budget.Name);
        }

        private static SearchSettings RankedSettings(RankedOpponent opponent)
        {
            SearchSettings settings = s_BaseSettings.Clone();
            settings.TimeBudgetMs = DefaultThinkMs;
            settings.Iterations = opponent.Iterations;
            settings.MulliganScale = RankedOpponent.MulliganScale;
            settings.Extend = 1;
            settings.Oracle = settings.HandOracle = settings.ListOracle = false;
            return settings;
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
            private readonly SearchSettings m_Settings;
            private readonly WorkerSearch m_Workers;
            private readonly int m_ThinkMs;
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

            public Seat(AIPlayer player, IPracticeSeat answerer, SearchSettings settings, WorkerSearch workers, int thinkMs)
            {
                m_Player = player;
                m_Settings = settings;
                m_Workers = workers;
                m_ThinkMs = thinkMs;
                Answerer = answerer;
                player.CurrentGameController.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) =>
                {
                    Finished = true;
                    if (Busy)
                    {
                        m_Workers?.CancelCurrent();
                    }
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
                m_Workers?.CancelCurrent();
                DevOverlay.EndMatch();
                Answerer.Left();
            }

            private class Job
            {
                public ARequestAction Request;
                public readonly Stopwatch Clock = Stopwatch.StartNew();
                public TimeSpan ThinkTime;
                // A personality has shaped ThinkTime (PracticeEmotes.Pause).
                public bool Paced;
                public int StatsBefore;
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
                            m_Job.Clock.Elapsed, m_Job.ThinkTime, m_ThinkMs, m_Settings.Extend, nonStacking: true);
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
                if (m_Workers != null)
                {
                    m_Workers.MoveCount = LiveGame.Current?.Moves.Count;
                }
                Playout snapshot;
                ARequestAction copy;
                Player seat;
                try
                {
                    snapshot = Playout.Clone(live, (players, id) => new Player(players, id));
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
                int statsBefore = Answerer.Stats?.Count ?? 0;
                Job job = m_Job = new Job { Request = request, ThinkTime = ThinkTime(request), StatsBefore = statsBefore };
                DevOverlay.SearchStarted();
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
                    DevOverlay.SearchIdle();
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
                List<DecisionStat> allStats = Answerer.Stats;
                PublishOverlayStats(request, allStats, job.StatsBefore);
                DecisionStat last = allStats?.LastOrDefault();
                if (!m_ReportedStall && last != null && last.Stall != null)
                {
                    m_ReportedStall = true;
                    s_Log($"Practice AI: {last.Unfinished}/{last.Iterations} simulations did not finish; first: {last.Stall}");
                }
            }

            private static void PublishOverlayStats(ARequestAction request, List<DecisionStat> allStats, int statsBefore)
            {
                if (!DevOverlay.Enabled)
                {
                    return;
                }
                if (allStats == null || allStats.Count <= statsBefore)
                {
                    DevOverlay.SearchIdle();
                    return;
                }
                double totalMs = 0;
                DecisionStat primary = null;
                bool isPlay = request is RequestPlayCardAction;
                for (int i = statsBefore; i < allStats.Count; i++)
                {
                    DecisionStat stat = allStats[i];
                    totalMs += stat.Ms;
                    if (isPlay)
                    {
                        if (primary == null || (stat.Key != null && (stat.Key.StartsWith("card ", StringComparison.Ordinal) || stat.Key == "pass")))
                        {
                            if (primary == null || !(primary.Key != null && (primary.Key.StartsWith("card ", StringComparison.Ordinal) || primary.Key == "pass")))
                            {
                                primary = stat;
                            }
                        }
                    }
                    else
                    {
                        primary = stat;
                    }
                }
                if (primary == null)
                {
                    DevOverlay.SearchIdle();
                    return;
                }
                double winProb = primary.BestVisits > 0 ? primary.BestMean : primary.Value;
                string bestLabel = null, secondLabel = null;
                double? bestQ = null, secondQ = null;
                if (primary.RootVisits != null && primary.RootVisits.Count > 0)
                {
                    object[] first = primary.RootVisits[0];
                    if (first != null && first.Length >= 3)
                    {
                        bestLabel = DevOverlay.FormatActionKey(first[0] as string);
                        bestQ = Convert.ToDouble(first[2], System.Globalization.CultureInfo.InvariantCulture);
                    }
                    if (primary.RootVisits.Count > 1)
                    {
                        object[] second = primary.RootVisits[1];
                        if (second != null && second.Length >= 3)
                        {
                            secondLabel = DevOverlay.FormatActionKey(second[0] as string);
                            secondQ = Convert.ToDouble(second[2], System.Globalization.CultureInfo.InvariantCulture);
                        }
                    }
                }
                DevOverlay.SearchFinished(totalMs, winProb, bestLabel, bestQ, secondLabel, secondQ);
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
                    if (step.Move.EndsResponse || !FairAgent.IsMultiStep(request))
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
            // The local Casual or Ranked match, or null.
            private readonly CasualMatch.Game m_Casual;
            private readonly RankedOpponent m_Ranked;
            private readonly DateTime m_Started = DateTime.UtcNow;
            // The tier and the deal of the game this record began with
            // (Tiers.RecordName, DealModes): taken when the game starts, so a
            // record closed at the next game's start keeps its own.
            private readonly string m_Tier;
            private readonly string m_Deal = s_Dealt;
            private bool m_Ended;
            // The record's text as End wrote it, for Add; null before.
            private string m_Written;
            private readonly List<Dictionary<string, object>> m_Answers = new List<Dictionary<string, object>>();

            public GameRecord(GameController game, EPlayerId human, LiveGame live, string directory, SearchSettings settings,
                              Dictionary<AIPlayer, Seat> seats, PracticeEmotes emotes, Profiles.Look look, Action<string> log, ArenaMatch.Game arena,
                              CasualMatch.Game casual, RankedOpponent ranked)
            {
                m_Arena = arena;
                m_Casual = casual;
                m_Ranked = ranked;
                m_Tier = ranked?.Name ?? Tiers.RecordName(arena == null ? s_Tier : null);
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
                    ["kind"] = Casual.RecordKind(m_Arena != null, m_Casual != null, ranked: m_Ranked != null),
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
                    ["agent"] = ai != null ? ai.Answerer.RecordAgent(search) : s_Options.SeatFactory == null || m_Ranked != null ? search : null,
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
                // An arena match: the run before it and both drafts (both
                // dealt decks are p1_deck and p2_deck).
                if (m_Arena != null)
                {
                    game["arena"] = m_Arena.Record();
                }
                // A local multiplayer match's matchmaking and rank information.
                else if (m_Casual != null)
                {
                    game[m_Ranked != null ? Casual.RankedKind : Casual.CasualKind] = m_Casual.Record();
                }
                return game;
            }

            // The search's entry in the record ("agent").
            private Dictionary<string, object> SearchAgent(Assembly build)
            {
                WorkerSearch workers = m_Ranked != null ? s_RankedWorkers : m_Arena != null ? s_ArenaWorkers : s_Workers;
                WorkerSearch activeWorkers = m_Arena != null ? s_ArenaWorkers : workers;
                var agent = new Dictionary<string, object>
                {
                    ["build"] = build.ManifestModule.ModuleVersionId.ToString(),
                    ["backend"] = "onnx",
                    ["search_tier"] = activeWorkers?.SearchTierName ?? V2SearchTiers.Current.Name,
                    ["iterations"] = m_Settings.Iterations,
                    ["worlds"] = activeWorkers?.SearchWorlds ?? V2SearchTiers.Current.Worlds,
                    ["c_scale"] = activeWorkers?.SearchCScale ?? V2SearchTiers.Current.CScale,
                    ["group_plays"] = m_Settings.GroupPlays,
                    ["neighbour_slots"] = m_Settings.NeighbourSlots,
                    ["no_early_pass"] = m_Settings.NoEarlyPass,
                    ["early_pass_hand"] = m_Settings.EarlyPassHand,
                    ["no_resign"] = m_Settings.NoResign,
                    ["workers"] = workers?.Count ?? 0,
                };
                if (m_Ranked != null)
                {
                    agent["mulligan_scale"] = m_Settings.MulliganScale;
                }
                return agent;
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

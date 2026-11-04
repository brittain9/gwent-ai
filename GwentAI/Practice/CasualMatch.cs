using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using GameplayVisuals.Battle;
using GwentGameplay.Settings;
using GwentUnity;
using GwentVisuals;
using HarmonyLib;
using RedTools;

namespace GwentAI.Practice
{
    // Casual mode against the fair search (GWENT_AI_CASUAL=1; off by default,
    // and then nothing here is patched). Rules: Casual.
    //
    // The multiplayer menu's Casual pane runs as shipped (deck pick, "deck
    // ready", Start) until matchmaking: AppMatchSetupState enters the
    // matchmaking state with game type quick, whose OnEnterState shows the
    // "searching" parchment with its cancel button and calls CheckForUpdate.
    // In place of the networked search this leaves the state in
    // Initializing, where the client's own cancel takes its clean branch,
    // and waits a drawn, human-like time (Update, each frame). Then it builds
    // a single-player battle the way arena does (ArenaMatch.StartLocal) with
    // the human's active deck, and reports the match found through the
    // client's own FoundMatchEnded: the found-match sound, then OnMatchFound,
    // which AppMatchSetupState answers exactly as for Practice
    // (HandleMatchFound, OnDeckPicked, the match state).
    //
    // BattleSetupFactory.Create calls GameController.SetupHumanVsAI at once,
    // so PracticeAI's postfix takes the pending game (TakeNext): the look is
    // applied even with GWENT_AI_PROFILES off (a casual opponent looks like a
    // player), and the record's kind is casual. The battle asset is shared
    // with Practice; its ShowIntro is set for the casual game (a networked
    // battle shows the intro panel) and restored when the game ends or the
    // next game starts.
    //
    // A start that fails puts the state back to Initializing and runs the
    // client's own CheckForUpdate: the stock networked search, which the
    // player cancels with B. Arena's own prefix on the same method acts only
    // for game type arena.
    internal static class CasualMatch
    {
        // The pending casual game the next SetupHumanVsAI plays.
        public sealed class Game
        {
            public double SearchSeconds;
            // The battle asset's own ShowIntro, before the casual game set it.
            public bool AssetShowIntro;

            // The game record's "casual" entry.
            public Dictionary<string, object> Record()
            {
                return new Dictionary<string, object>
                {
                    ["search_s"] = Math.Round(SearchSeconds, 2),
                    ["asset_show_intro"] = AssetShowIntro,
                };
            }
        }

        private sealed class Search
        {
            public BaseMatchmakingState State;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public double Seconds;
        }

        private static Action<string> s_Log;
        private static bool s_Installed;
        // Set once Practice's seat patches are in (Activate): before that, or
        // when they failed, the Casual pane searches as the client does.
        private static bool s_Active;
        private static Search s_Search;
        private static Game s_Next;
        // The asset settings whose ShowIntro the casual game changed, and the value to restore.
        private static BattleSettings s_IntroSettings;
        private static bool s_IntroValue;
        // Set while the client's own CheckForUpdate runs after a failed start.
        private static bool s_Stock;
        private static readonly Random s_Random = new Random();
        private static PropertyInfo s_CurrentState;
        private static FieldInfo s_IsStateActive;
        private static MethodInfo s_FoundMatchEnded;
        private static MethodInfo s_CheckForUpdate;

        public static void Install(HarmonyLib.Harmony harmony, Action<string> log)
        {
            s_Log = log;
            // Every member the start needs, here: a missing one fails the
            // install (Practice plays on), not a match.
            s_CurrentState = Require(AccessTools.Property(typeof(BaseMatchmakingState), nameof(BaseMatchmakingState.CurrentState)), "BaseMatchmakingState.CurrentState");
            s_IsStateActive = Require(AccessTools.Field(typeof(BaseApplicationState), "IsStateActive"), "BaseApplicationState.IsStateActive");
            s_FoundMatchEnded = Require(AccessTools.Method(typeof(BaseMatchmakingState), "FoundMatchEnded"), "BaseMatchmakingState.FoundMatchEnded");
            s_CheckForUpdate = Require(AccessTools.Method(typeof(BaseMatchmakingState), "CheckForUpdate"), "BaseMatchmakingState.CheckForUpdate");
            harmony.Patch(s_CheckForUpdate, prefix: new HarmonyMethod(typeof(CasualMatch), nameof(CheckForUpdatePrefix)));
            s_Installed = true;
            log($"Casual: on; Casual matches are played against the fair search here, after a {Casual.MinSearchSeconds}-{Casual.MaxSearchSeconds} s search (median {Casual.MedianSearchSeconds} s)");
        }

        // Practice installed its seat patches, so a casual battle reaches the
        // search (PracticeAI.Install, last).
        public static void Activate()
        {
            s_Active = s_Installed;
        }

        private static T Require<T>(T member, string name) where T : MemberInfo
        {
            return member ?? throw new MissingMemberException("Casual: the client has no " + name);
        }

        // Casual matchmaking: a local game after a wait, in place of the GOG search.
        private static bool CheckForUpdatePrefix(BaseMatchmakingState __instance, bool __runOriginal)
        {
            // EGameType.quick by name, as ArenaMatch reads arena.
            if (!__runOriginal || !s_Active || s_Stock || __instance.GameType.ToString() != "quick")
            {
                return true;
            }
            try
            {
                double seconds;
                lock (s_Random)
                {
                    seconds = Casual.SearchSeconds(s_Random.NextDouble(), s_Random.NextDouble());
                }
                s_Search = new Search { State = __instance, Seconds = seconds };
                s_Log($"Casual match: searching for {seconds:0.0} s (cancel with B)");
                return false;
            }
            catch (Exception ex)
            {
                s_Search = null;
                s_Log("Casual: could not start the search; the client's own matchmaking runs (cancel it with B): " + ex);
                return true;
            }
        }

        // Each frame, on the main thread (PracticeAI.Update).
        public static void Update()
        {
            Search search = s_Search;
            if (search == null)
            {
                return;
            }
            BaseMatchmakingState state = search.State;
            Casual.Step step;
            try
            {
                bool initializing = state.CurrentState == BaseMatchmakingState.MatchmakingState.Initializing;
                bool active = (bool)s_IsStateActive.GetValue(state);
                step = Casual.Next(initializing, active, search.Clock.Elapsed.TotalSeconds, search.Seconds);
            }
            catch (Exception ex)
            {
                s_Search = null;
                s_Log("Casual: the search could not be read; no local game starts: " + ex);
                return;
            }
            if (step == Casual.Step.Wait)
            {
                return;
            }
            s_Search = null;
            if (step == Casual.Step.Drop)
            {
                s_Log($"Casual match: search left after {search.Clock.Elapsed.TotalSeconds:0.0} s; no game");
                return;
            }
            try
            {
                StartLocal(state, search.Seconds);
            }
            catch (Exception ex)
            {
                s_Next = null;
                RestoreIntro();
                s_Log("Casual: could not start the local game; the client's own matchmaking runs (cancel it with B): " + ex);
                RunStock(state);
            }
        }

        private static void StartLocal(BaseMatchmakingState matchmaking, double seconds)
        {
            BattleDefinition battle = ASingleton<BattleDefinitionHolder>.Instance.GetRandomPracticeBattle();
            battle = BattleDefinitionFactory.Create(battle).SetPlayerInfoGOG().SetVanityCurrent();
            BattleDefinitionFactory.Create(battle).SetDeckCurrent();
            Game game = new Game { SearchSeconds = seconds, AssetShowIntro = battle.Settings.ShowIntro };
            RestoreIntro();
            s_IntroSettings = battle.Settings;
            s_IntroValue = battle.Settings.ShowIntro;
            battle.Settings.ShowIntro = true;
            s_Next = game;
            ASingleton<GwentApp>.Instance.SetBattle(BattleSetupFactory.Create(EGameplaySetupMode.SinglePlayer, battle));
            if (s_Next != null)
            {
                s_Next = null;
                throw new InvalidOperationException("the casual battle did not reach SetupHumanVsAI");
            }
            // Found, then the client's own end of a search: the found-match
            // sound, leaving to the game (its leave then keeps the battle),
            // OnMatchFound.
            s_CurrentState.SetValue(matchmaking, BaseMatchmakingState.MatchmakingState.Found, null);
            s_FoundMatchEnded.Invoke(matchmaking, null);
            s_Log($"Casual match: found after {seconds:0.0} s; the battle asset's ShowIntro was {game.AssetShowIntro}");
        }

        // The client's own search, after a failed start.
        private static void RunStock(BaseMatchmakingState state)
        {
            try
            {
                s_CurrentState.SetValue(state, BaseMatchmakingState.MatchmakingState.Initializing, null);
                s_Stock = true;
                s_CheckForUpdate.Invoke(state, null);
            }
            catch (Exception ex)
            {
                s_Log("Casual: the client's own matchmaking did not start either; leave with B: " + ex);
            }
            finally
            {
                s_Stock = false;
            }
        }

        // The pending casual game, once (PracticeAI's SetupHumanVsAI postfix);
        // null for any other game, whose start restores the asset's intro.
        public static Game TakeNext()
        {
            if (!s_Installed)
            {
                return null;
            }
            Game next = s_Next;
            s_Next = null;
            if (next == null)
            {
                RestoreIntro();
            }
            return next;
        }

        // The battle asset's ShowIntro as it was before the casual game.
        public static void RestoreIntro()
        {
            BattleSettings settings = s_IntroSettings;
            s_IntroSettings = null;
            if (settings != null)
            {
                settings.ShowIntro = s_IntroValue;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using DataAccessProvider;
using GameplayVisuals.Battle;
using GwentGameplay.Settings;
using GwentUnity;
using GwentVisuals;
using HarmonyLib;
using RedTools;

namespace GwentAI.Practice
{
    // Keep the native deck picker and cancellable search. Once the wait ends,
    // hand a local battle to the client's FoundMatchEnded transition.
    internal static class CasualMatch
    {
        // The pending local game the next SetupHumanVsAI plays.
        public sealed class Game
        {
            public double SearchSeconds;
            public bool AssetShowIntro;
            public ulong PlayerId;
            public int PlayerRank;

            public bool IsRanked => PlayerId != 0;

            public Dictionary<string, object> Record()
            {
                var record = new Dictionary<string, object>
                {
                    ["search_s"] = Math.Round(SearchSeconds, 2),
                    ["asset_show_intro"] = AssetShowIntro,
                };
                if (IsRanked)
                {
                    record["player_rank"] = PlayerRank;
                }
                return record;
            }
        }

        private sealed class Search
        {
            public BaseMatchmakingState State;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public double Seconds;
            public bool Ranked;
        }

        private static Action<string> s_Log;
        private static bool s_Installed;
        // Set once Practice's seat patches are in.
        private static bool s_Active;
        private static Search s_Search;
        private static Game s_Next;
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
            if (LocalProgression.Enabled)
            {
                harmony.Patch(AccessTools.Method(typeof(TitleBanner), nameof(TitleBanner.DisplayInformation)),
                    prefix: new HarmonyMethod(typeof(CasualMatch), nameof(RankedTitlePrefix)));
            }
            harmony.Patch(s_CheckForUpdate, prefix: new HarmonyMethod(typeof(CasualMatch), nameof(CheckForUpdatePrefix)));
            s_Installed = true;
            if (Casual.Enabled) log("Casual: local AI matchmaking enabled");
            if (LocalProgression.Enabled) log("Ranked: local AI matchmaking enabled");
        }

        // Practice installed its seat patches, so local battles reach the AI.
        public static void Activate()
        {
            s_Active = s_Installed;
        }

        private static T Require<T>(T member, string name) where T : MemberInfo
        {
            return member ?? throw new MissingMemberException("Local matchmaking: the client has no " + name);
        }

        private static void RankedTitlePrefix(ref string displayString, ref bool isLocalizationKey)
        {
            if (!s_Active || !LocalProgression.Enabled || !isLocalizationKey || displayString != "mainmenu_ranked_title") return;
            displayString = "Ranked vs AI";
            isLocalizationKey = false;
        }

        private static bool CheckForUpdatePrefix(BaseMatchmakingState __instance, bool __runOriginal)
        {
            bool ranked = __instance.GameType == EGameType.ranked;
            if (!__runOriginal || !s_Active || s_Stock
                || !Casual.IsLocalQueue(__instance.GameType.ToString(), Casual.Enabled, LocalProgression.Enabled))
            {
                return true;
            }
            try
            {
                double seconds = 0;
                if (!ranked)
                {
                    lock (s_Random)
                    {
                        seconds = Casual.SearchSeconds(s_Random.NextDouble(), s_Random.NextDouble());
                    }
                }
                s_Search = new Search { State = __instance, Seconds = seconds, Ranked = ranked };
                if (!ranked) s_Log($"Casual match: searching for {seconds:0.0} s (cancel with B)");
                return false;
            }
            catch (Exception ex)
            {
                s_Search = null;
                if (ranked)
                {
                    CancelRanked(__instance, ex);
                    return false;
                }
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
                if (search.Ranked) CancelRanked(state, ex);
                else s_Log("Casual: the search could not be read; no local game starts: " + ex);
                return;
            }
            if (step == Casual.Step.Wait)
            {
                return;
            }
            s_Search = null;
            if (step == Casual.Step.Drop)
            {
                s_Log($"{(search.Ranked ? "Ranked" : "Casual")} match: search left after {search.Clock.Elapsed.TotalSeconds:0.0} s");
                return;
            }
            try
            {
                StartLocal(search);
            }
            catch (Exception ex)
            {
                s_Next = null;
                RestoreIntro();
                if (search.Ranked) CancelRanked(state, ex);
                else
                {
                    s_Log("Casual: could not start the local game; the client's own matchmaking runs (cancel it with B): " + ex);
                    RunStock(state);
                }
            }
        }

        private static void StartLocal(Search search)
        {
            var game = new Game { SearchSeconds = search.Seconds };
            if (search.Ranked)
            {
                ProfileManager profile = Singleton<ProfileManager>.Instance;
                ulong user = profile.CurrentUser?.Id ?? 0;
                if (!(search.State is AppMatchmakingGOGState) || user == 0 || !profile.CanPlayRanked || !profile.IsUserInCurrentSeason)
                {
                    throw new InvalidOperationException("Ranked needs an active signed-in season profile");
                }
                game.PlayerId = user;
                // RankNumber is the client's zero-based rank icon index.
                game.PlayerRank = profile.CurrentSeasonUserRank.RankNumber + 1;
            }

            RestoreIntro();
            BattleDefinition battle = ASingleton<BattleDefinitionHolder>.Instance.GetRandomPracticeBattle();
            BattleDefinitionFactory.Create(battle).SetPlayerInfoGOG().SetVanityCurrent().SetDeckCurrent();
            game.AssetShowIntro = battle.Settings.ShowIntro;
            s_IntroSettings = battle.Settings;
            s_IntroValue = battle.Settings.ShowIntro;
            battle.Settings.ShowIntro = true;
            s_Next = game;
            ASingleton<GwentApp>.Instance.SetBattle(BattleSetupFactory.Create(EGameplaySetupMode.SinglePlayer, battle));
            if (s_Next != null)
            {
                s_Next = null;
                throw new InvalidOperationException("the local battle did not reach SetupHumanVsAI");
            }
            // Found, then the client's own end of a search: the found-match
            // sound, leaving to the game (its leave then keeps the battle),
            // OnMatchFound.
            s_CurrentState.SetValue(search.State, BaseMatchmakingState.MatchmakingState.Found, null);
            s_FoundMatchEnded.Invoke(search.State, null);
            s_Log($"{(game.IsRanked ? "Ranked" : "Casual")} match: found after {search.Seconds:0.0} s");
        }

        private static void CancelRanked(BaseMatchmakingState state, Exception error)
        {
            s_Log("Ranked: could not start the local AI match: " + error);
            try
            {
                if (!(bool)s_IsStateActive.GetValue(state)) return;
                s_CurrentState.SetValue(state, BaseMatchmakingState.MatchmakingState.Initializing, null);
                state.CancelMatchmaking();
                GwentUIManager.Instance.PopupManager.ShowAcceptPopup("Ranked", "Could not start a local AI match.",
                    titleIsLocKey: false, messageIsLocKey: false);
            }
            catch (Exception ex)
            {
                s_Log("Ranked: the search could not be cancelled: " + ex);
            }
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

        // Take the pending match once. Other starts restore the asset's intro.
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

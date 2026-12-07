using System;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using GameplayVisuals.Battle;
using GwentGameplay;
using GwentUnity;
using GwentVisuals;
using HarmonyLib;
using Newtonsoft.Json;
using RedTools;

namespace GwentAI.Practice
{
    // Report local results and feed game-scoped notifications into the stock outcome.
    internal static class LocalProgression
    {
        private static string s_Key;
        private static Action<string> s_Warn;
        private static MethodInfo s_CreateRewardsState;
        private static MethodInfo s_CreateExperienceState;
        private static MethodInfo s_CreateRankedState;
        private static MethodInfo s_NetworkInstance;
        private static MethodInfo s_IsOnline;
        private static MethodInfo s_MatchRewardManager;
        private static WeakReference s_ArenaController;
        private static WeakReference s_ReportedController;
        private static RankedMatch s_RankedMatch;
        private static Outcome s_Pending;

        public static bool Enabled { get; private set; }

        private sealed class RankedMatch
        {
            public WeakReference Controller;
            public ulong PlayerId;
            public MatchRewardData Rewards;
        }

        private sealed class Outcome
        {
            public AppGameOutcomeState State;
            public MatchRewardData Rewards;
            public DateTime WaitUntil;
        }

        // These modes also use Practice assets. Track their controllers so
        // that neither can accidentally be reported as a Practice result.
        public static void Track(GameController controller, bool arena, CasualMatch.Game local = null)
        {
            if (!Enabled) return;
            if (arena)
            {
                s_ArenaController = new WeakReference(controller);
                return;
            }
            if (local?.IsRanked != true) return;

            var ranked = new RankedMatch
            {
                Controller = new WeakReference(controller),
                PlayerId = local.PlayerId,
            };
            s_RankedMatch = ranked;
            controller.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) =>
            {
                try
                {
                    // Report at the engine's terminal event, even when the
                    // player leaves before the outcome screen finishes loading.
                    CompleteRanked(ranked, controller, winner, reason);
                }
                catch (Exception ex)
                {
                    s_Warn("GwentAI: local Ranked result could not be prepared. " + ex);
                }
            });
        }

        public static void Install(HarmonyLib.Harmony harmony, Action<string> warn)
        {
            s_Key = Environment.GetEnvironmentVariable("GWENT_LOCAL_PROGRESSION_KEY");
            if (string.IsNullOrEmpty(s_Key))
            {
                return;
            }
            s_Warn = warn;
            s_CreateRewardsState = FindOutcomeMethod("CreateRewardsState");
            s_CreateExperienceState = FindOutcomeMethod("CreateExperienceState");
            s_CreateRankedState = FindOutcomeMethod("CreateRankedState");
            // The game's global network manager is internal in this build.
            Type network = typeof(AppGameOutcomeState).Assembly.GetType("GwentUnity.GlobalNetworkManager", true);
            s_NetworkInstance = FindGetter(typeof(Singleton<>).MakeGenericType(network), "Instance");
            s_IsOnline = FindGetter(network, "IsOnline");
            s_MatchRewardManager = FindGetter(network, "MatchRewardManager");
            harmony.Patch(FindOutcomeMethod("SetupOutcomeScreenForRegularGame"),
                postfix: new HarmonyMethod(typeof(LocalProgression), nameof(SetupOutcomePostfix)));
            Enabled = true;
        }

        private static MethodInfo FindOutcomeMethod(string name)
        {
            return AccessTools.Method(typeof(AppGameOutcomeState), name)
                ?? throw new MissingMethodException(typeof(AppGameOutcomeState).FullName, name);
        }

        private static MethodInfo FindGetter(Type type, string name)
        {
            return AccessTools.PropertyGetter(type, name) ?? throw new MissingMemberException(type.FullName, name);
        }

        private static void SetupOutcomePostfix(AppGameOutcomeState __instance)
        {
            try
            {
                GameController game = __instance.GameController;
                if (game == null || __instance.GameLogId.HasValue || __instance.GameInstance.IsMultiplayer)
                {
                    return;
                }

                RankedMatch ranked = s_RankedMatch;
                if (ReferenceEquals(game, ranked?.Controller.Target))
                {
                    // The outcome and completion listeners can run in either order.
                    CompleteRanked(ranked, game, __instance.Winner, __instance.EndGameReason);
                    if (ranked.Rewards != null) ShowRewards(__instance, ranked.Rewards);
                    return;
                }

                if (ReferenceEquals(game, s_ReportedController?.Target) || __instance.EndGameReason != EEndGameReason.Normal)
                {
                    return;
                }
                BattleDefinition battle = __instance.BattleInstance.Definition;
                if (battle == null)
                {
                    return;
                }
                bool scripted = battle.BattleType == BattleDefinition.EBattleType.Challenges
                    || battle.BattleType == BattleDefinition.EBattleType.HolidayEvent;
                bool arena = battle.BattleType == BattleDefinition.EBattleType.Arena
                    || ReferenceEquals(game, s_ArenaController?.Target);
                BattleDefinition[] practice = ASingleton<BattleDefinitionHolder>.Instance?.PracticeBattles;
                if (!PracticeBattleScope.IsLocalProgressionBattle(battle, practice, scripted, arena))
                {
                    return;
                }
                MatchRewardData rewards = Submit(game, __instance.Winner);
                if (rewards != null)
                {
                    s_ReportedController = new WeakReference(game);
                    AwaitRewards(__instance, rewards);
                }
            }
            catch (Exception ex)
            {
                s_Warn("GwentAI: local player progression could not be prepared. " + ex);
            }
        }

        private static void CompleteRanked(RankedMatch ranked, GameController game, EPlayerId winner, EEndGameReason reason)
        {
            bool forfeit = reason == EEndGameReason.PlayerForfeit;
            if (ranked.Rewards != null || (reason != EEndGameReason.Normal && !forfeit)) return;
            if (winner != EPlayerId.P1 && winner != EPlayerId.P2 && winner != EPlayerId.AllPlayers) return;
            ranked.Rewards = Submit(game, winner, ranked.PlayerId, forfeit);
        }

        private static MatchRewardData Submit(GameController game, EPlayerId winner, ulong? rankedUserId = null, bool forfeit = false)
        {
            object network = s_NetworkInstance.Invoke(null, null);
            ulong user = Singleton<ProfileManager>.Instance.CurrentUser?.Id ?? 0;
            if (user == 0 || (rankedUserId.HasValue && rankedUserId.Value != user)
                || network == null || !(bool)s_IsOnline.Invoke(network, null))
            {
                return null;
            }

            EPlayerId human = game.PlayerManager.LocalPlayerId;
            // The beta engine grants both players a crown for a tied round.
            int roundsWon = game.PlayerManager.GetPlayer(human).Crowns;
            bool? won = winner == EPlayerId.AllPlayers ? (bool?)null : winner == human;
            // Keep local IDs out of the relay's short numeric game ID range.
            long gameId = (BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 8) & ((1L << 60) - 1)) | (1L << 60);
            var result = new LocalMatchResult(user, gameId, roundsWon, won, rankedUserId.HasValue, forfeit);
            byte[] payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(result));

            var manager = (MatchRewardManager)s_MatchRewardManager.Invoke(network, null);
            MatchRewardData rewards = manager.GetRewardDataForGameID((ulong)gameId, true);
            rewards.IsRanked = rankedUserId.HasValue;
            ThreadPool.QueueUserWorkItem(_ => Report(payload));
            return rewards;
        }

        private static void AwaitRewards(AppGameOutcomeState state, MatchRewardData rewards)
        {
            if (rewards == null) return;
            s_Pending = new Outcome
            {
                State = state,
                Rewards = rewards,
                WaitUntil = DateTime.UtcNow.AddSeconds(15),
            };
        }

        public static void Update()
        {
            Outcome pending = s_Pending;
            if (pending == null)
            {
                return;
            }
            AppGameOutcomeState state = pending.State;
            if (state.GameInstance == null || state.OutcomeMasterParent == null || DateTime.UtcNow > pending.WaitUntil)
            {
                s_Pending = null;
                return;
            }
            // Only show the stock tabs once their notifications have arrived.
            // A failed REST or broker call leaves the score screen usable.
            if (!pending.Rewards.MatchDataComplete)
            {
                return;
            }
            s_Pending = null;
            try
            {
                ShowRewards(state, pending.Rewards);
            }
            catch (Exception ex)
            {
                s_Warn("GwentAI: local player rewards could not be shown. " + ex);
            }
        }

        private static void ShowRewards(AppGameOutcomeState state, MatchRewardData rewards)
        {
            s_CreateRewardsState.Invoke(state, null);
            s_CreateExperienceState.Invoke(state, null);
            state.RewardState.SetMatchRewardData(rewards);
            state.LevelState.SetMatchRewardData(rewards);
            // Add Ranked tabs before the score screen creates its Continue
            // binding. The native waiting states then receive the reward pack.
            if (rewards.IsRanked)
            {
                s_CreateRankedState.Invoke(state, null);
                state.RankState.SetMatchRewardData(rewards, false);
            }
        }

        private static void Report(byte[] payload)
        {
            // Retry a transient transport error with the same ID. The backend
            // commits the ID alongside XP and crowns before it acknowledges.
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:8444/internal/local_game_finish");
                    request.Method = "POST";
                    request.Proxy = null;
                    request.AllowAutoRedirect = false;
                    request.Timeout = 5000;
                    request.ReadWriteTimeout = 5000;
                    request.ContentType = "application/json";
                    request.ContentLength = payload.Length;
                    request.Headers["X-Gwent-Local-Progression"] = s_Key;
                    using (var body = request.GetRequestStream())
                    {
                        body.Write(payload, 0, payload.Length);
                    }
                    using (request.GetResponse())
                    {
                        return;
                    }
                }
                catch (WebException ex)
                {
                    if (attempt >= 2 || ex.Response != null)
                    {
                        ex.Response?.Close();
                        s_Warn("GwentAI: local player progression could not be recorded. " + ex.Message);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    s_Warn("GwentAI: local player progression could not be recorded. " + ex.Message);
                    return;
                }
            }
        }
    }
}

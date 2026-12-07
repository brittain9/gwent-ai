using System;
using System.Diagnostics;
using System.Reflection;
using GwentGameplay;
using GwentUnity;
using HarmonyLib;

namespace GwentAI.Practice
{
    // The good-game exchange at the end screen of our local games (Practice,
    // arena, casual; GWENT_AI_GG=1; off by default, and then nothing here is
    // patched). Rules: GoodGames.
    //
    // The client offers "Send GG" only after a networked game whose services
    // closed it (AppGameOutcomeState.ProcessEndGameData), so a local game
    // never shows it. Here, when the end screen of the current local game
    // opens: the plan is drawn, the client's own button is bound
    // (BindGoodGameInput, public) when the client's own rule allows a GG
    // (m_IsGoodGamePossible, which GatherCombatResults set from
    // GameLogManagerHelper.IsGoodGameAllowed), and the AI's GG is a slide
    // toast with the GG icon and its name at the planned time (Update).
    //
    // The human's press in one of our games runs only its visible part (the
    // GG click event, which plays the sound; the button hides) and skips the
    // original: a local game has no game id to send, and the original's
    // GoodGameSent event counts towards a platform achievement (GgSentStat).
    // A press in any other game (a networked one) runs the client's own code.
    // A failure is logged once a game and leaves the end screen as it was.
    internal static class PracticeGoodGame
    {
        private sealed class Game
        {
            public GameController Controller;
            // The end screen showing this game, once it opened.
            public AppGameOutcomeState Outcome;
            public EPlayerId Ai;
            public int Seed;
            public EPlayerId? Winner;
            public string Name;
            public GoodGames.Exchange Exchange;
            public Action<string, object> Record;
            public bool ReportedFailure;
        }

        private static Action<string> s_Log;
        private static bool s_Installed;
        private static Game s_Current;
        private static readonly Stopwatch s_Clock = Stopwatch.StartNew();
        private static FieldInfo s_GoodGamePossible;
        private static FieldInfo s_GoodGameBound;
        private static FieldInfo s_IsStateActive;
        private static MethodInfo s_Unbind;

        private static double Now => s_Clock.Elapsed.TotalSeconds;

        public static void Clear() => s_Current = null;

        public static void Install(HarmonyLib.Harmony harmony, Action<string> log)
        {
            s_Log = log;
            s_GoodGamePossible = Require(AccessTools.Field(typeof(AppGameOutcomeState), "m_IsGoodGamePossible"), "m_IsGoodGamePossible");
            s_GoodGameBound = Require(AccessTools.Field(typeof(AppGameOutcomeState), "m_GoodGameBound"), "m_GoodGameBound");
            s_Unbind = Require(AccessTools.Method(typeof(AppGameOutcomeState), "UnBindGoodGameInput"), "UnBindGoodGameInput");
            s_IsStateActive = Require(AccessTools.Field(typeof(BaseApplicationState), "IsStateActive"), "BaseApplicationState.IsStateActive");
            MethodInfo enter = Require(AccessTools.Method(typeof(AppGameOutcomeState), nameof(AppGameOutcomeState.OnEnterState)), "OnEnterState");
            MethodInfo send = Require(AccessTools.Method(typeof(AppGameOutcomeState), "HandleSendGoodGame"), "HandleSendGoodGame");
            // The press first: alone it changes nothing (no game of ours has a
            // bound button), and with it in, no bound button can reach the
            // original's achievement event.
            harmony.Patch(send, prefix: new HarmonyMethod(typeof(PracticeGoodGame), nameof(SendGoodGamePrefix)));
            harmony.Patch(enter, postfix: new HarmonyMethod(typeof(PracticeGoodGame), nameof(OutcomeEnterPostfix)));
            s_Installed = true;
            log("Good game: on; the end screen of a local game offers Send GG, and the AI sends or answers one by its persona (no reward, no service call)");
        }

        // The persona whose GG habits this game follows: the game's
        // personality's look style (GWENT_AI_PERSONALITY's),
        // else the emote persona the look follows (PracticeEmotes.StyleFor).
        private static Emotes.Persona GoodGamePersona(GameController controller, int seed)
        {
            return PracticeEmotes.StyleFor(controller, seed);
        }

        private static T Require<T>(T member, string name) where T : MemberInfo
        {
            return member ?? throw new MissingMemberException("Good game: the client's end screen has no " + name);
        }

        // A new local game (PracticeAI's SetupHumanVsAI postfix); record adds
        // an entry to the game's record after its end.
        public static void Begin(GameController controller, EPlayerId human, int seed, Action<string, object> record)
        {
            if (!s_Installed)
            {
                return;
            }
            // The last game's exchange ends with a new game, whatever happens here.
            s_Current = null;
            try
            {
                Game game = new Game
                {
                    Controller = controller,
                    Ai = controller.PlayerManager.GetOpponentPlayerId(human),
                    Seed = seed,
                    Record = record,
                };
                controller.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) => game.Winner = winner);
                s_Current = game;
            }
            catch (Exception ex)
            {
                s_Log("Good game: not set up for this game (its end screen stays the client's): " + ex);
            }
        }

        private static void OutcomeEnterPostfix(AppGameOutcomeState __instance)
        {
            Game game = s_Current;
            if (game == null || game.Exchange != null || __instance.GameController != game.Controller)
            {
                return;
            }
            try
            {
                bool allowed = (bool)s_GoodGamePossible.GetValue(__instance);
                bool won = game.Winner == game.Ai;
                Emotes.Persona persona = GoodGamePersona(game.Controller, game.Seed);
                // Its gg in the game (an emote once the match was decided, or
                // the persona's at the game's end) is its one gg.
                bool said = PracticeEmotes.SaidGoodGame(game.Controller);
                game.Name = game.Controller.PlayerManager.GetPlayer(game.Ai)?.Info?.Name;
                game.Outcome = __instance;
                game.Exchange = new GoodGames.Exchange(GoodGames.Decide(game.Seed, persona, allowed, won, said));
                game.Exchange.Opened(Now);
                if (allowed)
                {
                    __instance.BindGoodGameInput();
                }
                GoodGames.Plan plan = game.Exchange.Plan;
                s_Log($"Good game: {(allowed ? "allowed" : "not allowed (round 1 unfinished or a seat played no card)")}; persona {persona}, " +
                      $"AI {(won ? "won" : "did not win")}; sends {(plan.Sends ? $"after {plan.SendSeconds:0.0} s" : said ? "no (it said gg in the game)" : "no")}, answers {(plan.Replies ? $"after {plan.ReplySeconds:0.0} s" : "no")}");
                Report(game);
            }
            catch (Exception ex)
            {
                Failed(game, ex);
            }
        }

        // The human's "Send GG" in one of our games: the visible part only.
        private static bool SendGoodGamePrefix(AppGameOutcomeState __instance)
        {
            Game game = s_Current;
            if (game == null || game.Exchange == null || __instance.GameController != game.Controller)
            {
                return true;
            }
            try
            {
                if (!(bool)s_GoodGameBound.GetValue(__instance))
                {
                    return false;
                }
                __instance.OutcomeMasterParent.OnGoodGameClicked.Invoke();
                s_Unbind.Invoke(__instance, null);
                game.Exchange.HumanSent(Now);
                s_Log("Good game: the human sent a GG");
                Report(game);
            }
            catch (Exception ex)
            {
                Failed(game, ex);
            }
            return false;
        }

        // Each frame, on the main thread (PracticeAI.Update).
        public static void Update()
        {
            Game game = s_Current;
            if (game?.Exchange == null)
            {
                return;
            }
            try
            {
                // The end screen closed: no GG in the main menu or the next game.
                if (!(bool)s_IsStateActive.GetValue(game.Outcome))
                {
                    s_Current = null;
                    if (game.Exchange.Close(Now))
                    {
                        s_Log("Good game: the end screen closed before the AI's GG; none sent");
                    }
                    Report(game);
                    return;
                }
                if (!game.Exchange.Due(Now))
                {
                    return;
                }
                string name = string.IsNullOrEmpty(game.Name) ? "Your opponent" : game.Name;
                GwentUIManager.Instance.NotificationManager.ShowSlideNotification(UINotificationData.EIcon.GoodGame, $"{name} sent you a GG",
                    string.Empty, UINotificationData.EPriority.Normal, messageIsLocKey: false);
                s_Log($"Good game: the AI sent a GG{(game.Exchange.AiAnswered ? " (an answer to the human's)" : "")}");
                Report(game);
            }
            catch (Exception ex)
            {
                Failed(game, ex);
            }
        }

        private static void Report(Game game)
        {
            game.Record?.Invoke("good_game", game.Exchange.Record());
        }

        private static void Failed(Game game, Exception ex)
        {
            if (!game.ReportedFailure)
            {
                game.ReportedFailure = true;
                s_Log("Good game failed (the end screen goes on as the client's): " + ex);
            }
        }
    }
}

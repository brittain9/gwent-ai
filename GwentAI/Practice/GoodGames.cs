using System;
using System.Collections.Generic;
using GwentAI.Search;

namespace GwentAI.Practice
{
    // The good-game exchange at the end screen, like a person's
    // (GWENT_AI_GG=1; off by default). In 2018 most players pressed "good
    // game" after a match; whether and when follows the emote persona and
    // the result: a sporting player always does, a tilter rarely after a
    // loss, a toxic one almost never. The human gets the client's own
    // "Send GG" button, and the AI may answer it.
    //
    // This class decides only: it reads plain numbers and never the client,
    // so its rules are tested without it (GwentAI.Tests/GoodGamesTests).
    // PracticeGoodGame is the client glue. The draws come from a SplitMix64
    // stream of their own, salted off the game's seed: never the game's, the
    // search's, the emotes' or the look's streams, so the AI's decisions are
    // the same with it on and off. A GG grants nothing: no currency, no
    // reward, no service call.
    public static class GoodGames
    {
        public const string Variable = "GWENT_AI_GG";

        public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

        public const ulong Salt = 0x676F6F6467616D31UL;

        // Seconds after the end screen opens before the AI's own GG, and
        // after the human's GG before the AI's answer.
        public const double MinSendSeconds = 1.5;
        public const double MaxSendSeconds = 6;
        public const double MinReplySeconds = 1;
        public const double MaxReplySeconds = 3.5;

        private sealed class Habit
        {
            public readonly double SendWon;
            public readonly double SendLost;
            public readonly double ReplyWon;
            public readonly double ReplyLost;

            public Habit(double sendWon, double sendLost, double replyWon, double replyLost)
            {
                SendWon = sendWon;
                SendLost = sendLost;
                ReplyWon = replyWon;
                ReplyLost = replyLost;
            }
        }

        // By Emotes.Persona; "lost" includes a draw. Chosen by hand, not measured.
        private static readonly Habit[] Habits =
        {
            //        send won, send lost, reply won, reply lost
            new Habit(0.30, 0.30, 0.70, 0.70), // silent: rarely first, often answers
            new Habit(0.85, 0.85, 0.95, 0.95), // quiet pro
            new Habit(0.95, 0.95, 1.00, 1.00), // sporting
            new Habit(0.80, 0.25, 0.70, 0.40), // sarcastic: a "gg" after a win
            new Habit(0.70, 0.90, 0.95, 0.95), // self-deprecating
            new Habit(0.70, 0.05, 0.80, 0.20), // tilter
            new Habit(0.90, 0.50, 0.90, 0.60), // showman
            new Habit(0.60, 0.60, 0.70, 0.70), // bluffer
            new Habit(0.10, 0.00, 0.15, 0.00), // toxic
        };

        public static double SendChance(Emotes.Persona persona, bool won)
        {
            Habit habit = Habits[(int)persona];
            return won ? habit.SendWon : habit.SendLost;
        }

        public static double ReplyChance(Emotes.Persona persona, bool won)
        {
            Habit habit = Habits[(int)persona];
            return won ? habit.ReplyWon : habit.ReplyLost;
        }

        // One game's plan. Allowed is the client's own rule (round 1 finished
        // and both seats played a card); without it nobody can GG.
        public sealed class Plan
        {
            public bool Allowed;
            public bool Won;
            public bool Sends;
            public double SendSeconds;
            public bool Replies;
            public double ReplySeconds;
            // The AI said gg in the game (PracticeEmotes.SaidGoodGame), so it
            // sends no GG of its own here; it still answers the human's.
            public bool SaidInGame;
        }

        // won: the AI won the game (a draw is not a win). saidInGame: the AI
        // already said "Well played" once the match was decided, or at its
        // end (PracticeEmotes.SaidGoodGame): one gg from it, not two.
        public static Plan Decide(int seed, Emotes.Persona persona, bool allowed, bool won, bool saidInGame = false)
        {
            SplitMix64 random = new SplitMix64(((ulong)(uint)seed << 32) ^ Salt);
            // Four draws whatever the outcome, so one choice never shifts another.
            double send = random.NextDouble();
            double sendAt = random.NextDouble();
            double reply = random.NextDouble();
            double replyAt = random.NextDouble();
            return new Plan
            {
                Allowed = allowed,
                Won = won,
                Sends = allowed && !saidInGame && send < SendChance(persona, won),
                SendSeconds = MinSendSeconds + sendAt * (MaxSendSeconds - MinSendSeconds),
                Replies = allowed && reply < ReplyChance(persona, won),
                ReplySeconds = MinReplySeconds + replyAt * (MaxReplySeconds - MinReplySeconds),
                SaidInGame = saidInGame,
            };
        }

        // The exchange at one end screen, on any clock in seconds. The AI
        // sends at most one GG: its own at the planned time, or an answer to
        // the human's, whichever comes first, and none once the end screen
        // has closed (Close).
        public sealed class Exchange
        {
            public readonly Plan Plan;
            private double m_Opened;
            private double? m_Due;
            // The due time is an answer to the human's GG, not the AI's own.
            private bool m_DueIsAnswer;
            public double? HumanSentAt { get; private set; }
            public double? AiSentAt { get; private set; }
            public double? ClosedAt { get; private set; }
            // The AI's GG answered the human's.
            public bool AiAnswered { get; private set; }

            public Exchange(Plan plan)
            {
                Plan = plan;
            }

            public void Opened(double now)
            {
                m_Opened = now;
                if (Plan.Sends)
                {
                    m_Due = now + Plan.SendSeconds;
                }
            }

            // The human pressed "Send GG"; once, while the end screen is open.
            public void HumanSent(double now)
            {
                if (HumanSentAt != null || ClosedAt != null || !Plan.Allowed)
                {
                    return;
                }
                HumanSentAt = now;
                if (AiSentAt == null && Plan.Replies && (m_Due == null || now + Plan.ReplySeconds < m_Due))
                {
                    m_Due = now + Plan.ReplySeconds;
                    m_DueIsAnswer = true;
                }
            }

            // The end screen closed: a GG still to come never comes (not in
            // the menu, not in the next game). True when one was pending.
            public bool Close(double now)
            {
                if (ClosedAt != null)
                {
                    return false;
                }
                ClosedAt = now;
                bool pending = AiSentAt == null && m_Due != null;
                m_Due = null;
                return pending;
            }

            // True once, when the AI's GG is due.
            public bool Due(double now)
            {
                if (AiSentAt != null || m_Due == null || now < m_Due)
                {
                    return false;
                }
                AiSentAt = now;
                AiAnswered = m_DueIsAnswer;
                return true;
            }

            // The game record's "good_game" entry; times in seconds after the
            // end screen opened.
            public Dictionary<string, object> Record()
            {
                return new Dictionary<string, object>
                {
                    ["allowed"] = Plan.Allowed,
                    ["ai_won"] = Plan.Won,
                    ["plan_sends"] = Plan.Sends,
                    ["plan_send_s"] = Math.Round(Plan.SendSeconds, 2),
                    ["plan_replies"] = Plan.Replies,
                    ["plan_reply_s"] = Math.Round(Plan.ReplySeconds, 2),
                    ["said_in_game"] = Plan.SaidInGame,
                    ["human_sent_s"] = HumanSentAt == null ? (double?)null : Math.Round(HumanSentAt.Value - m_Opened, 2),
                    ["ai_sent_s"] = AiSentAt == null ? (double?)null : Math.Round(AiSentAt.Value - m_Opened, 2),
                    ["ai_answered"] = AiAnswered,
                    ["closed_s"] = ClosedAt == null ? (double?)null : Math.Round(ClosedAt.Value - m_Opened, 2),
                };
            }
        }
    }
}

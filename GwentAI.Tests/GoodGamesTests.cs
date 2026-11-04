using System;
using System.Linq;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // The good-game exchange (GoodGames, PracticeGoodGame): who sends a GG,
    // when, and how the AI answers the human's.
    public class GoodGamesTests
    {
        private const int Seeds = 5000;

        private static Emotes.Persona[] Personas => (Emotes.Persona[])Enum.GetValues(typeof(Emotes.Persona));

        private static double SendShare(Emotes.Persona persona, bool won)
        {
            return Enumerable.Range(0, Seeds).Count(seed => GoodGames.Decide(seed, persona, allowed: true, won: won).Sends) / (double)Seeds;
        }

        [Fact]
        public void EveryPersonaHasAHabit()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                foreach (bool won in new[] { true, false })
                {
                    Assert.InRange(GoodGames.SendChance(persona, won), 0, 1);
                    Assert.InRange(GoodGames.ReplyChance(persona, won), 0, 1);
                }
            }
        }

        [Fact]
        public void TheSameSeedGivesTheSamePlan()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                for (int seed = 0; seed < 300; seed++)
                {
                    GoodGames.Plan a = GoodGames.Decide(seed, persona, true, seed % 2 == 0);
                    GoodGames.Plan b = GoodGames.Decide(seed, persona, true, seed % 2 == 0);
                    Assert.Equal((a.Sends, a.SendSeconds, a.Replies, a.ReplySeconds), (b.Sends, b.SendSeconds, b.Replies, b.ReplySeconds));
                }
            }
        }

        // One gg from the AI: after its gg in the game it sends none of its
        // own at the end screen, but answers the human's as before, and the
        // draws do not move.
        [Fact]
        public void AnAiThatSaidGgInTheGameSendsNoSecondButStillAnswers()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                for (int seed = 0; seed < 500; seed++)
                {
                    bool won = seed % 2 == 0;
                    GoodGames.Plan before = GoodGames.Decide(seed, persona, true, won);
                    GoodGames.Plan plan = GoodGames.Decide(seed, persona, true, won, saidInGame: true);
                    Assert.False(plan.Sends);
                    Assert.True(plan.SaidInGame);
                    Assert.False(before.SaidInGame);
                    Assert.Equal((before.SendSeconds, before.Replies, before.ReplySeconds), (plan.SendSeconds, plan.Replies, plan.ReplySeconds));
                    GoodGames.Exchange exchange = new GoodGames.Exchange(plan);
                    exchange.Opened(0);
                    Assert.False(exchange.Due(GoodGames.MaxSendSeconds + 1));
                }
            }
        }

        // The client's own rule: no GG before round 1 ends and both seats played a card.
        [Fact]
        public void NoGgWhenTheClientForbidsIt()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                for (int seed = 0; seed < 500; seed++)
                {
                    GoodGames.Plan plan = GoodGames.Decide(seed, persona, allowed: false, won: true);
                    Assert.False(plan.Sends);
                    Assert.False(plan.Replies);
                    GoodGames.Exchange exchange = new GoodGames.Exchange(plan);
                    exchange.Opened(0);
                    exchange.HumanSent(1);
                    Assert.False(exchange.Due(100));
                }
            }
        }

        [Fact]
        public void ThePersonaDecidesWhoIsGracious()
        {
            Assert.True(SendShare(Emotes.Persona.Sporting, won: false) > 0.9);
            Assert.True(SendShare(Emotes.Persona.Sporting, won: true) > 0.9);
            Assert.Equal(0, SendShare(Emotes.Persona.Toxic, won: false));
            Assert.True(SendShare(Emotes.Persona.Toxic, won: true) < 0.2);
            // A tilter after a loss is far less gracious than after a win.
            Assert.True(SendShare(Emotes.Persona.Tilter, won: true) - SendShare(Emotes.Persona.Tilter, won: false) > 0.5);
        }

        [Fact]
        public void DelaysAreHumanAndInsideTheirBounds()
        {
            for (int seed = 0; seed < Seeds; seed++)
            {
                GoodGames.Plan plan = GoodGames.Decide(seed, Emotes.Persona.QuietPro, true, true);
                Assert.InRange(plan.SendSeconds, GoodGames.MinSendSeconds, GoodGames.MaxSendSeconds);
                Assert.InRange(plan.ReplySeconds, GoodGames.MinReplySeconds, GoodGames.MaxReplySeconds);
            }
            Assert.True(GoodGames.MinSendSeconds >= 1, "never an instant GG");
        }

        private static GoodGames.Plan Plan(bool sends, double sendSeconds, bool replies, double replySeconds)
        {
            return new GoodGames.Plan { Allowed = true, Sends = sends, SendSeconds = sendSeconds, Replies = replies, ReplySeconds = replySeconds };
        }

        [Fact]
        public void TheAiSendsItsOwnGgOnceAtThePlannedTime()
        {
            GoodGames.Exchange exchange = new GoodGames.Exchange(Plan(true, 3, false, 2));
            exchange.Opened(10);
            Assert.False(exchange.Due(12.9));
            Assert.True(exchange.Due(13));
            Assert.False(exchange.Due(14));
            Assert.False(exchange.AiAnswered);
            Assert.Equal(3.0, exchange.Record()["ai_sent_s"]);
        }

        [Fact]
        public void TheAiAnswersTheHumansGgWhenItsPersonaWould()
        {
            GoodGames.Exchange answers = new GoodGames.Exchange(Plan(false, 3, true, 2));
            answers.Opened(0);
            Assert.False(answers.Due(50));
            answers.HumanSent(5);
            Assert.False(answers.Due(6.9));
            Assert.True(answers.Due(7));
            Assert.True(answers.AiAnswered);

            GoodGames.Exchange ignores = new GoodGames.Exchange(Plan(false, 3, false, 2));
            ignores.Opened(0);
            ignores.HumanSent(1);
            Assert.False(ignores.Due(100));
            Assert.Equal(1.0, ignores.Record()["human_sent_s"]);
            Assert.Null(ignores.Record()["ai_sent_s"]);
        }

        // Leaving the end screen ends the exchange: no GG shows in the menu or the next game.
        [Fact]
        public void NoGgAfterTheEndScreenCloses()
        {
            GoodGames.Exchange pending = new GoodGames.Exchange(Plan(true, 5, true, 1));
            pending.Opened(0);
            Assert.True(pending.Close(2));
            Assert.False(pending.Due(10));
            pending.HumanSent(11);
            Assert.False(pending.Due(20));
            Assert.Null(pending.Record()["human_sent_s"]);
            Assert.Equal(2.0, pending.Record()["closed_s"]);

            // A pending answer to the human's GG dies too.
            GoodGames.Exchange answer = new GoodGames.Exchange(Plan(false, 5, true, 3));
            answer.Opened(0);
            answer.HumanSent(1);
            Assert.True(answer.Close(2));
            Assert.False(answer.Due(10));

            // After the AI's GG, closing drops nothing.
            GoodGames.Exchange sent = new GoodGames.Exchange(Plan(true, 1, false, 1));
            sent.Opened(0);
            Assert.True(sent.Due(1));
            Assert.False(sent.Close(3));
            Assert.Equal(1.0, sent.Record()["ai_sent_s"]);
        }

        // A human GG before the AI's own makes the answer come sooner; never a second GG.
        [Fact]
        public void AnEarlyHumanGgBringsTheAnswerForwardAndNeverDoublesIt()
        {
            GoodGames.Exchange early = new GoodGames.Exchange(Plan(true, 5, true, 1));
            early.Opened(0);
            early.HumanSent(1);
            Assert.True(early.Due(2));
            Assert.True(early.AiAnswered);
            Assert.False(early.Due(5));

            // The answer would come after the AI's own GG: its own comes first.
            GoodGames.Exchange late = new GoodGames.Exchange(Plan(true, 2, true, 3));
            late.Opened(0);
            late.HumanSent(1);
            Assert.True(late.Due(2));
            Assert.False(late.AiAnswered);
            Assert.False(late.Due(4));

            // After the AI's GG the human's changes nothing but the record.
            GoodGames.Exchange after = new GoodGames.Exchange(Plan(true, 1, true, 1));
            after.Opened(0);
            Assert.True(after.Due(1));
            after.HumanSent(2);
            Assert.False(after.Due(10));
            Assert.Equal(2.0, after.Record()["human_sent_s"]);
        }
    }
}

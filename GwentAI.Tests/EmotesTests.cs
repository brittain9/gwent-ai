using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // The Practice opponent's taunts (Emotes, issues #15 and #28): the persona
    // from the game's seed, which line each persona sends at which moment and
    // how it reads, the arcs, and the cap, the cooldown and the mute.
    public class EmotesTests
    {
        private static Emotes.Moment Quiet(int round = 1)
        {
            return new Emotes.Moment { Round = round };
        }

        // A searched decision: the AI's value now and what it expects after its play.
        private static Emotes.Moment Searched(double value, int round = 1)
        {
            return new Emotes.Moment { Round = round, Value = value, Expected = value };
        }

        // The first seed (from 0) whose persona at the rate is the given one.
        private static int SeedOf(Emotes.Persona persona, double rate = 1)
        {
            return Enumerable.Range(0, 10000).First(seed => new Emotes(seed, null, rate).Kind == persona);
        }

        // Every chance taken and every taunt on time: what fires is decided by
        // the rules alone.
        private static Emotes Always(Emotes.Persona persona)
        {
            return new Emotes(SeedOf(persona), () => 0);
        }

        // The given draws in order, then every chance taken.
        private static Emotes Draws(Emotes.Persona persona, params double[] draws)
        {
            Queue<double> queue = new Queue<double>(draws);
            return new Emotes(SeedOf(persona), () => queue.Count > 0 ? queue.Dequeue() : 0);
        }

        // The AI expected 0.5 after its play; the human's reply moved it to `after`.
        private static Emotes.Taunt Reply(Emotes emotes, double after, bool humanPassed = false)
        {
            emotes.Decide(Searched(0.5));
            Emotes.Moment now = Searched(after);
            now.HumanPassed = humanPassed;
            return emotes.Decide(now);
        }

        // The first decision of round 2, after a round 1 with the given margin.
        private static Emotes.Taunt RoundOver(Emotes emotes, int margin)
        {
            emotes.Decide(Quiet());
            Emotes.Moment next = Quiet(2);
            next.RoundsFinished = 1;
            next.LastRoundMargin = margin;
            return emotes.Decide(next);
        }

        private static void Says(string category, string reading, Emotes.Taunt taunt)
        {
            Assert.NotNull(taunt);
            Assert.Equal(category, taunt.Category);
            Assert.Equal(reading, taunt.Reading);
        }

        [Fact]
        public void PersonaIsTheSameForTheSameSeed()
        {
            foreach (int seed in new[] { 0, 1, 12345, -7, int.MaxValue })
            {
                Assert.Equal(new Emotes(seed).Kind, new Emotes(seed).Kind);
            }
        }

        [Fact]
        public void PersonaSharesMatchTheDesign()
        {
            Emotes.Persona[] personas = (Emotes.Persona[])Enum.GetValues(typeof(Emotes.Persona));
            Assert.Equal(1.0, personas.Sum(Emotes.Share), 9);
            // Practice seeds are System.Random.Next draws; consecutive seeds
            // are the harder case for a hash.
            const int games = 4000;
            int[] counts = new int[personas.Length];
            for (int seed = 0; seed < games; seed++)
            {
                counts[(int)new Emotes(seed).Kind]++;
            }
            foreach (Emotes.Persona persona in personas)
            {
                // Binomial: within about 4 standard errors of the share.
                double share = Emotes.Share(persona);
                double error = 4 * Math.Sqrt(games * share * (1 - share));
                Assert.InRange(counts[(int)persona], games * share - error, games * share + error);
            }
        }

        [Fact]
        public void DrawCoversTheSharesInOrder()
        {
            Assert.Equal(Emotes.Persona.Silent, Emotes.Draw(0));
            Assert.Equal(Emotes.Persona.Toxic, Emotes.Draw(0.999999));
            double start = 0;
            foreach (Emotes.Persona persona in Enum.GetValues(typeof(Emotes.Persona)))
            {
                Assert.Equal(persona, Emotes.Draw(start + Emotes.Share(persona) / 2));
                start += Emotes.Share(persona);
            }
        }

        [Fact]
        public void EmotesDrawNothingFromAStreamWithTheGamesSeed()
        {
            const int seed = 4242;
            SplitMix64 alone = new SplitMix64((ulong)seed);
            double[] expected = Enumerable.Range(0, 8).Select(_ => alone.NextDouble()).ToArray();
            SplitMix64 game = new SplitMix64((ulong)seed);
            Emotes emotes = new Emotes(seed);
            List<double> seen = new List<double>();
            for (int decision = 0; decision < 8; decision++)
            {
                emotes.Decide(Searched(decision % 2 == 0 ? 0.1 : 0.9));
                seen.Add(game.NextDouble());
            }
            Assert.Equal(expected, seen);
        }

        [Fact]
        public void SportingPraisesTheHumansGreatPlay()
        {
            Says("WellPlayed", "sincere", Reply(Always(Emotes.Persona.Sporting), 0.2));
        }

        [Fact]
        public void SarcasticThanksTheHumanForABlunder()
        {
            Says("Thanks", "sarcastic", Reply(Always(Emotes.Persona.Sarcastic), 0.8));
        }

        [Fact]
        public void ToxicRidiculesABlunder()
        {
            Says("Ridicule", "toxic", Reply(Always(Emotes.Persona.Toxic), 0.8));
        }

        [Fact]
        public void SelfDeprecatingMocksItsOwnMisjudgement()
        {
            Says("Mistake", "self-mocking", Reply(Always(Emotes.Persona.SelfDeprecating), 0.2));
        }

        [Fact]
        public void TheSameLineReadsByTheMoment()
        {
            // "Well played" after the human's great play, and after its blunder.
            Says("WellPlayed", "sincere", Reply(Always(Emotes.Persona.Sporting), 0.2));
            Emotes sarcastic = Draws(Emotes.Persona.Sarcastic, 0.999);
            Says("WellPlayed", "sarcastic", Reply(sarcastic, 0.8));
        }

        [Fact]
        public void ShowmanAnnouncesEveryBigPlay()
        {
            Emotes emotes = Always(Emotes.Persona.Showman);
            List<string> lines = new List<string>();
            for (int decision = 0; decision < 12; decision++)
            {
                Emotes.Moment gold = Quiet();
                gold.Playing = true;
                gold.GoldPlay = true;
                Emotes.Taunt taunt = emotes.Decide(gold);
                if (taunt != null)
                {
                    Assert.Equal("showman", taunt.Reading);
                    lines.Add(taunt.Category);
                }
            }
            Assert.Equal(new[] { "Preempt1", "Preempt2", "Preempt3" }, lines);
        }

        [Fact]
        public void BlufferThreatensWhileBehindAndAnnouncesWeakPlays()
        {
            Says("Threat", "bluff", Always(Emotes.Persona.Bluffer).Decide(Searched(0.1)));
            Emotes.Moment weak = Searched(0.3);
            weak.Playing = true;
            Says("Preempt1", "bluff", Always(Emotes.Persona.Bluffer).Decide(weak));
        }

        [Fact]
        public void QuietProSaysOnlyGoodGameAtTheEnd()
        {
            Emotes emotes = Always(Emotes.Persona.QuietPro);
            Assert.Null(Reply(emotes, 0.9));
            Assert.Null(Reply(emotes, 0.1));
            Assert.Null(RoundOver(emotes, -2));
            Assert.False(emotes.SaidGoodGame);
            Says("WellPlayed", "sincere", emotes.Ended(aiWon: false, aiLost: true, round: 3, muted: false));
            Assert.Single(emotes.Sent);
            // The good-game exchange at the end screen reads this and sends no second gg.
            Assert.True(emotes.SaidGoodGame);
        }

        [Fact]
        public void SilentNeverTaunts()
        {
            Emotes emotes = Always(Emotes.Persona.Silent);
            Assert.Null(Reply(emotes, 0.9));
            Assert.Null(emotes.Ended(aiWon: false, aiLost: true, round: 3, muted: false));
        }

        [Fact]
        public void TilterIsFriendlyThenCursesAfterLosingARoundThenGoesSilent()
        {
            Emotes emotes = Always(Emotes.Persona.Tilter);
            Says("WellPlayed", "sincere", Reply(emotes, 0.2));
            for (int i = 0; i < Emotes.Cooldown; i++)
            {
                emotes.Decide(Quiet());
            }
            // Round 1 lost: the character turns.
            Emotes.Moment lost = Quiet(2);
            lost.RoundsFinished = 1;
            lost.LastRoundMargin = -12;
            Says("Curses", "tilted", emotes.Decide(lost));
            Assert.Equal(Emotes.Persona.Tilter, emotes.Kind);
            // Every later moment that would curse, until it stops talking.
            List<Emotes.Taunt> after = new List<Emotes.Taunt>();
            for (int decision = 0; decision < 30; decision++)
            {
                Emotes.Moment behind = Searched(0.1, 2);
                behind.RoundsFinished = 1;
                behind.LastRoundMargin = -12;
                Emotes.Taunt taunt = emotes.Decide(behind);
                if (taunt != null)
                {
                    after.Add(taunt);
                }
            }
            Assert.Equal(Emotes.TiltTaunts - 1, after.Count);
            Assert.All(after, taunt => Assert.Equal("tilted", taunt.Reading));
            Assert.Null(emotes.Ended(aiWon: false, aiLost: true, round: 3, muted: false));
        }

        [Fact]
        public void ToxicGoesQuietWhenBehind()
        {
            Assert.Null(Always(Emotes.Persona.Toxic).Decide(Searched(0.1)));
        }

        [Fact]
        public void ToxicGloatsAfterWinning()
        {
            Emotes emotes = Always(Emotes.Persona.Toxic);
            emotes.Decide(Quiet());
            Says("Ridicule", "toxic", emotes.Ended(aiWon: true, aiLost: false, round: 3, muted: false));
            Assert.False(emotes.SaidGoodGame);
        }

        [Fact]
        public void ToxicHurriesASlowHuman()
        {
            Emotes.Moment slow = Quiet();
            slow.HumanSeconds = Emotes.SlowSeconds;
            Says("Hurryup", "impatient", Always(Emotes.Persona.Toxic).Decide(slow));
            Emotes.Moment quick = Quiet();
            quick.HumanSeconds = Emotes.SlowSeconds - 1;
            Assert.Null(Always(Emotes.Persona.Toxic).Decide(quick));
        }

        [Fact]
        public void HelpfulPassIsThanks()
        {
            Says("Thanks", "sincere", Reply(Always(Emotes.Persona.Sporting), 0.8, humanPassed: true));
        }

        [Fact]
        public void ShowmanIsRelievedAfterACloseRound()
        {
            Says("Relief", "sincere", RoundOver(Always(Emotes.Persona.Showman), 3));
        }

        [Fact]
        public void SportingPraisesAfterLosingARound()
        {
            Says("WellPlayed", "sincere", RoundOver(Always(Emotes.Persona.Sporting), -9));
        }

        [Fact]
        public void ValueChangeAcrossRoundsIsNotAReply()
        {
            Emotes emotes = Always(Emotes.Persona.Toxic);
            emotes.Decide(Searched(0.5, 1));
            Assert.Null(emotes.Decide(Searched(0.8, 2)));
        }

        [Fact]
        public void ReplyComparesWhatTheAIExpectsAfterEachPlay()
        {
            Emotes emotes = Always(Emotes.Persona.Toxic);
            Emotes.Moment before = Searched(0.5);
            before.Expected = 0.75;
            emotes.Decide(before);
            // 0.8 is a rise on the value before the play, not on what the AI expected.
            Assert.Null(emotes.Decide(Searched(0.8)));

            // The position's value mixes every step's mean; only the chosen
            // steps' means compare like with like.
            Emotes other = Always(Emotes.Persona.Toxic);
            other.Decide(Searched(0.5));
            Emotes.Moment now = Searched(0.8);
            now.Expected = 0.55;
            Assert.Null(other.Decide(now));
        }

        [Fact]
        public void SoloPlaysAfterTheHumanPassedAreNoReply()
        {
            Emotes emotes = Always(Emotes.Persona.Toxic);
            emotes.Decide(Searched(0.5));
            Emotes.Moment passed = Searched(0.6);
            passed.HumanPassed = true;
            emotes.Decide(passed);
            // The human made no move since: the rise is the AI's own.
            Emotes.Moment solo = Searched(0.8);
            solo.HumanPassed = true;
            Assert.Null(emotes.Decide(solo));
        }

        [Fact]
        public void AHeldTauntDiesAtTheRoundEnd()
        {
            Emotes emotes = Draws(Emotes.Persona.Sporting, 0, 0.999);
            Assert.Null(Reply(emotes, 0.2));
            // A tied round: no new moment to answer.
            Emotes.Moment next = Quiet(2);
            next.RoundsFinished = 1;
            Assert.Null(emotes.Decide(next));
            Assert.Empty(emotes.Sent);
        }

        [Fact]
        public void HurryUpIsNeverLate()
        {
            Emotes emotes = Draws(Emotes.Persona.Toxic, 0, 0.999);
            Emotes.Moment slow = Quiet();
            slow.HumanSeconds = Emotes.SlowSeconds;
            Emotes.Taunt taunt = emotes.Decide(slow);
            Says("Hurryup", "impatient", taunt);
            Assert.False(taunt.Late);
        }

        [Fact]
        public void AHeldGloatDiesWhenTheToxicIsLosing()
        {
            Emotes emotes = Draws(Emotes.Persona.Toxic, 0, 0.999);
            Assert.Null(Reply(emotes, 0.8));
            Assert.Null(emotes.Decide(Searched(0.1)));
            Assert.Empty(emotes.Sent);
        }

        [Fact]
        public void AHeldFriendlyLineDiesWhenTheTilterTurns()
        {
            Emotes emotes = Draws(Emotes.Persona.Tilter, 0, 0.999);
            Assert.Null(Reply(emotes, 0.2));
            // Far behind: it turns, and answers in its turned voice.
            Says("Curses", "tilted", emotes.Decide(Searched(0.1)));
            Assert.Single(emotes.Sent);
        }

        [Fact]
        public void ADroppedTauntDoesNotUseUpItsLine()
        {
            Emotes emotes = Draws(Emotes.Persona.Sarcastic, 0, 0.999);
            Assert.Null(Reply(emotes, 0.8));
            Emotes.Moment muted = Quiet();
            muted.Muted = true;
            emotes.Decide(muted);
            Says("Thanks", "sarcastic", Reply(emotes, 0.8));
        }

        [Fact]
        public void ATauntCanLandOneDecisionLate()
        {
            // The line's chance taken, then the on-time draw missed.
            Emotes emotes = Draws(Emotes.Persona.Sporting, 0, 0.999);
            Assert.Null(Reply(emotes, 0.2));
            Emotes.Taunt late = emotes.Decide(Quiet());
            Says("WellPlayed", "sincere", late);
            Assert.True(late.Late);
            Assert.Equal(3, late.Decision);
        }

        [Fact]
        public void AnAnnouncementIsNeverLate()
        {
            Emotes emotes = Draws(Emotes.Persona.Showman, 0, 0.999);
            Emotes.Moment gold = Quiet();
            gold.Playing = true;
            gold.GoldPlay = true;
            Assert.False(emotes.Decide(gold).Late);
        }

        // Every cue fires at every decision: far ahead or behind, a swing
        // either way, a gold play, a slow human, a round just finished.
        private static Emotes.Moment Storm(int decision)
        {
            Emotes.Moment now = Searched(decision % 2 == 0 ? 0.95 : 0.05, 1 + decision / 20);
            now.Expected = 0.5;
            now.Playing = true;
            now.GoldPlay = decision % 3 == 0;
            now.HumanSeconds = 60;
            now.RoundsFinished = decision / 20;
            now.LastRoundMargin = decision % 4 == 0 ? 2 : -2;
            return now;
        }

        [Theory]
        [MemberData(nameof(Personas))]
        public void CapAndCooldownHoldWhenEveryChanceIsTaken(Emotes.Persona persona)
        {
            Emotes emotes = Always(persona);
            for (int decision = 0; decision < 60; decision++)
            {
                emotes.Decide(Storm(decision));
            }
            emotes.Ended(aiWon: false, aiLost: true, round: 3, muted: false);
            Assert.InRange(emotes.Sent.Count, 0, emotes.Cap);
            for (int i = 1; i < emotes.Sent.Count; i++)
            {
                Assert.True(emotes.Sent[i].Decision - emotes.Sent[i - 1].Decision > Emotes.Cooldown);
            }
            Assert.All(emotes.Sent, taunt => Assert.False(string.IsNullOrEmpty(taunt.Reading)));
        }

        [Fact]
        public void TheChattiestReachTheirCap()
        {
            foreach (Emotes.Persona persona in new[] { Emotes.Persona.Toxic, Emotes.Persona.Showman })
            {
                Emotes emotes = Always(persona);
                for (int decision = 0; decision < 60; decision++)
                {
                    emotes.Decide(Storm(decision));
                }
                Assert.Equal(emotes.Cap, emotes.Sent.Count);
            }
        }

        [Theory]
        [MemberData(nameof(Personas))]
        public void MutedSaysAndCountsNothing(Emotes.Persona persona)
        {
            Emotes emotes = Always(persona);
            for (int decision = 0; decision < 30; decision++)
            {
                Emotes.Moment now = Storm(decision);
                now.Muted = true;
                Assert.Null(emotes.Decide(now));
            }
            Assert.Empty(emotes.Sent);
            Assert.Null(emotes.Ended(aiWon: false, aiLost: true, round: 3, muted: true));
        }

        [Fact]
        public void MuteDropsAHeldTaunt()
        {
            Emotes emotes = Draws(Emotes.Persona.Sporting, 0, 0.999);
            Assert.Null(Reply(emotes, 0.2));
            Emotes.Moment muted = Quiet();
            muted.Muted = true;
            Assert.Null(emotes.Decide(muted));
            Assert.Null(emotes.Decide(Quiet()));
            Assert.Empty(emotes.Sent);
        }

        [Theory]
        [MemberData(nameof(Personas))]
        public void NoChanceTakenSaysNothing(Emotes.Persona persona)
        {
            Emotes emotes = new Emotes(SeedOf(persona), () => 0.999);
            for (int decision = 0; decision < 40; decision++)
            {
                Assert.Null(emotes.Decide(Storm(decision)));
            }
            Assert.Null(emotes.Ended(aiWon: true, aiLost: false, round: 3, muted: false));
        }

        [Fact]
        public void RateScalesEveryChanceAndCap()
        {
            Assert.Equal(1.0, Emotes.ParseRate(null));
            Assert.Equal(1.0, Emotes.ParseRate("normal"));
            Assert.Equal(1.0, Emotes.ParseRate("loud"));
            Assert.Equal(Emotes.QuietRate, Emotes.ParseRate("quiet"));
            Assert.Equal(Emotes.ChattyRate, Emotes.ParseRate("chatty"));
            Assert.Equal(Emotes.ChattyRate, Emotes.ParseRate("Chatty"));
            Emotes.Persona sporting = Emotes.Persona.Sporting;
            int cap = new Emotes(SeedOf(sporting)).Cap;
            Assert.True(new Emotes(SeedOf(sporting, Emotes.ChattyRate), null, Emotes.ChattyRate).Cap > cap);
            Assert.True(new Emotes(SeedOf(sporting, Emotes.QuietRate), null, Emotes.QuietRate).Cap < cap);
            // Sporting praises a great play with a chance under 0.5; a draw
            // of 0.5 misses it at the normal rate and takes it when chatty.
            Assert.NotEqual("WellPlayed", Reply(new Emotes(SeedOf(sporting), () => 0.5), 0.2)?.Category);
            Says("WellPlayed", "sincere", Reply(new Emotes(SeedOf(sporting, Emotes.ChattyRate), () => 0.5, Emotes.ChattyRate), 0.2));
        }

        // Chatty means an opponent that talks: reported chatty games drew the
        // silent persona half the time (2026-10-18), so the rate also picks
        // the persona.
        [Fact]
        public void ChattyDrawsOnlyPersonasThatTalk()
        {
            Emotes.Persona[] all = Enum.GetValues(typeof(Emotes.Persona)).Cast<Emotes.Persona>().ToArray();
            Emotes.Persona[] talkers = all.Where(p => p != Emotes.Persona.Silent && p != Emotes.Persona.QuietPro).ToArray();
            double talk = talkers.Sum(Emotes.Share);
            int[] counts = new int[all.Length];
            const int games = 20000;
            for (int seed = 0; seed < games; seed++)
            {
                counts[(int)new Emotes(seed, null, Emotes.ChattyRate).Kind]++;
            }
            Assert.Equal(0, counts[(int)Emotes.Persona.Silent]);
            Assert.Equal(0, counts[(int)Emotes.Persona.QuietPro]);
            foreach (Emotes.Persona persona in talkers)
            {
                double share = Emotes.Share(persona) / talk;
                Assert.InRange(counts[(int)persona] / (double)games, share - 0.02, share + 0.02);
            }
        }

        [Fact]
        public void ChattyRepeatsLinesAndWaitsLess()
        {
            Emotes emotes = new Emotes(SeedOf(Emotes.Persona.Sporting, Emotes.ChattyRate), () => 0, Emotes.ChattyRate);
            Says("WellPlayed", "sincere", Reply(emotes, 0.2));
            Says("WellPlayed", "sincere", Reply(emotes, 0.2));
            Assert.Equal(2, emotes.Sent[1].Decision - emotes.Sent[0].Decision);
        }

        public static IEnumerable<object[]> Personas()
        {
            return Enum.GetValues(typeof(Emotes.Persona)).Cast<object>().Select(persona => new[] { persona });
        }
    }
}

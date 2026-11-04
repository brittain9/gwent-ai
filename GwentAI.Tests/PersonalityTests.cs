using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using Xunit;
using M = GwentAI.Practice.Personality.Moment;

namespace GwentAI.Tests
{
    // The Practice opponent's personality (Personality; memo
    // the search design): which line answers which
    // emote and board moment, the limits that keep it from spamming, the
    // timing (never instant, never after the next move; a held search only
    // for a profile that opts in), the pause and its cap, determinism by seed,
    // and no personality by default.
    public class PersonalityTests
    {
        private static Personality.Profile P(string name) => Personality.Choose(name, 0);

        // Every chance taken and every delay at its range's low end.
        private static Personality Always(string name) => new Personality(P(name), 7, () => 0);

        // The same, with QuietWhileThinking opted in (no profile has it by default).
        private static Personality Holding(string name) => new Personality(P(name).With(true), 7, () => 0);

        // Waits until `pending` shows: the first time Due returns a taunt.
        private static Emotes.Taunt ShowBy(Personality ai, double from, double until, bool busy = false, bool blocked = false)
        {
            for (double now = from; now <= until; now += 0.05)
            {
                Emotes.Taunt taunt = ai.Due(now, busy, blocked, muted: false);
                if (taunt != null)
                {
                    return taunt;
                }
            }
            return null;
        }

        private static Emotes.Taunt Answer(Personality ai, string heard, double now, bool ahead = true)
        {
            ai.Heard(heard, now, ahead);
            return ShowBy(ai, now, now + 5);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("off")]
        [InlineData("none")]
        [InlineData("default")]
        public void NoSettingMeansNoPersonality(string setting)
        {
            Assert.Null(Personality.Choose(setting, 12345));
        }

        [Fact]
        public void AnUnknownNameIsReportedAndChoosesNothing()
        {
            Assert.True(Personality.Unknown("grumpy"));
            Assert.Null(Personality.Choose("grumpy", 1));
            Assert.False(Personality.Unknown(null));
            Assert.False(Personality.Unknown("Mixed"));
            Assert.False(Personality.Unknown(" Cocky "));
            Assert.Equal("cocky", Personality.Choose(" Cocky ", 1).Name);
            // What the settings page may write for "no personality" is no warning.
            Assert.False(Personality.Unknown("none"));
            Assert.False(Personality.Unknown(" OFF "));
            Assert.Null(Personality.Choose("off", 1));
        }

        [Fact]
        public void EveryProfileNameChoosesItsProfile()
        {
            // A rival pins one of these names (PracticeEmotes.Begin's personality).
            Assert.Equal(new[] { "polite", "quiet", "cocky", "friendly" }, Personality.Names);
            foreach (string name in Personality.Names)
            {
                Assert.False(Personality.Unknown(name));
                Assert.Equal(name, Personality.Choose(name, 3).Name);
            }
        }

        [Fact]
        public void TheEmotesSwitchSilencesAPersonalityToo()
        {
            Assert.Null(Personality.ChooseFor("0", "cocky", 1));
            Assert.Null(Personality.ChooseFor(" 0 ", "mixed", 1));
            Assert.Equal("cocky", Personality.ChooseFor("1", "cocky", 1).Name);
            // Unset (outside run-local.sh): the personality speaks.
            Assert.Equal("cocky", Personality.ChooseFor(null, "cocky", 1).Name);
            Assert.Equal(Personality.Choose("mixed", 5).Name, Personality.ChooseFor("1", "mixed", 5).Name);
        }

        [Fact]
        public void TheStyleFollowsThePersonalityElseTheSeedsPersona()
        {
            Assert.Equal(Emotes.Persona.Showman, Personality.StyleFor("cocky", 3, 1));
            Assert.Equal(Emotes.Persona.QuietPro, Personality.StyleFor("quiet", 3, 2));
            foreach (int seed in Enumerable.Range(0, 1000))
            {
                Assert.Equal(Emotes.PersonaFor(seed, 1), Personality.StyleFor(null, seed, 1));
                Assert.Equal(Emotes.PersonaFor(seed, 2), Personality.StyleFor("none", seed, 2));
                Assert.Equal(Personality.Choose("mixed", seed).Look.Style, Personality.StyleFor("mixed", seed, 0.5));
            }
        }

        [Theory]
        [InlineData("polite", M.MatchLost, true)]
        [InlineData("friendly", M.MatchWon, true)]
        [InlineData("cocky", M.MatchWon, false)]
        [InlineData("cocky", M.MatchLost, true)]
        public void ItKnowsWhetherItSaidGgOnceTheMatchWasDecided(string name, M decided, bool gg)
        {
            Personality ai = Always(name);
            Assert.False(ai.SaidGoodGame);
            ai.Saw(new[] { decided }, 10);
            Assert.NotNull(ShowBy(ai, 10, 14));
            Assert.Equal(gg, ai.SaidGoodGame);
        }

        [Fact]
        public void AWellPlayedBeforeTheMatchIsDecidedIsNoGg()
        {
            Personality ai = Always("polite");
            ai.Saw(new[] { M.RoundLost }, 10);
            Assert.Equal("WellPlayed", ShowBy(ai, 10, 14).Category);
            Assert.False(ai.SaidGoodGame);
            // The quiet one's answer to a gg once the match is decided is a gg.
            Personality quiet = Always("quiet");
            quiet.Moved(0);
            quiet.Saw(new[] { M.MatchWon }, 40);
            quiet.Moved(40.5);
            Assert.False(quiet.SaidGoodGame);
            Assert.Equal("WellPlayed", Answer(quiet, "WellPlayed", 80).Category);
            Assert.True(quiet.SaidGoodGame);
        }

        [Fact]
        public void MixedDrawsEachOfTheFourAboutEquallyAndTheSameForASeed()
        {
            Dictionary<string, int> counts = Enumerable.Range(0, 4000)
                .GroupBy(seed => Personality.Choose("mixed", seed).Name)
                .ToDictionary(group => group.Key, group => group.Count());
            Assert.Equal(new[] { "cocky", "friendly", "polite", "quiet" }, counts.Keys.OrderBy(name => name));
            Assert.All(counts.Values, count => Assert.InRange(count, 850, 1150));
            Assert.Equal(Personality.Choose("mixed", 99).Name, Personality.Choose("mixed", 99).Name);
        }

        [Fact]
        public void EachProfileWearsItsLookStyle()
        {
            Assert.Equal(Emotes.Persona.Sporting, P("polite").Look.Style);
            Assert.Equal(Emotes.Persona.QuietPro, P("quiet").Look.Style);
            Assert.Equal(Emotes.Persona.Showman, P("cocky").Look.Style);
            Assert.Equal(Emotes.Persona.SelfDeprecating, P("friendly").Look.Style);
            // The decision table speaks for the profile's look where a persona is asked for.
            Assert.Equal(Emotes.Persona.Showman, Always("cocky").Decisions.Kind);
        }

        [Fact]
        public void DressPutsOnlyTheSetIdsOnTheDrawnLook()
        {
            Profiles.Look drawn = new Profiles.Look { Name = "x", AvatarId = 1, BorderId = 2, TitleId = 3 };
            Personality.Dress(drawn, new Personality.Look { Style = Emotes.Persona.Showman, BorderId = 9 });
            Assert.Equal(new ulong[] { 1, 9, 3 }, new[] { drawn.AvatarId, drawn.BorderId, drawn.TitleId });
        }

        // Replies -------------------------------------------------------------

        [Theory]
        [InlineData("friendly", "WellPlayed", "Thanks")]
        [InlineData("polite", "WellPlayed", "WellPlayed")]
        [InlineData("cocky", "WellPlayed", "Thanks")]
        [InlineData("cocky", "Hurryup", "Preempt1")]
        [InlineData("cocky", "Preempt2", "Threat")]
        [InlineData("cocky", "Threat", "Threat")]
        [InlineData("cocky", "Ridicule", "Ridicule")]
        [InlineData("friendly", "Thanks", "Mistake")]
        [InlineData("friendly", "Interesting", "Interesting")]
        public void AnEmoteGetsTheProfilesAnswer(string name, string heard, string answer)
        {
            Personality ai = Always(name);
            ai.Moved(0);
            Emotes.Taunt taunt = Answer(ai, heard, 10);
            Assert.NotNull(taunt);
            Assert.Equal(answer, taunt.Category);
            Assert.Equal("reply", taunt.Source);
        }

        [Theory]
        [InlineData("polite", "Ridicule")]
        [InlineData("polite", "Hurryup")]
        [InlineData("polite", "Threat")]
        [InlineData("polite", "Thanks")]
        [InlineData("quiet", "Ridicule")]
        [InlineData("quiet", "Thanks")]
        [InlineData("friendly", "Hurryup")]
        [InlineData("friendly", "Curses")]
        [InlineData("cocky", "Curses")]
        public void SomeEmotesAreIgnoredByTemperament(string name, string heard)
        {
            Personality ai = Always(name);
            ai.Moved(0);
            Assert.Null(Answer(ai, heard, 10));
            Assert.Contains(ai.Log, entry => entry.Event == "ignored" && entry.Source == "reply");
        }

        [Fact]
        public void TheCockyOneThanksSmuglyOnlyWhileAhead()
        {
            Personality behind = Always("cocky");
            behind.Moved(0);
            Assert.Null(Answer(behind, "WellPlayed", 10, ahead: false));
            Personality ahead = Always("cocky");
            ahead.Moved(0);
            Assert.Equal("smug", Answer(ahead, "WellPlayed", 10, ahead: true).Reading);
        }

        [Fact]
        public void TheQuietOneAnswersAComplimentOnlyOnceTheMatchIsDecided()
        {
            Personality ai = Always("quiet");
            ai.Moved(0);
            Assert.Null(Answer(ai, "WellPlayed", 10));
            ai.Saw(new[] { M.MatchLost }, 40);
            Assert.Equal("WellPlayed", ShowBy(ai, 40, 45).Category);
            Assert.True(ai.MatchDecided);
            Personality later = Always("quiet");
            later.Moved(0);
            later.Saw(new[] { M.MatchWon }, 40);
            later.Moved(41);
            Assert.Equal("WellPlayed", Answer(later, "WellPlayed", 80).Category);
        }

        [Theory]
        [InlineData("friendly", "Thanks", "Thanks")]
        [InlineData("polite", "WellPlayed", "WellPlayed")]
        [InlineData("cocky", "WellPlayed", "Threat")]
        public void AnOpenerBeforeAnyCardIsAnsweredInKindOrWithAThreat(string name, string heard, string answer)
        {
            Personality ai = Always(name);
            Assert.Equal(answer, Answer(ai, heard, 2).Category);
        }

        [Fact]
        public void ACardCommentIsNoOpener()
        {
            // Comment is the client's remark about a selected card: nothing to mirror.
            Personality ai = Always("friendly");
            Assert.Null(Answer(ai, "Comment", 2));
        }

        [Fact]
        public void TheGamesEndDropsAPendingEmoteAndTheGlueCanSeeIt()
        {
            Personality ai = Always("friendly");
            Assert.False(ai.HasPending);
            ai.Saw(new[] { M.RoundLost }, 10);
            Assert.True(ai.HasPending);
            Assert.False(ai.IsDue(11.0));
            Assert.True(ai.IsDue(11.1));
            ai.Ended(11.2, "the game ended");
            Assert.False(ai.HasPending);
            Assert.Null(ShowBy(ai, 11.2, 15));
            Assert.Contains(ai.Log, entry => entry.Event == "lapsed" && entry.Why == "the game ended");
            ai.Note(12, "waits", "a screen");
            Assert.Equal("waits at 12.00 s: a screen", ai.Log.Last().ToString());
        }

        [Fact]
        public void TheQuietOneDoesNotAnswerAnOpener()
        {
            Personality ai = Always("quiet");
            Assert.Null(Answer(ai, "WellPlayed", 2));
        }

        [Fact]
        public void OnlyTheFirstFriendlyLineIsAnOpener()
        {
            Personality ai = Always("friendly");
            // The opener is answered in kind; the same line later gets the table's answer.
            Assert.Equal("WellPlayed", Answer(ai, "WellPlayed", 2).Category);
            Assert.Equal("Thanks", Answer(ai, "WellPlayed", 30).Category);
            // A taunt as the first emote is no opener: nothing to mirror.
            Personality taunted = Always("friendly");
            Assert.Null(Answer(taunted, "Hurryup", 2));
        }

        // Board reactions -----------------------------------------------------

        [Theory]
        [InlineData("cocky", new[] { M.RoundWonSpyWar, M.RoundWon }, "Ridicule")]
        [InlineData("cocky", new[] { M.RoundWonBlowout, M.RoundWon }, "Ridicule")]
        [InlineData("cocky", new[] { M.RoundWonClose, M.RoundWon }, "Relief")]
        [InlineData("cocky", new[] { M.RoundWon }, "Threat")]
        [InlineData("cocky", new[] { M.Burned }, "Curses")]
        [InlineData("cocky", new[] { M.HumanSpy }, "Thanks")]
        [InlineData("cocky", new[] { M.MatchWon }, "Thanks")]
        [InlineData("cocky", new[] { M.MatchStart }, "Threat")]
        [InlineData("friendly", new[] { M.RoundLostClose, M.RoundLost }, "Curses")]
        [InlineData("friendly", new[] { M.RoundLost }, "WellPlayed")]
        [InlineData("friendly", new[] { M.Burned }, "Curses")]
        [InlineData("friendly", new[] { M.MatchLost }, "WellPlayed")]
        [InlineData("polite", new[] { M.RoundLost }, "WellPlayed")]
        [InlineData("polite", new[] { M.Burned }, "WellPlayed")]
        [InlineData("polite", new[] { M.HumanBigPlay }, "WellPlayed")]
        [InlineData("quiet", new[] { M.Burned }, "Curses")]
        [InlineData("quiet", new[] { M.MatchLost }, "WellPlayed")]
        public void ABoardMomentGetsTheProfilesReaction(string name, M[] moments, string line)
        {
            Personality ai = Always(name);
            ai.Saw(moments, 10);
            Emotes.Taunt taunt = ShowBy(ai, 10, 14);
            Assert.NotNull(taunt);
            Assert.Equal(line, taunt.Category);
            Assert.Equal("reaction", taunt.Source);
        }

        [Theory]
        [InlineData("quiet", new[] { M.RoundLost })]
        [InlineData("quiet", new[] { M.RoundWonBlowout, M.RoundWon })]
        [InlineData("polite", new[] { M.RoundWonBlowout, M.RoundWon })]
        [InlineData("polite", new[] { M.HumanSpy })]
        [InlineData("friendly", new[] { M.RoundWon })]
        [InlineData("friendly", new[] { M.MatchStart })]
        public void SomeMomentsPassInSilence(string name, M[] moments)
        {
            Personality ai = Always(name);
            ai.Saw(moments, 10);
            Assert.Null(ShowBy(ai, 10, 14));
        }

        // Timing --------------------------------------------------------------

        [Fact]
        public void EveryProfilesDelaysLieInsideTheBounds()
        {
            foreach (Personality.Profile profile in Personality.Profiles)
            {
                Assert.InRange(profile.ReplyDelay.Low, Personality.ReplyMin, Personality.ReplyMax);
                Assert.InRange(profile.ReplyDelay.High, profile.ReplyDelay.Low, Personality.ReplyMax);
                Assert.InRange(profile.ReactionDelay.Low, Personality.ReactionMin, Personality.ReactionMax);
                Assert.InRange(profile.ReactionDelay.High, profile.ReactionDelay.Low, Personality.ReactionMax);
            }
        }

        [Fact]
        public void DrawnDelaysStayInsideTheProfilesRangeOverManySeeds()
        {
            foreach (Personality.Profile profile in Personality.Profiles)
            {
                List<double> replies = new List<double>();
                List<double> reactions = new List<double>();
                for (int seed = 0; seed < 300; seed++)
                {
                    // Chances always taken, delays from the seed's own stream.
                    int draw = 0;
                    SplitMixDraws draws = new SplitMixDraws(seed);
                    Personality ai = new Personality(profile, seed, () => draw++ % 2 == 0 ? 0 : draws.Next());
                    ai.Moved(0);
                    ai.Heard("WellPlayed", 10, ahead: true);
                    replies.AddRange(ai.Log.Where(entry => entry.Event == "scheduled").Select(entry => entry.Delay.Value));
                    Personality other = new Personality(profile, seed, () => draw++ % 2 == 0 ? 0 : draws.Next());
                    other.Saw(new[] { M.MatchLost }, 10);
                    reactions.AddRange(other.Log.Where(entry => entry.Event == "scheduled").Select(entry => entry.Delay.Value));
                }
                Assert.All(replies, delay => Assert.InRange(delay, profile.ReplyDelay.Low, profile.ReplyDelay.High));
                Assert.All(reactions, delay => Assert.InRange(delay, profile.ReactionDelay.Low, profile.ReactionDelay.High));
                // They vary: not one fixed delay.
                if (profile.ReplyCap > 0 && replies.Count > 10)
                {
                    Assert.True(replies.Max() - replies.Min() > 0.5 * (profile.ReplyDelay.High - profile.ReplyDelay.Low));
                }
            }
        }

        // A plain uniform stream for the delay draws.
        private sealed class SplitMixDraws
        {
            private readonly GwentAI.Search.SplitMix64 m_Random;

            public SplitMixDraws(int seed)
            {
                m_Random = new GwentAI.Search.SplitMix64((ulong)seed * 7919 + 1);
            }

            public double Next() => m_Random.NextDouble();
        }

        [Fact]
        public void AReplyIsNeverInstantAndShowsAtItsDrawnTime()
        {
            Personality ai = Always("cocky");
            ai.Moved(0);
            ai.Heard("Threat", 10, ahead: true);
            Assert.Null(ai.Due(10.0, false, false, false));
            Assert.Null(ai.Due(10.79, false, false, false));
            Emotes.Taunt taunt = ai.Due(10.8, false, false, false);
            Assert.NotNull(taunt);
            Assert.False(taunt.Late);
            Assert.Equal(0.0, taunt.Held.Value, 6);
            Assert.Equal(0.8, taunt.Delay.Value, 6);
        }

        [Fact]
        public void APendingEmoteDiesAtTheNextMove()
        {
            Personality ai = Always("friendly");
            ai.Moved(0);
            ai.Heard("WellPlayed", 10, ahead: true);
            ai.Moved(10.5);
            Assert.Null(ShowBy(ai, 10.5, 20));
            Assert.Contains(ai.Log, entry => entry.Event == "lapsed" && entry.Why == "a move came first");
        }

        [Fact]
        public void NoProfileHoldsItsSearchAndEmotesShowDuringIt()
        {
            Assert.All(Personality.Profiles, profile => Assert.False(profile.QuietWhileThinking));
            Personality ai = Always("cocky");
            ai.Saw(new[] { M.Burned }, 10);
            Assert.False(ai.Holds(10.2, false, false));
            Emotes.Taunt taunt = ai.Due(11.0, busy: true, blocked: false, muted: false);
            Assert.NotNull(taunt);
            Assert.Equal(0.0, taunt.Held.Value, 6);
        }

        [Fact]
        public void AProfileThatOptsInShowsNothingDuringItsSearchAndTheSearchWaits()
        {
            Personality ai = Holding("cocky");
            ai.Saw(new[] { M.Burned }, 10);
            // Due at 11.0: the next search waits for it (HoldMax), and it does not show while busy.
            Assert.True(ai.Holds(10.2, blocked: false, muted: false));
            Assert.Null(ai.Due(11.5, busy: true, blocked: false, muted: false));
            Emotes.Taunt taunt = ai.Due(11.5, busy: false, blocked: false, muted: false);
            Assert.NotNull(taunt);
            // Held past its time, not late: late is the personas' one-decision flag.
            Assert.False(taunt.Late);
            Assert.Equal(0.5, taunt.Held.Value, 6);
            Assert.False(ai.Holds(11.6, blocked: false, muted: false));
        }

        [Fact]
        public void AReplyHeardDuringAHeldSearchShowsWhenTheSearchEnds()
        {
            Personality ai = Holding("cocky");
            ai.Moved(0);
            ai.Heard("Hurryup", 20, ahead: true);
            Assert.Null(ShowBy(ai, 20, 29, busy: true));
            Emotes.Taunt taunt = ai.Due(29.5, busy: false, blocked: false, muted: false);
            Assert.Equal("Preempt1", taunt.Category);
            Assert.True(taunt.Held > Personality.HeldAfter);
            Assert.False(taunt.Late);
        }

        [Fact]
        public void ItWaitsOutTheScreensWhereAPersonCannotEmote()
        {
            Personality ai = Always("friendly");
            ai.Saw(new[] { M.RoundLost }, 10);
            Assert.Null(ShowBy(ai, 10, 16, blocked: true));
            Assert.False(ai.Holds(12, blocked: true, muted: false));
            Emotes.Taunt taunt = ai.Due(16.1, false, false, false);
            Assert.Equal("WellPlayed", taunt.Category);
            Assert.False(taunt.Late);
            Assert.Equal(5.0, taunt.Held.Value, 6);
        }

        [Fact]
        public void APendingEmoteLapsesIfItCannotShowInTime()
        {
            Personality ai = Always("friendly");
            ai.Saw(new[] { M.RoundLost }, 10);
            Assert.Null(ShowBy(ai, 10, 30.5, blocked: true));
            Assert.Null(ShowBy(ai, 30.5, 35));
            Assert.Contains(ai.Log, entry => entry.Event == "lapsed" && entry.Why == "not shown in time");
        }

        [Fact]
        public void AMutedOpponentShowsNothingAndCountsNothing()
        {
            Personality ai = Always("friendly");
            ai.Moved(0);
            ai.Heard("WellPlayed", 10, ahead: true);
            Assert.Null(ai.Due(12, false, false, muted: true));
            Assert.False(ai.Holds(12, false, muted: true));
            Assert.Empty(ai.Shown);
            Assert.True(ai.MaySpeak(12, "Thanks", false));
        }

        // Limits --------------------------------------------------------------

        [Theory]
        [InlineData("polite")]
        [InlineData("quiet")]
        [InlineData("cocky")]
        [InlineData("friendly")]
        public void SpammedEmotesAndMomentsNeverMakeItSpam(string name)
        {
            Personality ai = Always(name);
            Personality.Profile profile = P(name);
            ai.Moved(0);
            string[] heard = { "WellPlayed", "Thanks", "Threat", "Ridicule", "Hurryup", "Preempt1", "Interesting" };
            M[][] seen = { new[] { M.Burned }, new[] { M.HumanSpy }, new[] { M.HumanBigPlay }, new[] { M.RoundLost } };
            for (int step = 0; step < 600; step++)
            {
                double now = 1 + step * 0.5;
                ai.Round(1 + step / 200);
                if (step % 2 == 0)
                {
                    ai.Heard(heard[step / 2 % heard.Length], now, ahead: step % 4 == 0);
                }
                else if (step % 7 == 0)
                {
                    ai.Saw(seen[step / 14 % seen.Length], now);
                }
                ai.Due(now, false, false, false);
            }
            List<Emotes.Taunt> shown = ai.Shown;
            Assert.InRange(shown.Count, 1, profile.GameCap);
            Assert.True(shown.Count(taunt => taunt.Source == "reply") <= profile.ReplyCap);
            Assert.All(shown.GroupBy(taunt => taunt.Round), round => Assert.True(round.Count() <= profile.RoundCap));
            double[] times = shown.Select(taunt => taunt.Seconds.Value).ToArray();
            for (int i = 1; i < times.Length; i++)
            {
                Assert.True(times[i] - times[i - 1] >= Math.Max(profile.Gap, Personality.ClientGap) - 1e-9);
            }
        }

        [Fact]
        public void TheClientsOwnLimitGrowsWithRecentEmotes()
        {
            // The cocky one at its 7 s gap: shown at 1, 8, 15 and 22 s. The
            // client's limit (5 s plus 1 s per recent emote) then asks for 8 s.
            Personality ai = Always("cocky");
            ai.Saw(new[] { M.Burned }, 0);
            Assert.NotNull(ai.Due(1.0, false, false, false));
            ai.Saw(new[] { M.HumanSpy }, 7);
            Assert.NotNull(ai.Due(8.0, false, false, false));
            ai.Round(2);
            ai.Saw(new[] { M.RoundWon }, 14);
            Assert.NotNull(ai.Due(15.0, false, false, false));
            ai.Saw(new[] { M.Burned }, 21);
            Assert.NotNull(ai.Due(22.0, false, false, false));
            ai.Round(3);
            // At 29 s the profile's gap is open; the client's limit is not.
            Assert.False(ai.MaySpeak(29.0, "Relief", false));
            Assert.False(ai.MaySpeak(29.5, "Relief", false));
            Assert.True(ai.MaySpeak(30.0, "Relief", false));
            Assert.Equal(4, ai.Shown.Count);
        }

        [Fact]
        public void AnAnswerToItsReplyEndsTheExchange()
        {
            Personality ai = Always("cocky");
            ai.Moved(0);
            Emotes.Taunt first = Answer(ai, "Threat", 10);
            Assert.NotNull(first);
            double shown = first.Seconds.Value;
            ai.Heard("Threat", shown + 3, ahead: true);
            Assert.Contains(ai.Log, entry => entry.Event == "ignored" && entry.Why.StartsWith("an answer to its reply"));
        }

        [Fact]
        public void TheSameLineIsNotSaidTwiceInARowExceptTheDecidedGg()
        {
            Personality ai = Always("polite");
            ai.Saw(new[] { M.RoundLost }, 0);
            Assert.Equal("WellPlayed", ShowBy(ai, 0, 3).Category);
            ai.Round(2);
            ai.Saw(new[] { M.Burned }, 20);
            Assert.Null(ShowBy(ai, 20, 26));
            Assert.Contains(ai.Log, entry => entry.Why == "the same line again");
            ai.Saw(new[] { M.MatchLost }, 30);
            Assert.Equal("WellPlayed", ShowBy(ai, 30, 34).Category);
        }

        [Fact]
        public void ItsDecisionLinesShareTheLimits()
        {
            Personality ai = Always("cocky");
            ai.Saw(new[] { M.Burned }, 10);
            Assert.NotNull(ShowBy(ai, 10, 12));
            // A gold right after: "Watch this" waits for the gap.
            Emotes.Moment gold = new Emotes.Moment { Round = 1, Playing = true, GoldPlay = true, Value = 0.5, Expected = 0.5 };
            Assert.Null(ai.Decided(gold, 13));
            Emotes.Moment later = new Emotes.Moment { Round = 1, Playing = true, GoldPlay = true, Value = 0.5, Expected = 0.5 };
            Emotes.Taunt watch = null;
            for (int i = 0; i < 5 && watch == null; i++)
            {
                watch = ai.Decided(later, 40 + i * 10);
            }
            Assert.NotNull(watch);
            Assert.Equal("Preempt1", watch.Category);
            Assert.Equal("decision", watch.Source);
            Assert.Equal(2, ai.Shown.Count);
        }

        [Fact]
        public void TheDecisionLinesAreNeverLate()
        {
            for (int seed = 0; seed < 200; seed++)
            {
                Personality ai = new Personality(P("cocky"), seed);
                for (int i = 0; i < 30; i++)
                {
                    ai.Decided(new Emotes.Moment { Round = 1 + i / 10, Playing = true, GoldPlay = i % 3 == 0, Value = 0.9, Expected = 0.9 }, i * 20);
                }
                Assert.All(ai.Shown, taunt => Assert.False(taunt.Late));
            }
        }

        // The pause -----------------------------------------------------------

        [Fact]
        public void ThePauseNeverCutsTheSearchAndNeverPassesTheClocksMaximum()
        {
            foreach (Personality.Profile profile in Personality.Profiles)
            {
                for (int seed = 0; seed < 100; seed++)
                {
                    Personality ai = new Personality(profile, seed);
                    // A 20 s clock: settled stop 10 s, maximum 30 s.
                    double settled = ai.Pause(Personality.Pace.Play, 10.02, 10, 30, 1.5, 0);
                    Assert.InRange(settled - 10.02, profile.SettledPause.Low - 1e-9, profile.SettledPause.High + 1e-9);
                    double open = ai.Pause(Personality.Pace.Play, 29.5, 10, 30, 1.5, 0);
                    Assert.InRange(open, 29.5, 30);
                    Assert.Equal(31.0, ai.Pause(Personality.Pace.Play, 31.0, 10, 30, 1.5, 0));
                    double instant = ai.Pause(Personality.Pace.Instant, 0.002, 10, 30, 1.5, 0);
                    Assert.InRange(instant, profile.InstantPause.Low, profile.InstantPause.High);
                    Assert.Equal(1.5, ai.Pause(Personality.Pace.Mulligan, 0.5, 10, 30, 1.5, 0));
                    Assert.Equal(14.0, ai.Pause(Personality.Pace.Mulligan, 14.0, 10, 30, 1.5, 0));
                    Assert.Equal(0.7, ai.Pause(Personality.Pace.Choice, 0.2, 10, 30, 0.7, 0));
                }
            }
        }

        [Fact]
        public void NoProfileAddsHalfASecondToASearchedPlayOnAverage()
        {
            foreach (Personality.Profile profile in Personality.Profiles)
            {
                Assert.True(profile.SettledPause.Mean < Personality.PauseMeanCap, profile.Name);
                Assert.True(profile.OpenPause.Mean < Personality.PauseMeanCap, profile.Name);
            }
        }

        [Fact]
        public void TempoAndTalkAgreeAcrossTheProfiles()
        {
            // The quiet one waits longest and talks least; the cocky one waits least and talks most.
            Personality.Profile quiet = P("quiet");
            Personality.Profile cocky = P("cocky");
            foreach (Personality.Profile other in Personality.Profiles)
            {
                Assert.True(quiet.SettledPause.Mean >= other.SettledPause.Mean);
                Assert.True(quiet.OpenPause.Mean >= other.OpenPause.Mean);
                Assert.True(quiet.InstantPause.Mean >= other.InstantPause.Mean);
                Assert.True(quiet.ReplyDelay.Mean >= other.ReplyDelay.Mean);
                Assert.True(quiet.GameCap <= other.GameCap && quiet.Gap >= other.Gap);
                Assert.True(cocky.SettledPause.Mean <= other.SettledPause.Mean);
                Assert.True(cocky.InstantPause.Mean <= other.InstantPause.Mean);
                Assert.True(cocky.ReplyDelay.Mean <= other.ReplyDelay.Mean);
                Assert.True(cocky.GameCap >= other.GameCap && cocky.Gap <= other.Gap);
            }
        }

        // Determinism ---------------------------------------------------------

        // A game's events: the player's emotes, moves, rounds and board moments.
        private static string Replay(string name, int seed)
        {
            Personality ai = new Personality(Personality.Choose(name, seed), seed);
            ai.Heard("WellPlayed", 3, ahead: false);
            for (int i = 0; i < 40; i++)
            {
                double now = 5 + i * 4.3;
                ai.Round(1 + i / 14);
                ai.Due(now, busy: i % 3 == 0, blocked: i % 14 == 13, muted: false);
                if (i % 5 == 1)
                {
                    ai.Heard(new[] { "WellPlayed", "Threat", "Hurryup", "Thanks" }[i % 4], now + 0.3, ahead: i % 2 == 0);
                }
                if (i % 6 == 2)
                {
                    ai.Saw(new[] { new[] { M.Burned }, new[] { M.HumanSpy }, new[] { M.RoundLost, M.RoundLostClose } }[i % 3], now + 0.6);
                }
                ai.Decided(new Emotes.Moment { Round = 1 + i / 14, Playing = true, GoldPlay = i % 4 == 0, Value = 0.5 + 0.4 * Math.Sin(i), Expected = 0.5 + 0.4 * Math.Sin(i) }, now + 1);
                ai.Pause(Personality.Pace.Play, 10 + i % 3 * 5, 10, 30, 1.5, now + 1);
                if (i % 2 == 0)
                {
                    ai.Moved(now + 2);
                }
                ai.Due(now + 2.5, false, false, false);
            }
            ai.Saw(new[] { M.MatchWon }, 200);
            ai.Due(203.5, false, false, false);
            return string.Join("\n", ai.Log.Select(entry => entry.ToString()));
        }

        [Theory]
        [InlineData("polite")]
        [InlineData("quiet")]
        [InlineData("cocky")]
        [InlineData("friendly")]
        [InlineData("mixed")]
        public void TheSameSeedAndEventsGiveTheSameEmotes(string name)
        {
            for (int seed = 0; seed < 50; seed++)
            {
                Assert.Equal(Replay(name, seed), Replay(name, seed));
            }
            // And the seed matters.
            Assert.True(Enumerable.Range(0, 50).Select(seed => Replay(name, seed)).Distinct().Count() > 5);
        }

        // A holding polite AI whose search start waited 1.2 s (0.2 to 1.4) for its reaction.
        private static Personality Waited()
        {
            Personality ai = Holding("polite");
            ai.Saw(new[] { M.Burned }, 0);
            Assert.True(ai.Holds(0.2, false, false));
            Assert.NotNull(ai.Due(1.4, false, false, false));
            Assert.False(ai.Holds(1.4, false, false));
            return ai;
        }

        [Fact]
        public void TheWaitCountsAsPauseAndIsNamedApartFromTheSearch()
        {
            // A settled play: its drawn pause (0.1 s) is less than the 1.2 s
            // wait, so nothing is added after the search.
            Personality ai = Waited();
            double shown = ai.Pause(Personality.Pace.Play, 10.02, 10, 30, 1.5, 12);
            Assert.Equal(10.02, shown, 9);
            Assert.Equal(1.2, ai.LastWaited, 6);
            string line = ai.Log.Last().ToString();
            Assert.Contains("settled play", line);
            Assert.Contains("search 10.02 s, its start waited 1.20 s for an emote", line);
            // The wait is used once: the next answer starts from nothing.
            ai.Pause(Personality.Pace.Play, 10.02, 10, 30, 1.5, 30);
            Assert.Equal(0.0, ai.LastWaited);
            Assert.DoesNotContain("waited", ai.Log.Last().ToString());
            // An instant answer (0.9 s drawn) and a mulligan (1.5 s today) after the same wait.
            Assert.Equal(0.01, Waited().Pause(Personality.Pace.Instant, 0.01, 10, 30, 1.5, 12), 9);
            Assert.Equal(0.3, Waited().Pause(Personality.Pace.Mulligan, 0.2, 10, 30, 1.5, 12), 9);
            Assert.Equal("open play", Personality.PaceName(Personality.Pace.Play, 12.0, 10));
            Assert.Equal("settled play", Personality.PaceName(Personality.Pace.Play, 11.9, 10));
        }

        [Fact]
        public void AMoveClearsAWaitThatNoSearchUsed()
        {
            // The hold began, then a move overtook the request: that wait is
            // not the next answer's.
            Personality ai = Holding("polite");
            ai.Saw(new[] { M.Burned }, 0);
            Assert.True(ai.Holds(0.2, false, false));
            ai.Moved(1.0);
            Assert.False(ai.Holds(5.0, false, false));
            ai.Pause(Personality.Pace.Play, 10.02, 10, 30, 1.5, 20);
            Assert.Equal(0.0, ai.LastWaited);
        }

        [Fact]
        public void EveryEventLeavesALogLine()
        {
            Personality ai = Always("friendly");
            ai.Heard("Hurryup", 1, ahead: true);
            ai.Moved(2);
            ai.Heard("WellPlayed", 3, ahead: true);
            ai.Due(5, false, false, false);
            ai.Pause(Personality.Pace.Play, 10, 10, 30, 1.5, 15);
            string[] events = ai.Log.Select(entry => entry.Event).ToArray();
            Assert.Equal(new[] { "heard", "ignored", "heard", "scheduled", "shown", "paced" }, events);
            Assert.Contains("reply to WellPlayed", ai.Log[4].ToString());
            Assert.Contains("delay 0.90 s", ai.Log[3].ToString());
        }
    }
}

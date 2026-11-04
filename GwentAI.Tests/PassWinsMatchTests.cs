using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // MatchPoint.PassWins: the exact pass-to-win rule that runs before the
    // policy pick in play-outs.
    public class PassWinsMatchTests
    {
        [Fact]
        public void PassesWhenOpponentPassedWeLeadAndTheRoundWinsTheMatch()
        {
            Assert.True(MatchPoint.PassWins(lead: 5, ownCrowns: 1, roundIndex: 1, opponentPassed: true));
            Assert.True(MatchPoint.PassWins(lead: 1, ownCrowns: 1, roundIndex: 2, opponentPassed: true));
        }

        [Fact]
        public void RoundThreeAtOneAllIsDecidingWithoutOwnCrowns()
        {
            Assert.True(MatchPoint.PassWins(lead: 3, ownCrowns: 0, roundIndex: 2, opponentPassed: true));
        }

        [Fact]
        public void RoundOneWithNoRoundWonIsNotForced()
        {
            Assert.False(MatchPoint.PassWins(lead: 20, ownCrowns: 0, roundIndex: 0, opponentPassed: true));
            Assert.False(MatchPoint.PassWins(lead: 20, ownCrowns: 0, roundIndex: 1, opponentPassed: true));
        }

        [Fact]
        public void ATieIsNotALead()
        {
            Assert.False(MatchPoint.PassWins(lead: 0, ownCrowns: 1, roundIndex: 1, opponentPassed: true));
            Assert.False(MatchPoint.PassWins(lead: -2, ownCrowns: 1, roundIndex: 2, opponentPassed: true));
        }

        [Fact]
        public void TheSmallestLeadDecidesOnlyWhereTheRoundEndsTheMatch()
        {
            Assert.False(MatchPoint.PassWins(lead: 0, ownCrowns: 0, roundIndex: 2, opponentPassed: true));
            Assert.False(MatchPoint.PassWins(lead: 1, ownCrowns: 0, roundIndex: 1, opponentPassed: true));
            Assert.True(MatchPoint.PassWins(lead: 1, ownCrowns: 0, roundIndex: 2, opponentPassed: true));
            Assert.True(MatchPoint.PassWins(lead: 1, ownCrowns: 1, roundIndex: 0, opponentPassed: true));
        }

        [Fact]
        public void AnOpponentStillPlayingIsNotForced()
        {
            Assert.False(MatchPoint.PassWins(lead: 10, ownCrowns: 1, roundIndex: 2, opponentPassed: false));
        }

        [Fact]
        public void WithArmedFaceDownCardsTheRuleWaitsWhileTheOpponentHasOne()
        {
            // Review 2026-11-01, finding 1: the opponent passed and Toruviel lies face down; our pass would flip
            // her. With the opponent's face-down card the rule does not take the pass, so the search decides.
            Assert.False(MatchPoint.PassWins(lead: 5, ownCrowns: 1, roundIndex: 1, opponentPassed: true, opponentFaceDown: true));
            Assert.False(MatchPoint.PassWins(lead: 14, ownCrowns: 0, roundIndex: 2, opponentPassed: true, opponentFaceDown: true));
            // Without one, the rule is the old rule, case for case.
            foreach (int lead in new[] { -2, 0, 1, 5 })
            {
                foreach (int crowns in new[] { 0, 1 })
                {
                    foreach (int round in new[] { 0, 1, 2 })
                    {
                        foreach (bool passed in new[] { false, true })
                        {
                            Assert.Equal(MatchPoint.PassWins(lead, crowns, round, passed), MatchPoint.PassWins(lead, crowns, round, passed, opponentFaceDown: false));
                        }
                    }
                }
            }
        }
    }
}

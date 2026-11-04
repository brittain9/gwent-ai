using System;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // PassRules.Forbidden: which passes the heuristic rules take out, and where
    // in the tree (PassRuleSet.RootOnly confines the pass rules to the root decision).
    public class PassRulesTests
    {
        private struct Position : IPassPosition
        {
            public int RoundIndex { get; set; }
            public bool Resigns { get; set; }
            public bool OpponentPassed { get; set; }
            public int Lead { get; set; }
            public int HandCount { get; set; }
            public bool BeforeFirstPlay { get; set; }
        }

        private static PassRuleSet SevenCardHandRule(bool rootOnly)
        {
            return new PassRuleSet { EarlyPassHand = 7, EarlyPassMargin = -1, NoResign = true, RootOnly = rootOnly };
        }

        private static Position RoundOne(int hand)
        {
            return new Position { HandCount = hand };
        }

        [Fact]
        public void TheRootLosesThePassWithEightCardsUnderTheSevenCardHandRuleWhetherOrNotRootOnly()
        {
            Assert.True(PassRules.Forbidden(RoundOne(8), SevenCardHandRule(rootOnly: false), atRoot: true));
            Assert.True(PassRules.Forbidden(RoundOne(8), SevenCardHandRule(rootOnly: true), atRoot: true));
        }

        [Fact]
        public void SevenCardsMayPass()
        {
            Assert.False(PassRules.Forbidden(RoundOne(7), SevenCardHandRule(rootOnly: true), atRoot: true));
        }

        [Fact]
        public void OnePlyDownThePassStaysLegalOnlyWhenRootOnlyIsSet()
        {
            Assert.True(PassRules.Forbidden(RoundOne(8), SevenCardHandRule(rootOnly: false), atRoot: false));
            Assert.False(PassRules.Forbidden(RoundOne(8), SevenCardHandRule(rootOnly: true), atRoot: false));
        }

        [Fact]
        public void TheMarginAndFirstPlayRulesBindOnlyTheRootWhenRootOnlyIsSet()
        {
            PassRuleSet rules = new PassRuleSet { NoEarlyPass = true, EarlyPassMargin = 5, RootOnly = true };
            Position position = new Position { BeforeFirstPlay = true, Lead = 3, HandCount = 3 };
            Assert.True(PassRules.Forbidden(position, rules, atRoot: true));
            Assert.False(PassRules.Forbidden(position, rules, atRoot: false));
            position.BeforeFirstPlay = false;
            Assert.True(PassRules.Forbidden(position, rules, atRoot: true));
            Assert.False(PassRules.Forbidden(position, rules, atRoot: false));
        }

        [Fact]
        public void ASurelyLosingPassIsPrunedOnePlyDownWhenRootOnlyIsSet()
        {
            Position losing = new Position { Resigns = true, RoundIndex = 2, HandCount = 2 };
            Assert.True(PassRules.Forbidden(losing, SevenCardHandRule(rootOnly: true), atRoot: false));
            Assert.True(PassRules.Forbidden(losing, SevenCardHandRule(rootOnly: true), atRoot: true));
        }

        [Fact]
        public void RoundsAfterTheFirstAreNotBoundByTheHandRule()
        {
            Position round2 = new Position { RoundIndex = 1, HandCount = 9 };
            Assert.False(PassRules.Forbidden(round2, SevenCardHandRule(rootOnly: false), atRoot: true));
        }

        [Fact]
        public void AnOpponentWhoPassedLiftsTheHandRule()
        {
            Position position = new Position { HandCount = 9, OpponentPassed = true };
            Assert.False(PassRules.Forbidden(position, SevenCardHandRule(rootOnly: true), atRoot: true));
        }
    }

    // The card-lead yield of the hand rule (PassRuleSet.CardLead, the :rl flag):
    // with more than 7 cards the round-1 pass stays legal where it keeps a real
    // card lead (hand and playable leader less the opponent's, less one when the
    // opponent opened the round), and nowhere else.
    public class CardLeadPassRuleTests
    {
        private struct Position : IPassPosition, ICardLeadPosition
        {
            public int RoundIndex { get; set; }
            public bool Resigns { get; set; }
            public bool OpponentPassed { get; set; }
            public int Lead { get; set; }
            public int HandCount { get; set; }
            public bool BeforeFirstPlay { get; set; }
            public int OpponentHandCount { get; set; }
            public int LeaderCount { get; set; }
            public int OpponentLeaderCount { get; set; }
            public bool OpponentStarted { get; set; }
        }

        // A position with the facts of IPassPosition only, as the native state's
        // (Actions.Native.cs NativePassPosition) is.
        private struct PlainPosition : IPassPosition
        {
            public int RoundIndex { get; set; }
            public bool Resigns { get; set; }
            public bool OpponentPassed { get; set; }
            public int Lead { get; set; }
            public int HandCount { get; set; }
            public bool BeforeFirstPlay { get; set; }
        }

        // rh7 as the default player specs name it, with :rl (1), :rlN (N) or without (0).
        private static PassRuleSet HandRule(int cardLead)
        {
            return new PassRuleSet { EarlyPassHand = 7, EarlyPassMargin = -1, NoResign = true, CardLead = cardLead };
        }

        // Round 1, both leaders still playable, the opponent open.
        private static Position RoundOne(int hand, int opponentHand, int lead, bool opponentStarted = false)
        {
            return new Position { HandCount = hand, OpponentHandCount = opponentHand, Lead = lead, LeaderCount = 1, OpponentLeaderCount = 1, OpponentStarted = opponentStarted };
        }

        private static bool Forbidden(Position position, int cardLead)
        {
            return PassRules.Forbidden(position, HandRule(cardLead), atRoot: true);
        }

        [Fact]
        public void TheSpyCaseOfAlexsGameOnePassesWithTheFlagAndNotWithout()
        {
            // 2026-10-30 game 1, decision 6: the AI opened round 1, its spy drew it a
            // card; 8 cards to 7, 8-42, both leaders unplayed: a real lead of 1.
            Position spyLead = RoundOne(hand: 8, opponentHand: 7, lead: -34);
            Assert.False(Forbidden(spyLead, cardLead: 1));
            Assert.True(Forbidden(spyLead, cardLead: 0));
        }

        [Fact]
        public void AFirstTurnPassAtEvenCardsStaysForbidden()
        {
            // W2 of the 2026-10-04 catalogue: 0-0, 10 cards each, the seat opened.
            Assert.True(Forbidden(RoundOne(hand: 10, opponentHand: 10, lead: 0), cardLead: 1));
            // The W2 draft: 20-0 after one card, 9 cards to 10.
            Assert.True(Forbidden(RoundOne(hand: 9, opponentHand: 10, lead: 20), cardLead: 1));
        }

        [Fact]
        public void EvenCardsLeadingOnPointsIsNoCardLead()
        {
            // W1: the opponent takes the round with one card and the seat leaves it
            // one card up, which the strategy model counts as no gain.
            Assert.True(Forbidden(RoundOne(hand: 8, opponentHand: 8, lead: 5), cardLead: 1));
            Assert.True(Forbidden(RoundOne(hand: 8, opponentHand: 9, lead: 5), cardLead: 1));
            Assert.True(Forbidden(RoundOne(hand: 8, opponentHand: 9, lead: -20), cardLead: 1));
        }

        [Fact]
        public void TheOpponentsOpeningTurnIsNoCardLead()
        {
            // The opponent opened and played one card: 10 to 9 at the seat's first turn
            // is the mirror of the first-turn pass at 0-0.
            Assert.True(Forbidden(RoundOne(hand: 10, opponentHand: 9, lead: -5, opponentStarted: true), cardLead: 1));
            // Two opposing plays against the seat's spy: 10 to 8, a real lead of 1.
            Assert.False(Forbidden(RoundOne(hand: 10, opponentHand: 8, lead: -20, opponentStarted: true), cardLead: 1));
        }

        [Fact]
        public void ALeaderPlayedInPlaceOfAHandCardIsSpent()
        {
            // The seat opened with its leader, the opponent answered with a hand card:
            // 10 cards to 9 in hand, even in resources.
            Position ownLeaderSpent = RoundOne(hand: 10, opponentHand: 9, lead: -2);
            ownLeaderSpent.LeaderCount = 0;
            Assert.True(Forbidden(ownLeaderSpent, cardLead: 1));
            // The opponent opened with its leader, the seat played a spy, the opponent a
            // card: 10 to 9 in hand, a real lead of 1 that the hands alone would hide.
            Position opponentLeaderSpent = RoundOne(hand: 10, opponentHand: 9, lead: -15, opponentStarted: true);
            opponentLeaderSpent.OpponentLeaderCount = 0;
            Assert.False(Forbidden(opponentLeaderSpent, cardLead: 1));
        }

        [Fact]
        public void TheFlagsNumberIsTheLeadThePassMustKeep()
        {
            Position oneUp = RoundOne(hand: 8, opponentHand: 7, lead: -34);
            Position twoUp = RoundOne(hand: 9, opponentHand: 7, lead: -34);
            Assert.True(Forbidden(oneUp, cardLead: 2));
            Assert.False(Forbidden(twoUp, cardLead: 2));
        }

        [Fact]
        public void TheYieldLiftsTheHandRuleAndNoOtherRule()
        {
            // The margin rule (rm5) and the first-play rule (r1) still forbid the pass.
            Position spyLead = RoundOne(hand: 8, opponentHand: 7, lead: 3);
            Assert.True(PassRules.Forbidden(spyLead, new PassRuleSet { EarlyPassHand = 7, EarlyPassMargin = 5, CardLead = 1 }, atRoot: true));
            spyLead.BeforeFirstPlay = true;
            spyLead.Lead = -10;
            Assert.True(PassRules.Forbidden(spyLead, new PassRuleSet { NoEarlyPass = true, EarlyPassHand = 7, EarlyPassMargin = -1, CardLead = 1 }, atRoot: true));
            // A pass that loses the match for sure stays pruned in round 3 whatever the cards.
            Position resigning = new Position { RoundIndex = 2, Resigns = true, HandCount = 5, OpponentHandCount = 1 };
            Assert.True(Forbidden(resigning, cardLead: 1));
        }

        [Fact]
        public void LaterRoundsAndAPassedOpponentAreAsBefore()
        {
            foreach (int cardLead in new[] { 0, 1 })
            {
                Assert.False(Forbidden(new Position { RoundIndex = 1, HandCount = 9, OpponentHandCount = 10 }, cardLead));
                Assert.False(Forbidden(new Position { RoundIndex = 2, HandCount = 8, OpponentHandCount = 9 }, cardLead));
                Position passed = RoundOne(hand: 9, opponentHand: 9, lead: -3);
                passed.OpponentPassed = true;
                Assert.False(Forbidden(passed, cardLead));
            }
        }

        // The rule before the yield, as PassRules.Forbidden had it.
        private static bool Before(Position position, PassRuleSet rules, bool atRoot)
        {
            if (rules.NoResign && position.Resigns)
            {
                return true;
            }
            if ((rules.RootOnly && !atRoot) || position.RoundIndex != 0)
            {
                return false;
            }
            return (rules.NoEarlyPass && position.BeforeFirstPlay) ||
                   (rules.EarlyPassHand > 0 && !position.OpponentPassed && position.HandCount > rules.EarlyPassHand) ||
                   (rules.EarlyPassMargin >= 0 && !position.OpponentPassed && position.Lead >= 0 && position.Lead <= rules.EarlyPassMargin);
        }

        [Fact]
        public void WithTheFlagOffEveryPositionIsJudgedAsBefore()
        {
            foreach (int round in new[] { 0, 1, 2 })
            foreach (bool resigns in new[] { false, true })
            foreach (bool passed in new[] { false, true })
            foreach (bool first in new[] { false, true })
            foreach (bool started in new[] { false, true })
            foreach (int lead in new[] { -30, -1, 0, 1, 5, 40 })
            foreach (int hand in new[] { 0, 6, 7, 8, 10 })
            foreach (int opponentHand in new[] { 0, 7, 8, 10 })
            foreach (int leaders in new[] { 0, 1 })
            foreach (bool rootOnly in new[] { false, true })
            foreach (bool atRoot in new[] { false, true })
            {
                Position position = new Position
                {
                    RoundIndex = round, Resigns = resigns, OpponentPassed = passed, BeforeFirstPlay = first, Lead = lead, HandCount = hand,
                    OpponentHandCount = opponentHand, LeaderCount = leaders, OpponentLeaderCount = 1 - leaders, OpponentStarted = started,
                };
                PassRuleSet rules = new PassRuleSet { NoEarlyPass = first, EarlyPassHand = 7, EarlyPassMargin = lead == 1 ? 5 : -1, NoResign = true, RootOnly = rootOnly };
                Assert.Equal(Before(position, rules, atRoot), PassRules.Forbidden(position, rules, atRoot));
            }
        }

        [Fact]
        public void APositionWithoutTheCardLeadFactsServesEveryRuleWithTheFlagOff()
        {
            // The native state's pass position: no card-lead facts, so a rule set that
            // asks for the yield fails loudly instead of playing the plain rule.
            PlainPosition eight = new PlainPosition { HandCount = 8, Lead = -34 };
            Assert.True(PassRules.Forbidden(eight, HandRule(cardLead: 0), atRoot: true));
            Assert.Throws<InvalidCastException>(() => PassRules.Forbidden(eight, HandRule(cardLead: 1), atRoot: true));
        }

        [Fact]
        public void TheNativeSearchRefusesTheFlag()
        {
            Assert.Null(NativeRefusal.CardLead(0));
            Assert.Contains(":rl", NativeRefusal.CardLead(1));
            Assert.Contains(":rl", NativeRefusal.CardLead(2));
        }
    }
}

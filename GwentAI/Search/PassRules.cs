namespace GwentAI.Search
{
    // What the heuristic pass rules read from a position, one fact per
    // property so a caller computes only what a rule asks for (the hand
    // and the played cards cost a card list each).
    public interface IPassPosition
    {
        int RoundIndex { get; }
        bool Resigns { get; }
        bool OpponentPassed { get; }
        int Lead { get; }
        int HandCount { get; }
        bool BeforeFirstPlay { get; }
    }

    // What the card-lead yield of the hand rule (PassRuleSet.CardLead) reads
    // besides IPassPosition: the resources each side has left to play and who
    // opened the round. Leaders count only while they can still be played,
    // as the evaluator and the play-out count them. A separate interface so
    // that a position without these facts (the native state's, Actions.Native.cs)
    // still serves every other rule; a rule set with CardLead on reads them
    // and needs a position that has them (the native search refuses the
    // setting: NativeRefusal.CardLead).
    public interface ICardLeadPosition
    {
        int OpponentHandCount { get; }
        int LeaderCount { get; }
        int OpponentLeaderCount { get; }
        bool OpponentStarted { get; }
    }

    // The rules of SearchSettings that forbid a pass: NoEarlyPass,
    // EarlyPassHand, EarlyPassMargin (negative: off) and NoResign, and
    // CardLead (0: off), which lifts EarlyPassHand where the pass keeps a
    // card lead. RootOnly confines the first three to the root decision; NoResign
    // prunes a pass that loses for sure, which is right at any node.
    public struct PassRuleSet
    {
        public bool NoEarlyPass;
        public int EarlyPassHand;
        public int EarlyPassMargin;
        public bool NoResign;
        public bool RootOnly;
        public int CardLead;
    }

    public static class PassRules
    {
        public static bool Forbidden<TPosition>(TPosition position, PassRuleSet rules, bool atRoot) where TPosition : IPassPosition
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
                   (rules.EarlyPassHand > 0 && !position.OpponentPassed && position.HandCount > rules.EarlyPassHand &&
                    !(rules.CardLead > 0 && RealCardLead((ICardLeadPosition)position, position.HandCount) >= rules.CardLead)) ||
                   (rules.EarlyPassMargin >= 0 && !position.OpponentPassed && position.Lead >= 0 && position.Lead <= rules.EarlyPassMargin);
        }

        // The card lead a round-1 pass keeps (the yield of the hand rule,
        // PassRuleSet.CardLead, SearchSettings.EarlyPassCardLead): the seat's
        // hand and playable leader less the opponent's, less the one turn the
        // opponent is ahead by at the seat's turn when it opened the round. At
        // equal turns this is the cards one side drew more than the other
        // (spies, a tutor that draws, a leader still in hand against a spent
        // one), the card advantage of reported model.
        //
        // Why the hand rule yields there. The rule forbids a round-1 pass with
        // more than N cards while the opponent is open because the plain search
        // conceded round 1 at even cards (A2, validation record 2026-10-04: +55 Elo
        // when the rule came in). A conceded round 1 is right only when the seat
        // leaves it with more cards than the opponent (the search design
        // 3.4). After the pass the opponent can take the round with no further
        // card, so a real lead of L leaves round 1 at least L cards up: the yield
        // makes the pass legal only there, and the search still chooses. Where the
        // seat trails by many points the other choice is to spend cards on a round
        // it will not win (reported 2026-10-30 game 1, decision 6: 8 cards to 7 and
        // 34 points down; the full oracle rates the pass 0.13 or more above every
        // play in both seeds and the fair search without the rule gives it 93% of
        // its visits, log 2026-10-31 "Oracle reads for #43").
        //
        // What stays forbidden, and why: an even-card pass that only makes the
        // opponent spend one card to take the round (W1 and W2 of the 2026-10-04
        // weakness catalogue: a 0-0 pass on the first turn, a pass with a lead one
        // card covers), the concession the rule was made for. The term for the
        // opener counts the card the opponent's extra turn takes out of its hand,
        // which is no advantage: without it the second seat would show a lead of
        // one after every opposing play and could pass round 1 on its first turn.
        // A leader played instead of a hand card is a resource spent, so a seat
        // that opened with its leader shows no lead.
        private static int RealCardLead(ICardLeadPosition position, int handCount)
        {
            return handCount + position.LeaderCount - position.OpponentHandCount - position.OpponentLeaderCount - (position.OpponentStarted ? 1 : 0);
        }
    }
}

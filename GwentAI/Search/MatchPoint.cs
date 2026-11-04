namespace GwentAI.Search
{
    // Engine-free rule for play-outs (Rollout.Play, before the policy pick).
    public static class MatchPoint
    {
        // The opponent has passed, our board strictly leads (a tie is no
        // lead), and winning the round wins the match: a round already won
        // (a drawn round counts for both, so that holds too), or round 3.
        // No legal play beats a certain match win, so passing is exact,
        // unless the opponent has an armed face-down card (the overload below).
        public static bool PassWins(int lead, int ownCrowns, int roundIndex, bool opponentPassed)
        {
            return opponentPassed && lead > 0 && (ownCrowns >= 1 || roundIndex >= 2);
        }

        // The same rule where the opponent may hold an armed face-down card
        // (Belief.ArmedFaceDown, :fda): opponentFaceDown, the opponent has a
        // board card the mover cannot see. Passing is not exact then: an
        // ambush may flip on the pass (Toruviel's AfterPassedTrigger fires on
        // its owner's opponent's pass, also after its owner has passed), so
        // the rule waits and the search or the play-out policy decides.
        public static bool PassWins(int lead, int ownCrowns, int roundIndex, bool opponentPassed, bool opponentFaceDown)
        {
            return !opponentFaceDown && PassWins(lead, ownCrowns, roundIndex, opponentPassed);
        }
    }
}

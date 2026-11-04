using System.Runtime.InteropServices;

namespace GwentAI.Native
{
    // The play-out's settings (engine/include/gwent_engine_playout.h, st_playout), field for
    // field. Pure data (no engine call), so the unit tests (NativeSearchTests) reach it and
    // hold its size and offsets to the C compiler's.
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwPlayoutSettings
    {
        public int Observer, GroupPlays, HasEvaluator, HorizonRound, MaxUpdates, RootRequestId, RequestId, NTaken;
        public int NoEarlyPass, EarlyPassHand, EarlyPassMargin, NoResign, PassRulesAtRoot;
        public int ChaseLimit;
        public int Aim, OpponentStyle, OpponentAnswers, SelfPlayStyle;
        // SearchSettings.NeighbourSlots (:nb): the response from the tree continues with the slots beside the
        // player's own units that read their neighbours too (ABI 6).
        public int NeighbourSlots;
        public int ArmedFaceDown;
        public uint* Taken;
        public double PassWhenAhead, DryPass, KeepPremium, ThreatAware;
        public fixed int Reserved[8];
    }
}

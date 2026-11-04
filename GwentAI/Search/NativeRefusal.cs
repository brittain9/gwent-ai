using System.Collections.Generic;
using GwentAI.Native;

namespace GwentAI.Search
{
    // Belief flags the native search neither ports nor may ignore: a native
    // run of them would play the older algorithm under the new label
    // (native-playout-review-2026-10-19.md F2). Pure, so a test can reach it.
    public static class NativeRefusal
    {
        // ABI 8 ports created and armed face-down cards. Arena and oracle belief remain refused.
        public static string BeliefFlag(bool listOracle, bool arenaDeck, bool arenaDraftModel, bool createdFaceDown, bool armedFaceDown)
        {
            return listOracle ? "the list oracle (:oracled)"
                : arenaDraftModel ? "the arena draft model (:adraft)"
                : arenaDeck ? "the arena deck belief (:arena)"
                : null;
        }

        // The settings the native search (GWENT_NATIVE_SEARCH) does not run, as the header's
        // GW_UNPORTED_* bits: the engine refuses each bit, and the host refuses them first with
        // the names below. The play-out policy (:po, :p2, :p3) and its folded scoring (:fold) are
        // not among them: the search runs them (GwSearchAgent.RolloutNet).
        public static NativeGap SearchGaps(bool oracle, bool handOracle, bool listOracle, int worlds, bool mast,
                                           bool opponentPolicy, bool classB, bool midCut, bool rootOnly, bool searchRandom,
                                           bool arena)
        {
            NativeGap gaps = NativeGap.None;
            if (oracle) gaps |= NativeGap.Oracle;
            if (handOracle) gaps |= NativeGap.HandOracle;
            if (listOracle) gaps |= NativeGap.ListOracle;
            if (worlds > 0) gaps |= NativeGap.Worlds;
            if (mast) gaps |= NativeGap.Mast;
            if (opponentPolicy) gaps |= NativeGap.OpponentPolicy;
            if (classB) gaps |= NativeGap.ClassB;
            if (midCut) gaps |= NativeGap.Mid;
            if (rootOnly) gaps |= NativeGap.RootOnly;
            if (!searchRandom) gaps |= NativeGap.NotSplitMix;
            if (arena) gaps |= NativeGap.Arena;
            return gaps;
        }

        // The refused settings by their flags, "" when none.
        public static string Describe(NativeGap gaps)
        {
            List<string> names = new List<string>();
            if ((gaps & NativeGap.Oracle) != 0) names.Add("the oracle (:oracle)");
            if ((gaps & NativeGap.HandOracle) != 0) names.Add("the hand oracle (:oracleh)");
            if ((gaps & NativeGap.ListOracle) != 0) names.Add("the list oracle (:oracled)");
            if ((gaps & NativeGap.Worlds) != 0) names.Add("PIMC worlds");
            if ((gaps & NativeGap.Mast) != 0) names.Add("MAST");
            if ((gaps & NativeGap.OpponentPolicy) != 0) names.Add("an opponent policy (:ops)");
            if ((gaps & NativeGap.ClassB) != 0) names.Add("the class-B full horizon (:fullb)");
            if ((gaps & NativeGap.Mid) != 0) names.Add("a mid-round or rollout-turn cut");
            if ((gaps & NativeGap.RootOnly) != 0) names.Add("a root restriction (the second look)");
            if ((gaps & NativeGap.NotSplitMix) != 0) names.Add("the Mersenne search random (:norng)");
            if ((gaps & NativeGap.Arena) != 0) names.Add("the arena belief (:arena, :adraft)");
            return string.Join(", ", names.ToArray());
        }

        // The play-out policy where the stage A play-out (GWENT_NATIVE_PLAYOUT, st_playout under the managed
        // tree) is on: that call plays the heuristic play-out only. The managed tree on the native engine and the
        // native search run the policy.
        public static string PlayoutPolicy(bool policy, bool playoutOn)
        {
            return policy && playoutOn ? "a rollout policy (:po, :p2, :p3)" : null;
        }

        // The play-out policy (:po, :p2, :p3, :fold) on the native search worker (GWENT_NATIVE_WORKER, Practice's
        // workers): the search runs it (the golden, the twin and the bench identity gates show that), but no worker
        // gate does yet (worker_identity.sh and WorkerClient have no policy arm), so the managed worker takes those
        // decisions. Lift this with the gate (native-fold-review-2026-10-20.md finding 1).
        public static string WorkerPolicy(bool policy)
        {
            return policy ? "the play-out policy (:po, :p2, :p3, :fold) on the native worker (no worker gate yet)" : null;
        }

        // Exact game copies (:cx, GWENT_CLONE_EXACT=1) repair gaps of the MANAGED copy of a game
        // (the card-valued variables a copy left shared). The engine's copy is the exact copy by
        // construction (native-m4-divergence-2026-10-18: native equals the managed search with the
        // repair and differs from the plain managed copy exactly where the repair matters), so a
        // native run plays exact copies under either label. The headless host still refuses the
        // setting, as the conservative choice until a bench shows native equal to managed :cx on
        // games that meet a gap; the search worker with GWENT_NATIVE_WORKER=1 clears it on its own
        // copy of the settings and logs it (SearchWorker.Native.cs). Null when neither is set.
        public static string CloneExact(bool setting, string variable)
        {
            return setting ? "exact game copies (:cx)" : variable == "1" ? "exact game copies (GWENT_CLONE_EXACT=1)" : null;
        }

        // The tree's numbers st_search rejects: a prior temperature of 0 or less, or negative
        // prior samples (c5a3110c). Null when fine.
        public static string SearchNumbers(double priorTemperature, int priorSamples)
        {
            return priorTemperature <= 0 ? "a prior temperature of 0 or less (:ps)" : priorSamples < 0 ? "negative prior samples" : null;
        }

        // The card-lead yield of the hand rule (:rl, SearchSettings.EarlyPassCardLead) reads both
        // seats' hands and leaders and the round's opener (PassRules.ICardLeadPosition). Neither the
        // native state's pass position (Actions.Native.cs) nor the engine's pass rules (the tree's
        // and the play-out's) read them yet, so a native run would play the plain hand rule under
        // the :rl label: refused, and Practice's native worker leaves such a search to the managed
        // worker. Null when the setting is off.
        public static string CardLead(int cardLead)
        {
            return cardLead > 0 ? "the card-lead yield of the hand rule (:rl)" : null;
        }
    }
}

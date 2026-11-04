using System;
using System.Runtime.InteropServices;

namespace GwentAI.Native
{
    // ABI 8 adds created/armed face-down belief in reserved fields and public creation history.
    // ABI 7 (6 + the play-out policy, :po, :p2, :p3 and :fold: GwSearchAgent.RolloutNet and its three settings, the
    // play-out's counters in GwSearchResult; an ABI 6 library would ignore them and play the heuristic play-out under the
    // policy's label). ABI 6 (5 + :nb, neighbour slots: GwSearchSettings.NeighbourSlots and GwPlayoutSettings.NeighbourSlots
    // in reserved slots, and st_legal's new neighbourSlots argument; an ABI 5 library would ignore them and list the row
    // ends under the :nb label). ABI 5 was 4 + :odr in reserved slots: GwSearchAgent.ShuffleOpponentDeck,
    // GwDeterminize.OpponentDeckOrder; an ABI 4 library would ignore them and run :odr without the reorder): the native search (engine/include/gwent_engine_search.h, stage C of
    // the search design). The structs are the
    // header's, field for field; NativeSearchTests holds their sizes and
    // offsets to the C compiler's. Pure data (no engine call), so the unit tests
    // reach it.
    public static class NativeSearchAbi
    {
        public const uint Version = 8;

        // The library's ABI must match exactly: each version changes what crosses (the play-out
        // tables of this build are 84 doubles where ABI 3 takes 72; an ABI 6 library would ignore
        // the play-out policy's fields), so a library of any other version is refused.
        public static bool Accepts(uint libraryAbi)
        {
            return libraryAbi == Version;
        }
        public const uint TreeNone = 0xFFFFFFFFu;
        public const uint AgentNone = 0xFFFFFFFFu;
    }

    // GW_UNPORTED_*: a setting the native search does not run. The values are
    // the header's (4096, :odr, is ported: GwSearchAgent.ShuffleOpponentDeck; 32 and 8192, the play-out policy and its
    // folded scoring, are ported: GwSearchAgent.RolloutNet).
    [Flags]
    public enum NativeGap
    {
        None = 0,
        Oracle = 1,
        HandOracle = 2,
        ListOracle = 4,
        Worlds = 8,
        Mast = 16,
        OpponentPolicy = 64,
        ClassB = 128,
        Mid = 256,
        RootOnly = 512,
        NotSplitMix = 1024,
        Arena = 2048,
    }

    // What outlives one decision (search_agent_new): nets and models by path,
    // the meta decks, the belief's switches. Strings are NUL-terminated UTF-8.
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwSearchAgent
    {
        public byte* PriorNet;
        public byte* OpponentPriorNet;
        public byte* ValueNet;
        public byte* Evaluator;
        public byte* MetaJson;
        public double NetWeight;
        public double HandBias, AnswerBias;
        public int NetFromRound;
        public int KeepDeckState, PosteriorDecks, OpponentStyle, SelfPlayStyle;
        public int Unported;
        public int ShuffleOpponentDeck;
        public int CreatedFaceDown;
        // The play-out policy (SearchSettings.RolloutPolicy, RolloutPolicyFromRound, RolloutTemperature, RolloutFolded):
        // the .pnet file, the round index it acts from (0: every round), the softmax temperature and the folded scoring.
        public byte* RolloutNet;
        public double RolloutTemperature;
        public int RolloutFromRound;
        public int RolloutFolded;
        public int ArmedFaceDown, WeightedFaceDown;
    }

    // One search's settings (st_search): the request and SearchSettings.
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwSearchSettings
    {
        public uint* Prefix;
        public ushort* RememberedIds;
        public int* RememberedTemplates;
        public double Exploration;
        public double OpponentExploration;
        public double CPuct;
        public double FirstPlayReduction;
        public double PriorTemperature;
        public double Margin;
        public double PassWhenAhead;
        public double DryPass;
        public double KeepPremium;
        public double ThreatAware;
        public int Resume;
        public int Observer;
        public int RequestId;
        public int NPrefix;
        public int NRemembered;
        public int Unported;
        public int IterationBudget;
        public int PriorSamples;
        public int TreeDepth;
        public int GroupPlays;
        public int NoEarlyPass;
        public int EarlyPassHand;
        public int EarlyPassMargin;
        public int NoResign;
        public int PassRulesAtRoot;
        public int TwoRoundHorizon;
        public int MaxUpdates;
        public int TieMargin;
        public int ChaseLimit;
        public int Aim;
        public int OpponentStyle;
        public int OpponentAnswers;
        public int SelfPlayStyle;
        // SearchSettings.NeighbourSlots (:nb) (ABI 6).
        public int NeighbourSlots;
        public fixed int Reserved[8];
    }

    // What a search did; the counters are totals since resume 0.
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GwSearchResult
    {
        public int Done;
        public int Iterations;
        public int Unfinished;
        public int Evaluated;
        public int ShownMismatches;
        public int DeckStatesLost;
        public int NRoots;
        public int HasStall;
        public fixed int Stall[6];
        public fixed int ReservedA[2];
        public long Updates;
        public long Actions;
        public long PriorCalls;
        public long HiddenFallbacks;
        public long ValuePasses;
        public long CloneNs, DeterminizeNs, RunNs, DecideNs, EvaluateNs;
        public ulong RngState;
        // The play-out policy's forward passes and hidden-option fallbacks, and the opponent prior's passes (which
        // PriorCalls counts with the prior's), since the tree began.
        public long RolloutCalls;
        public long RolloutFallbacks;
        public long OpponentPriorCalls;
        public fixed int Reserved[2];
    }

    // One root statistic (RootStat); Parent is the index of the root child a
    // grandchild hangs under, -1 for a root child.
    [StructLayout(LayoutKind.Sequential)]
    public struct GwRootStat
    {
        public uint Key;
        public int Parent;
        public int Visits;
        public int MarginCount;
        public int PriorCount;
        public int Reserved;
        public double Reward;
        public double RewardSquares;
        public double Margin;
        public double MarginSquares;
        public double PriorSum;
    }
}

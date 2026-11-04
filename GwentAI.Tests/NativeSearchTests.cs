using System;
using System.Runtime.InteropServices;
using GwentAI.Native;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // GWENT_NATIVE_SEARCH: the settings the native search refuses, and the ABI 8 structs
    // against the header (engine/include/gwent_engine_search.h; the numbers are what gcc
    // prints for the header on x86-64).
    public class NativeSearchTests
    {
        [Fact]
        public void TheGapBitsAreTheHeadersValues()
        {
            Assert.Equal(1, (int)NativeGap.Oracle);
            Assert.Equal(2, (int)NativeGap.HandOracle);
            Assert.Equal(4, (int)NativeGap.ListOracle);
            Assert.Equal(8, (int)NativeGap.Worlds);
            Assert.Equal(16, (int)NativeGap.Mast);
            Assert.Equal(64, (int)NativeGap.OpponentPolicy);
            Assert.Equal(128, (int)NativeGap.ClassB);
            Assert.Equal(256, (int)NativeGap.Mid);
            Assert.Equal(512, (int)NativeGap.RootOnly);
            Assert.Equal(1024, (int)NativeGap.NotSplitMix);
            Assert.Equal(2048, (int)NativeGap.Arena);
            // Ported: :odr (4096, GwSearchAgent.ShuffleOpponentDeck), the play-out policy (32) and its folded
            // scoring (8192), both GwSearchAgent.RolloutNet. Their bits are retired in the header.
            Assert.DoesNotContain("ShuffleOpponent", Enum.GetNames(typeof(NativeGap)));
            Assert.DoesNotContain("RolloutPolicy", Enum.GetNames(typeof(NativeGap)));
            Assert.DoesNotContain("Folded", Enum.GetNames(typeof(NativeGap)));
        }

        [Fact]
        public void TheDefaultSettingsAreNotRefused()
        {
            Assert.Equal(NativeGap.None, NativeRefusal.SearchGaps(false, false, false, 0, false, false, false, false, false, true, false));
            Assert.Equal("", NativeRefusal.Describe(NativeGap.None));
        }

        [Theory]
        [InlineData(0, NativeGap.Oracle, ":oracle")]
        [InlineData(1, NativeGap.HandOracle, ":oracleh")]
        [InlineData(2, NativeGap.ListOracle, ":oracled")]
        [InlineData(3, NativeGap.Worlds, "PIMC")]
        [InlineData(4, NativeGap.Mast, "MAST")]
        [InlineData(5, NativeGap.OpponentPolicy, ":ops")]
        [InlineData(6, NativeGap.ClassB, ":fullb")]
        [InlineData(7, NativeGap.Mid, "cut")]
        [InlineData(8, NativeGap.RootOnly, "second look")]
        [InlineData(9, NativeGap.NotSplitMix, ":norng")]
        [InlineData(10, NativeGap.Arena, ":arena")]
        public void EachUnportedSettingSetsItsOwnBitAndIsNamed(int which, NativeGap expected, string name)
        {
            bool[] on = new bool[11];
            on[which] = true;
            NativeGap gaps = NativeRefusal.SearchGaps(on[0], on[1], on[2], on[3] ? 4 : 0, on[4], on[5], on[6], on[7], on[8], !on[9], on[10]);
            Assert.Equal(expected, gaps);
            Assert.Contains(name, NativeRefusal.Describe(gaps));
        }

        [Fact]
        public void SeveralGapsAreAllNamed()
        {
            string text = NativeRefusal.Describe(NativeGap.Mast | NativeGap.Arena);
            Assert.Contains("MAST", text);
            Assert.Contains(":arena", text);
        }

        [Fact]
        public unsafe void TheStructsHaveTheHeadersSizesAndOffsets()
        {
            Assert.Equal(28, Marshal.SizeOf(typeof(GwCreationTrace)));
            Assert.Equal(0, (int)Marshal.OffsetOf(typeof(GwCreationTrace), "Step"));
            Assert.Equal(16, (int)Marshal.OffsetOf(typeof(GwCreationTrace), "Template"));
            Assert.Equal(24, (int)Marshal.OffsetOf(typeof(GwCreationTrace), "ToHidden"));
            Assert.Equal(128, Marshal.SizeOf(typeof(GwSearchAgent)));
            Assert.Equal(232, Marshal.SizeOf(typeof(GwSearchSettings)));
            Assert.Equal(184, Marshal.SizeOf(typeof(GwSearchResult)));
            Assert.Equal(64, Marshal.SizeOf(typeof(GwRootStat)));
            Assert.Equal(32, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "MetaJson"));
            Assert.Equal(40, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "NetWeight"));
            Assert.Equal(48, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "HandBias"));
            Assert.Equal(64, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "NetFromRound"));
            Assert.Equal(68, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "KeepDeckState"));
            Assert.Equal(84, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "Unported"));
            Assert.Equal(88, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "ShuffleOpponentDeck"));
            Assert.Equal(92, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "CreatedFaceDown"));
            Assert.Equal(96, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "RolloutNet"));
            Assert.Equal(104, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "RolloutTemperature"));
            Assert.Equal(112, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "RolloutFromRound"));
            Assert.Equal(116, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "RolloutFolded"));
            Assert.Equal(120, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "ArmedFaceDown"));
            Assert.Equal(124, (int)Marshal.OffsetOf(typeof(GwSearchAgent), "WeightedFaceDown"));
            Assert.Equal(8, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "RememberedIds"));
            Assert.Equal(24, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "Exploration"));
            Assert.Equal(64, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "Margin"));
            Assert.Equal(96, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "ThreatAware"));
            Assert.Equal(104, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "Resume"));
            Assert.Equal(128, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "IterationBudget"));
            Assert.Equal(168, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "MaxUpdates"));
            Assert.Equal(192, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "SelfPlayStyle"));
            Assert.Equal(196, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "NeighbourSlots"));
            Assert.Equal(200, (int)Marshal.OffsetOf(typeof(GwSearchSettings), "Reserved"));
            Assert.Equal(32, (int)Marshal.OffsetOf(typeof(GwSearchResult), "Stall"));
            Assert.Equal(64, (int)Marshal.OffsetOf(typeof(GwSearchResult), "Updates"));
            Assert.Equal(136, (int)Marshal.OffsetOf(typeof(GwSearchResult), "EvaluateNs"));
            Assert.Equal(144, (int)Marshal.OffsetOf(typeof(GwSearchResult), "RngState"));
            Assert.Equal(152, (int)Marshal.OffsetOf(typeof(GwSearchResult), "RolloutCalls"));
            Assert.Equal(160, (int)Marshal.OffsetOf(typeof(GwSearchResult), "RolloutFallbacks"));
            Assert.Equal(168, (int)Marshal.OffsetOf(typeof(GwSearchResult), "OpponentPriorCalls"));
            Assert.Equal(176, (int)Marshal.OffsetOf(typeof(GwSearchResult), "Reserved"));
            Assert.Equal(24, (int)Marshal.OffsetOf(typeof(GwRootStat), "Reward"));
            Assert.Equal(56, (int)Marshal.OffsetOf(typeof(GwRootStat), "PriorSum"));
            // The play-out's settings (gwent_engine_playout.h): :nb took a reserved slot in ABI 6.
            Assert.Equal(152, Marshal.SizeOf(typeof(GwPlayoutSettings)));
            Assert.Equal(72, (int)Marshal.OffsetOf(typeof(GwPlayoutSettings), "NeighbourSlots"));
            Assert.Equal(76, (int)Marshal.OffsetOf(typeof(GwPlayoutSettings), "ArmedFaceDown"));
            Assert.Equal(80, (int)Marshal.OffsetOf(typeof(GwPlayoutSettings), "Taken"));
        }
    }
}

namespace GwentAI.Tests
{
    // The slices the host cuts a native search into: the managed search tests its stopping rule
    // before each iteration, so no slice may run past a point where the rule or the Monitor acts.
    public class NativeSearchPlanTests
    {
        [Fact]
        public void AFixedBudgetRunsInOneSlice()
        {
            Assert.Equal(1000, NativeSearchPlan.Slice(0, 1000, 1, 0, false));
            Assert.Equal(1000, NativeSearchPlan.Cap(1, 1000));
        }

        [Fact]
        public void TheCheckComparesTheLevelsTheEngineReports()
        {
            // tree_roots writes root children and their children; check-1 failed at a third level
            // (keep / card / choice) the engine never returns.
            Assert.Equal(2, NativeSearchPlan.CompareLevels);
        }

        [Fact]
        public void AClockOrTheMonitorCutsSlices()
        {
            Assert.Equal(1, NativeSearchPlan.Slice(0, 50000, 1.5, 10000, false));
            Assert.Equal(20, NativeSearchPlan.Slice(0, 1000, 1, 0, true));
            Assert.Equal(5, NativeSearchPlan.Slice(35, 1000, 1, 0, true));
            Assert.Equal(1, NativeSearchPlan.Slice(39, 1000, 1, 0, true));
        }

        [Fact]
        public void TheExtensionRunsToTheHalfBudgetThenOneAtATime()
        {
            Assert.Equal(500, NativeSearchPlan.Slice(0, 1000, 1.5, 0, false));
            Assert.Equal(1, NativeSearchPlan.Slice(500, 1000, 1.5, 0, false));
            // An odd budget: the rule first tests the extension at iteration 3 of 5 (3 / 5 >= 0.5).
            Assert.Equal(3, NativeSearchPlan.Slice(0, 5, 1.5, 0, false));
            Assert.Equal(2001, NativeSearchPlan.Cap(1.5, 1000));
        }

        [Fact]
        public void ASliceNeverSkipsAPointWhereTheRuleCanStop()
        {
            foreach (int budget in new[] { 1, 2, 5, 40, 41, 1000 })
            {
                foreach (bool monitor in new[] { false, true })
                {
                    int done = 0;
                    while (done < budget)
                    {
                        int slice = NativeSearchPlan.Slice(done, budget, 1.5, 0, monitor);
                        Assert.True(slice >= 1);
                        // The extension tests from used >= 0.5: no slice that starts at or past it spans a second test.
                        if (done * 2 >= budget)
                        {
                            Assert.Equal(1, slice);
                        }
                        else
                        {
                            Assert.True((done + slice) * 2 <= budget + 1);
                        }
                        if (monitor)
                        {
                            Assert.True(done / 20 == (done + slice - 1) / 20);
                        }
                        done += slice;
                    }
                }
            }
        }
    }
}

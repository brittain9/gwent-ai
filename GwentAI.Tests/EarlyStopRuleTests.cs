using System.Collections.Generic;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // EarlyStopRule (SearchSettings.EarlyStop, `:qs`) on synthetic root statistics: when a clocked
    // search may stop before the half-budget floor. A step's rewards have mean m and standard
    // deviation sd over its visits, so its standard error of the mean is sd / sqrt(visits).
    public class EarlyStopRuleTests
    {
        // The adaptive rule's own constants (SearchSettings.Material and Confidence).
        private const double Material = 0.01, Confidence = 2;

        private static RootStat Step(string key, int visits, double mean, double sd)
        {
            return new RootStat { Key = key, Visits = visits, Reward = mean * visits, RewardSquares = visits * (sd * sd + mean * mean) };
        }

        private static string Settled(bool mulligan, params RootStat[] ranked)
        {
            return EarlyStopRule.Settled(new List<RootStat>(ranked), mulligan, Material, Confidence);
        }

        // ---- decided positions ----

        [Fact]
        public void AWonPositionStopsWhateverTheOtherStepsAre()
        {
            // 0.985 with a standard error of 0.0015: its lower bound, 0.982, is above 0.97. The rival
            // is far below, and the pick cannot lose more than 0.03 of winning chance.
            Assert.Equal("won", Settled(false, Step("a", 3000, 0.985, 0.08), Step("b", 900, 0.90, 0.2), Step("c", 60, 0.40, 0.4)));
        }

        [Fact]
        public void AWonPositionWhoseLowerBoundIsBelowTheLineKeepsSearching()
        {
            // 0.975 over 1,000 visits with sd 0.2: error 2 * 0.0063 = 0.0126, lower bound 0.962.
            Assert.Null(Settled(false, Step("a", 1000, 0.975, 0.2), Step("b", 800, 0.97, 0.2)));
        }

        [Fact]
        public void APositionJustBelowTheLineIsNotDecided()
        {
            Assert.Null(Settled(false, Step("a", 4000, 0.955, 0.05), Step("b", 300, 0.60, 0.3)));
        }

        [Fact]
        public void ALostPositionStopsWhenNoStepHasShownAWayOut()
        {
            Assert.Equal("lost", Settled(false, Step("a", 3000, 0.012, 0.02), Step("b", 700, 0.010, 0.02), Step("c", 40, 0.015, 0.03)));
        }

        [Fact]
        public void ALostPositionWithAStepThatShowedPromiseKeepsSearching()
        {
            // c has 40 visits at 0.30: a swindle the search has not finished looking at.
            Assert.Null(Settled(false, Step("a", 3000, 0.012, 0.02), Step("b", 700, 0.010, 0.02), Step("c", 40, 0.30, 0.2)));
        }

        [Fact]
        public void ADecidedPositionNeedsEnoughVisitsOnTheMostVisitedStep()
        {
            Assert.Null(Settled(false, Step("a", EarlyStopRule.MinBestVisits - 1, 0.99, 0.01), Step("b", 400, 0.99, 0.01)));
            Assert.Equal("won", Settled(false, Step("a", EarlyStopRule.MinBestVisits, 0.99, 0.01), Step("b", 400, 0.99, 0.01)));
        }

        // ---- near ties ----

        [Fact]
        public void TwoStepsWithinTheMarginAndTightlyMeasuredAreATie()
        {
            // 0.620 and 0.617 with errors of 0.0016: the second can be better by 0.0045 - 0.003 + 0.003 at most.
            Assert.Equal("tied", Settled(false, Step("a", 4000, 0.620, 0.10), Step("b", 3800, 0.617, 0.10)));
        }

        [Fact]
        public void TwoStepsWithinTheMarginButLooselyMeasuredAreNotYetATie()
        {
            // sd 0.45 over 1,500 visits: the order can still change by 0.03.
            Assert.Null(Settled(false, Step("a", 1500, 0.620, 0.45), Step("b", 1450, 0.617, 0.45)));
        }

        [Fact]
        public void StepsMoreThanTheMarginApartAreNotATie()
        {
            Assert.Null(Settled(false, Step("a", 4000, 0.640, 0.10), Step("b", 3800, 0.617, 0.10)));
        }

        [Fact]
        public void ASingleContenderIsAClearFavouriteNotATie()
        {
            // b has 2% of a's visits: the tree has moved away from it, and the half-budget rule decides.
            Assert.Null(Settled(false, Step("a", 4900, 0.620, 0.10), Step("b", 100, 0.619, 0.10)));
        }

        [Fact]
        public void AThirdContenderThatCouldOvertakeBlocksTheTie()
        {
            Assert.Null(Settled(false, Step("a", 4000, 0.620, 0.10), Step("b", 3800, 0.617, 0.10), Step("c", 1100, 0.615, 0.45)));
        }

        // ---- contested positions ----

        [Fact]
        public void AContestedPositionWithAClearLeaderKeepsTheHalfBudgetFloor()
        {
            Assert.Null(Settled(false, Step("a", 5000, 0.62, 0.45), Step("b", 2500, 0.55, 0.45), Step("c", 800, 0.51, 0.45)));
        }

        [Fact]
        public void FewerThanTwoStepsAreNotSettledHere()
        {
            Assert.Null(Settled(false, Step("a", 5000, 0.99, 0.01)));
        }

        // ---- mulligans ----

        [Fact]
        public void AMulliganWhoseStepsSpreadMoreThanTheMarginNeverStops()
        {
            // Won at 0.985 for a play, but the second step is 0.047 lower: a mulligan stays open.
            RootStat[] spread = { Step("a", 3000, 0.985, 0.05), Step("b", 800, 0.938, 0.1) };
            Assert.Equal("won", Settled(false, spread));
            Assert.Null(Settled(true, spread));
        }

        [Fact]
        public void AMulliganWithEveryStepWithinTheMarginStopsWhenDecided()
        {
            Assert.Equal("won", Settled(true, Step("a", 3000, 0.985, 0.05), Step("b", 800, 0.981, 0.05), Step("c", 30, 0.979, 0.05)));
        }

        [Fact]
        public void AMulligansRareStepsCountInItsSpread()
        {
            // A step with 12 visits is no contender for a play's tie, but it is one of the mulligan's options.
            RootStat[] steps = { Step("a", 3000, 0.985, 0.05), Step("b", 800, 0.984, 0.05), Step("c", 12, 0.60, 0.3) };
            Assert.Equal("won", Settled(false, steps));
            Assert.Null(Settled(true, steps));
        }

        // ---- what a decision's record says ----

        [Fact]
        public void TheNoteNamesTheStepThatWouldBePlayedItsMeanAndTheVisitsSoFar()
        {
            List<RootStat> ranked = new List<RootStat> { Step("a", 3000, 0.985, 0.05), Step("b", 800, 0.90, 0.1) };
            EarlyStopNote note = EarlyStopNote.Of(EarlyStopRule.Won, 1520, ranked, true);
            Assert.Equal((EarlyStopRule.Won, 1520L, 3800, "a", true), (note.Reason, note.Ms, note.Visits, note.Key, note.Stopped));
            Assert.Equal(0.985, note.Mean, 12);
        }

        [Fact]
        public void ARecordOnlyNoteSaysTheSearchRanOn()
        {
            Assert.False(EarlyStopNote.Of(EarlyStopRule.Tied, 2100, new List<RootStat> { Step("a", 2000, 0.6, 0.1), Step("b", 1900, 0.6, 0.1) }, false).Stopped);
        }

        // ---- one look of a search: the flag-on wiring both callers share (Ismcts.StopEarly, WorkerSearch.AwaitStop) ----

        private static readonly RootStat[] WonRoot = { Step("a", 3000, 0.985, 0.05), Step("b", 900, 0.90, 0.2) };
        private static readonly RootStat[] OpenRoot = { Step("a", 3000, 0.62, 0.45), Step("b", 1500, 0.55, 0.45) };

        // A look at 20 s of clock, 4 s in (a share of 0.2) with the extension on; reads counts the calls to the roots.
        private static bool Look(bool stop, bool shadow, RootStat[] root, ref EarlyStopNote note, ref int reads, int timeMs = 20000, int workMs = 0, double extend = 1.5, bool mulligan = false)
        {
            int seen = 0;
            bool result = EarlyStopRule.Look(stop, shadow, timeMs, workMs, extend, mulligan, 0.2, 4000, () => { seen++; return new List<RootStat>(root); }, Material, Confidence, ref note);
            reads += seen;
            return result;
        }

        [Fact]
        public void TheStopFlagStopsAClockedSearchOnASettledRootAndNotesIt()
        {
            EarlyStopNote note = null;
            int reads = 0;
            Assert.True(Look(true, false, WonRoot, ref note, ref reads));
            Assert.Equal((EarlyStopRule.Won, 4000L, "a", true), (note.Reason, note.Ms, note.Key, note.Stopped));
            // A stopped search keeps saying stop (the coordinator asks again at its next poll).
            Assert.True(Look(true, false, WonRoot, ref note, ref reads));
            Assert.Equal(1, reads);
        }

        [Fact]
        public void TheRecordOnlyFlagNotesTheLookOnceAndNeverStops()
        {
            EarlyStopNote note = null;
            int reads = 0;
            Assert.False(Look(false, true, WonRoot, ref note, ref reads));
            Assert.NotNull(note);
            Assert.False(note.Stopped);
            EarlyStopNote first = note;
            Assert.False(Look(false, true, WonRoot, ref note, ref reads));
            Assert.Same(first, note);
            Assert.Equal(1, reads);
        }

        [Fact]
        public void WithNeitherFlagTheRootsAreNeverReadAndNothingIsNoted()
        {
            EarlyStopNote note = null;
            int reads = 0;
            Assert.False(Look(false, false, WonRoot, ref note, ref reads));
            Assert.Null(note);
            Assert.Equal(0, reads);
        }

        [Fact]
        public void AnUnsettledRootKeepsASearchWithEitherFlagGoing()
        {
            foreach (bool stop in new[] { true, false })
            {
                EarlyStopNote note = null;
                int reads = 0;
                Assert.False(Look(stop, !stop, OpenRoot, ref note, ref reads));
                Assert.Null(note);
                Assert.Equal(1, reads);
            }
        }

        [Fact]
        public void AFlagWithoutAClockOrUnderAWorkBudgetOrInAWorkerNeverReadsTheRoots()
        {
            foreach ((int timeMs, int workMs, double extend) in new[] { (0, 0, 1.5), (20000, 5000, 1.5), (20000, 0, 1.0) })
            {
                EarlyStopNote note = null;
                int reads = 0;
                Assert.False(Look(true, false, WonRoot, ref note, ref reads, timeMs, workMs, extend));
                Assert.False(Look(false, true, WonRoot, ref note, ref reads, timeMs, workMs, extend));
                Assert.Null(note);
                Assert.Equal(0, reads);
            }
        }

        [Fact]
        public void ALookOfAMulliganUsesTheMulliganSpreadRule()
        {
            EarlyStopNote note = null;
            int reads = 0;
            Assert.False(Look(true, false, new[] { Step("a", 3000, 0.985, 0.05), Step("b", 800, 0.938, 0.1) }, ref note, ref reads, mulligan: true));
            Assert.Null(note);
        }

        // ---- when the rule looks ----

        [Theory]
        [InlineData(true, 20000, 0, 1.5, 0.075, true)]
        [InlineData(true, 20000, 0, 1.5, 0.30, true)]
        [InlineData(false, 20000, 0, 1.5, 0.30, false)]   // the flag is off
        [InlineData(true, 0, 0, 1.5, 0.30, false)]         // no clock: a fixed-iteration search plays as before
        [InlineData(true, 0, 5000, 1.5, 0.30, false)]      // a work budget is read at checkpoints, not on the clock
        [InlineData(true, 20000, 5000, 1.5, 0.30, false)]
        [InlineData(true, 20000, 0, 1.0, 0.30, false)]     // a worker (Extend 1) leaves the rule to its coordinator
        [InlineData(true, 20000, 0, 1.5, 0.07, false)]     // before the floor
        [InlineData(true, 20000, 0, 1.5, 0.50, false)]     // from half the budget the adaptive rule takes over
        [InlineData(true, 20000, 0, 1.5, 0.90, false)]
        public void TheRuleLooksOnlyOnTheClockBetweenTheFloorAndHalfTheBudget(bool flag, int timeMs, int workMs, double extend, double used, bool looks)
        {
            Assert.Equal(looks, EarlyStopRule.Looks(flag, timeMs, workMs, extend, used));
        }
    }
}

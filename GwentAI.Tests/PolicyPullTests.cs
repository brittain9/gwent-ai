using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // PolicyPullRule.Choose (SearchSettings.PolicyPull, Ataraxos eq. 8) on a
    // hand-built root of three steps: the most visited step A, a close rival
    // B the net prefers, and a rarely visited step C.
    public class PolicyPullTests
    {
        private const double Beta = 0.02;

        private static RootStat Stat(string key, int visits, double mean, double prior)
        {
            return new RootStat
            {
                Key = key, Visits = visits, Reward = mean * visits, RewardSquares = visits * mean * mean,
                PriorSum = prior * 8, PriorCount = 8,
            };
        }

        private static List<RootStat> Root(double priorA = 0.1, double priorB = 0.8, double priorC = 0.1) => new List<RootStat>
        {
            Stat("A", 500, 0.52, priorA),
            Stat("B", 450, 0.515, priorB),
            Stat("C", 50, 0.40, priorC),
        };

        [Fact]
        public void ThePullTakesTheStepTheNetPrefersWhenTheValuesAreClose()
        {
            int chosen = PolicyPullRule.Choose(Root(), Beta, out double[] scores);
            Assert.Equal(1, chosen);
            Assert.Equal(3, scores.Length);
            // The formula as coded: q + alpha ln rho + beta ln pi, alpha = beta / 10, rho = visits / 1000.
            double alpha = Beta * PolicyPullRule.ReferenceShare;
            Assert.Equal(0.52 + alpha * Math.Log(0.5) + Beta * Math.Log(0.1), scores[0], 12);
            Assert.Equal(0.515 + alpha * Math.Log(0.45) + Beta * Math.Log(0.8), scores[1], 12);
            Assert.Equal(0.40 + alpha * Math.Log(0.05) + Beta * Math.Log(0.1), scores[2], 12);
            Assert.True(scores[1] > scores[0] && scores[0] > scores[2]);
        }

        [Fact]
        public void TheMostVisitedStepStandsWhenTheNetAgrees()
        {
            Assert.Equal(0, PolicyPullRule.Choose(Root(priorA: 0.8, priorB: 0.1), Beta, out _));
        }

        [Fact]
        public void AWeightOfZeroIsNoRule()
        {
            Assert.Equal(-1, PolicyPullRule.Choose(Root(), 0, out double[] scores));
            Assert.Null(scores);
            Assert.Equal(-1, PolicyPullRule.Choose(Root(), -0.02, out _));
        }

        [Fact]
        public void WithoutAPriorAtTheRootTheRuleDoesNotApply()
        {
            List<RootStat> root = Root();
            foreach (RootStat stat in root)
            {
                stat.PriorSum = 0;
                stat.PriorCount = 0;
            }
            Assert.Equal(-1, PolicyPullRule.Choose(root, Beta, out double[] scores));
            Assert.Null(scores);
        }

        [Fact]
        public void AStepThePriorNeverScoredTakesAUniformShare()
        {
            List<RootStat> root = Root();
            root[1].PriorSum = 0;
            root[1].PriorCount = 0;
            PolicyPullRule.Choose(root, Beta, out double[] scores);
            double alpha = Beta * PolicyPullRule.ReferenceShare;
            Assert.Equal(0.515 + alpha * Math.Log(0.45) + Beta * Math.Log(1.0 / 3), scores[1], 12);
        }

        [Fact]
        public void AnUnvisitedStepIsNeverChosen()
        {
            List<RootStat> root = Root();
            root.Add(new RootStat { Key = "D", Visits = 0, PriorSum = 8, PriorCount = 8 });
            int chosen = PolicyPullRule.Choose(root, Beta, out double[] scores);
            Assert.Equal(1, chosen);
            Assert.Equal(double.NegativeInfinity, scores[3]);
        }

        [Fact]
        public void TheRecordNamesTheChoiceBeforeAndAfterAndEveryStep()
        {
            PolicyPullRecord record = PolicyPullRule.Describe(Root(), Beta, true, out int index);
            Assert.Equal(1, index);
            Assert.Null(record.Skipped);
            Assert.Equal(Beta, record.Beta);
            Assert.Equal(Beta * PolicyPullRule.ReferenceShare, record.Alpha);
            Assert.Equal(("A", "B", true), (record.First, record.Chosen, record.Changed));
            Assert.Equal(new[] { "A", "B", "C" }, record.Steps.Select(step => (string)step[0]).ToArray());
            Assert.Equal(new object[] { "B", 450, 0.515, 0.8 }, record.Steps[1].Take(4).ToArray());
            PolicyPullRecord same = PolicyPullRule.Describe(Root(priorA: 0.8, priorB: 0.1), Beta, true, out index);
            Assert.Equal(0, index);
            Assert.Equal(("A", "A", false), (same.First, same.Chosen, same.Changed));
        }

        [Fact]
        public void AConfiguredPullThatDoesNotApplySaysWhyInTheRecord()
        {
            // No prior net loaded (a build whose prior failed to load).
            PolicyPullRecord record = PolicyPullRule.Describe(Root(), Beta, false, out int index);
            Assert.Equal(-1, index);
            Assert.Equal(PolicyPullRule.NoPriorNet, record.Skipped);
            Assert.False(record.Changed);
            Assert.Null(record.Steps);
            // A prior net, but no root step carries a sample (a stale worker pool's roots).
            List<RootStat> root = Root();
            foreach (RootStat stat in root)
            {
                stat.PriorSum = 0;
                stat.PriorCount = 0;
            }
            record = PolicyPullRule.Describe(root, Beta, true, out index);
            Assert.Equal(-1, index);
            Assert.Equal(PolicyPullRule.NoPriorSample, record.Skipped);
            Assert.Equal(Beta, record.Beta);
        }

        [Fact]
        public void TiesKeepTheSearchsChoice()
        {
            List<RootStat> root = new List<RootStat> { Stat("A", 500, 0.5, 0.5), Stat("B", 500, 0.5, 0.5) };
            Assert.Equal(0, PolicyPullRule.Choose(root, Beta, out _));
            Assert.Equal(-1, PolicyPullRule.Choose(new List<RootStat> { Stat("A", 500, 0.5, 0.5) }, Beta, out _));
        }
    }
}

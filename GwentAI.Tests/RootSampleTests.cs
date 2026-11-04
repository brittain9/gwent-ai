using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // RootSampleRule (SearchSettings.RootSample, `:rsT`, Practice's Easy tier)
    // on hand-built roots: which steps the draw may take, what chance each has,
    // and that the draw is a function of the seed.
    public class RootSampleTests
    {
        private const int PlayCard = 3;

        private static RootStat Stat(string key, int visits, double mean, double prior, int priorCount = 8)
        {
            return new RootStat
            {
                Key = key, Visits = visits, Reward = mean * visits, RewardSquares = visits * mean * mean,
                PriorSum = prior * priorCount, PriorCount = priorCount,
            };
        }

        // The softmax of scores at a temperature, as PolicyNet.Probabilities draws the prior.
        private static double[] Softmax(double[] scores, double temperature)
        {
            double top = scores.Max();
            double[] e = scores.Select(s => Math.Exp((s - top) / temperature)).ToArray();
            double total = e.Sum();
            return e.Select(x => x / total).ToArray();
        }

        [Fact]
        public void OffItDoesNotApply()
        {
            List<RootStat> root = new List<RootStat> { Stat("A", 100, 0.5, 0.5), Stat("B", 90, 0.5, 0.5) };
            Assert.Equal(-1, RootSampleRule.Choose(root, 0, 1, 7, 0, PlayCard, out double[] chances));
            Assert.Null(chances);
            Assert.Equal(-1, RootSampleRule.Choose(root, -1, 1, 7, 0, PlayCard, out _));
            Assert.Equal(-1, RootSampleRule.Choose(root.Take(1).ToList(), 1, 1, 7, 0, PlayCard, out _));
        }

        [Fact]
        public void WithoutPriorSamplesItSaysWhy()
        {
            List<RootStat> root = new List<RootStat> { Stat("A", 100, 0.5, 0, 0), Stat("B", 90, 0.5, 0, 0) };
            RootSampleRecord none = RootSampleRule.Describe(root, 1, 1, true, 7, 0, PlayCard, out int index);
            Assert.Equal(-1, index);
            Assert.Equal(RootSampleRule.NoPriorSample, none.Skipped);
            RootSampleRecord noNet = RootSampleRule.Describe(root, 1, 1, false, 7, 0, PlayCard, out index);
            Assert.Equal(-1, index);
            Assert.Equal(RootSampleRule.NoPriorNet, noNet.Skipped);
        }

        // A step below the guard, never visited, or visited under MinShare of
        // the root's visits is never drawn, whatever its prior.
        [Fact]
        public void TheGuardAndTheVisitsBoundTheDraw()
        {
            List<RootStat> root = new List<RootStat>
            {
                Stat("A", 120, 0.60, 0.05),
                Stat("B", 60, 0.55, 0.15),
                Stat("C", 15, 0.60 - RootSampleRule.Guard - 0.001, 0.70),
                Stat("D", 0, 0, 0.10),
                // 1 visit of 196: under 1%, though its mean is the best.
                Stat("E", 1, 0.90, 0.90),
            };
            HashSet<int> drawn = new HashSet<int>();
            for (int seed = 0; seed < 2000; seed++)
            {
                drawn.Add(RootSampleRule.Choose(root, 1, 1, seed, 0, PlayCard, out double[] chances));
                Assert.Equal(0, chances[2]);
                Assert.Equal(0, chances[3]);
                Assert.Equal(0, chances[4]);
                Assert.Equal(1, chances.Sum(), 12);
            }
            Assert.Equal(new HashSet<int> { 0, 1 }, drawn);
        }

        // The search's choice stays in the draw even with no prior to speak of.
        [Fact]
        public void TheChoiceIsAlwaysACandidate()
        {
            List<RootStat> root = new List<RootStat> { Stat("A", 10, 0.2, 0), Stat("B", 9, 0.95, 1) };
            RootSampleRule.Choose(root, 1, 1, 3, 0, PlayCard, out double[] chances);
            Assert.True(chances[0] > 0);
            Assert.Equal(1, chances.Sum(), 12);
        }

        // The temperature is the raw net's: a prior the search flattened (:ps6.7, the
        // installed sp5b form) is sharpened back, so `:rs1` draws softmax(scores), not
        // the near-even flattened prior.
        [Fact]
        public void TheTemperatureUndoesTheSearchsPriorTemperature()
        {
            double[] scores = { 3.0, 1.0, 0.0, -1.0 };
            double[] flat = Softmax(scores, 6.7);
            Assert.True(flat.Max() < 0.4);
            List<RootStat> root = scores.Select((_, i) => Stat(((char)('A' + i)).ToString(), 100 - i, 0.5, flat[i], 1)).ToList();
            foreach (double t in new[] { 1.0, 0.5, 2.0 })
            {
                RootSampleRule.Choose(root, t, 6.7, 11, 0, PlayCard, out double[] chances);
                double[] raw = Softmax(scores, t);
                for (int i = 0; i < scores.Length; i++)
                {
                    Assert.Equal(raw[i], chances[i], 9);
                }
            }
            RootSampleRule.Choose(root, 1, 6.7, 11, 0, PlayCard, out double[] one);
            Assert.True(one[0] > 0.8);
        }

        [Fact]
        public void TheDrawIsAFunctionOfTheSeedAndFollowsTheChances()
        {
            List<RootStat> root = new List<RootStat> { Stat("pass", 100, 0.55, 0.2), Stat("card a", 80, 0.55, 0.5), Stat("card b", 60, 0.54, 0.3) };
            int[] counts = new int[3];
            const int Draws = 6000;
            for (int seed = 0; seed < Draws; seed++)
            {
                int first = RootSampleRule.Choose(root, 1, 1, seed, 0, PlayCard, out double[] chances);
                Assert.Equal(first, RootSampleRule.Choose(root.ToList(), 1, 1, seed, 0, PlayCard, out _));
                counts[first]++;
            }
            double[] expected = { 0.2, 0.5, 0.3 };
            for (int i = 0; i < 3; i++)
            {
                Assert.InRange(counts[i] / (double)Draws, expected[i] - 0.03, expected[i] + 0.03);
            }
        }

        // The draw walks the steps in key order, so the order the root ranks them in
        // does not change which step a seed draws.
        [Fact]
        public void TheRankOrderOfEqualStepsDoesNotChangeTheDraw()
        {
            RootStat a = Stat("a", 50, 0.5, 0.4), b = Stat("b", 50, 0.5, 0.6);
            for (int seed = 0; seed < 200; seed++)
            {
                int ab = RootSampleRule.Choose(new List<RootStat> { a, b }, 1, 1, seed, 0, PlayCard, out _);
                int ba = RootSampleRule.Choose(new List<RootStat> { b, a }, 1, 1, seed, 0, PlayCard, out _);
                Assert.Equal(ab == 0 ? "a" : "b", ba == 0 ? "b" : "a");
            }
        }

        [Fact]
        public void TheRecordNamesEveryStepAndTheDrawnOne()
        {
            List<RootStat> root = new List<RootStat> { Stat("A", 100, 0.5, 0.5), Stat("B", 90, 0.5, 0.5) };
            RootSampleRecord record = RootSampleRule.Describe(root, 1, 1, true, 5, 0, PlayCard, out int index);
            Assert.Null(record.Skipped);
            Assert.Equal(2, record.Steps.Count);
            Assert.Equal("A", record.First);
            Assert.Equal(root[index].Key, record.Chosen);
            Assert.Equal(index != 0, record.Changed);
            Assert.Equal(RootSampleRule.Guard, record.Guard);
        }
    }
}

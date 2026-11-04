using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // Coach mode's rules (Coach, the client integration): the switch, the
    // options, the cap, the verdict of one decision, the game's summary,
    // the step keys and the record's shape the review page reads.
    public class CoachTests
    {
        private static Coach.Root Step(string key, int visits, double mean, double? error = 0.01)
        {
            return new Coach.Root { Key = key, Visits = visits, Mean = mean, Error = error };
        }

        // A searched decision: the coach's best step first, then the human's.
        private static Coach.Decision Decided(string human, params Coach.Root[] steps)
        {
            Coach.Decision decision = new Coach.Decision { HumanKey = human, HumanText = human, BestText = steps.Length > 0 ? steps[0].Key : null, Round = 2 };
            decision.Steps = steps.ToList();
            Coach.Judge(decision);
            return decision;
        }

        private static Dictionary<string, string> Env(params string[] pairs)
        {
            Dictionary<string, string> env = new Dictionary<string, string>();
            for (int i = 0; i < pairs.Length; i += 2)
            {
                env[pairs[i]] = pairs[i + 1];
            }
            return env;
        }

        private static string Read(Dictionary<string, string> env, string name)
        {
            return env.TryGetValue(name, out string value) ? value : null;
        }

        [Fact]
        public void IsOnOnlyWhenTheVariableIsOneAndNoBenchRuns()
        {
            Assert.False(Coach.On(name => Read(Env(), name)));
            Assert.False(Coach.On(name => Read(Env(Coach.Variable, "0"), name)));
            Assert.False(Coach.On(name => Read(Env(Coach.Variable, "true"), name)));
            Assert.True(Coach.On(name => Read(Env(Coach.Variable, "1"), name)));
            Assert.False(Coach.On(name => Read(Env(Coach.Variable, "1", "GWENT_BENCH", "screen/shard-0"), name)));
        }

        [Fact]
        public void OptionsKeepTheirDefaultsWhenUnsetOrUnreadable()
        {
            Coach.Options defaults = Coach.Read(name => Read(Env(), name));
            Assert.Equal(25000, defaults.HintAfterMs);
            Assert.Equal(20000, defaults.CapMs);
            Assert.Equal("H", defaults.Key);
            Assert.Empty(defaults.Problems);

            Coach.Options set = Coach.Read(name => Read(Env(Coach.HintVariable, "0", Coach.CapVariable, "8000", Coach.KeyVariable, "F1"), name));
            Assert.Equal(0, set.HintAfterMs);
            Assert.Equal(8000, set.CapMs);
            Assert.Equal("F1", set.Key);

            Coach.Options bad = Coach.Read(name => Read(Env(Coach.HintVariable, "soon", Coach.CapVariable, "100"), name));
            Assert.Equal(25000, bad.HintAfterMs);
            Assert.Equal(20000, bad.CapMs);
            Assert.Equal(2, bad.Problems.Count);
        }

        // The coach never searches longer than the AI's own longest think.
        [Theory]
        [InlineData(20000, 20000, 1.5, 20000)]
        [InlineData(20000, 10000, 1.5, 15000)]
        [InlineData(20000, 4000, 1.0, 4000)]
        [InlineData(8000, 0, 1.5, 8000)]
        public void TheCapIsTheAskedCapAtMostTheAisLongestThink(int asked, int aiBudget, double extend, int cap)
        {
            Assert.Equal(cap, Coach.Cap(asked, aiBudget, extend));
        }

        private static readonly TierBudget Practice = new TierBudget { ThinkMs = 20000, Iterations = 50000, Extend = 1.5, RootSample = 0 };

        // Beside an Easy or Normal opponent the coach keeps the budget before
        // the tier (the clock unscaled, Practice's cap), never their draw
        // from the prior: a weak tier never makes a weak teacher.
        [Theory]
        [InlineData("easy")]
        [InlineData("normal")]
        public void BesideATierBelowFullStrengthTheCoachKeepsTheUntieredBudget(string name)
        {
            Tier tier = Tiers.Parse(name);
            TierBudget ai = Tiers.Apply(tier, Practice);
            Assert.True(ai.Iterations < Practice.Iterations && ai.ThinkMs < Practice.ThinkMs);

            TierBudget coach = Coach.Budget(tier, ai, Practice.Iterations);

            Assert.Equal(Practice.ThinkMs, coach.ThinkMs);
            Assert.Equal(Practice.Iterations, coach.Iterations);
            Assert.Equal(Practice.Extend, coach.Extend);
            Assert.Equal(0, coach.RootSample);
        }

        // At full strength (no tier, Hard, Impossible) the coach's budget is
        // the AI's own, so it is never above it; a root sample is never the
        // coach's (its hint is the search's choice).
        [Theory]
        [InlineData(null)]
        [InlineData("hard")]
        [InlineData("impossible")]
        public void AtFullStrengthTheCoachKeepsTheAisBudgetWithoutTheRootSample(string name)
        {
            Tier tier = Tiers.Parse(name);
            TierBudget ai = Tiers.Apply(tier, Practice);
            ai.RootSample = 1;

            TierBudget coach = Coach.Budget(tier, ai, Practice.Iterations);

            Assert.Equal(ai.ThinkMs, coach.ThinkMs);
            Assert.Equal(ai.Iterations, coach.Iterations);
            Assert.Equal(ai.Extend, coach.Extend);
            Assert.Equal(0, coach.RootSample);
        }

        [Fact]
        public void SeedsDependOnTheGameSeedAndDecisionAlone()
        {
            Assert.Equal(Coach.Seed(12345, 3), Coach.Seed(12345, 3));
            Assert.NotEqual(Coach.Seed(12345, 3), Coach.Seed(12345, 4));
            Assert.NotEqual(Coach.Seed(12345, 3), Coach.Seed(12346, 3));
            Assert.True(Enumerable.Range(0, 1000).All(n => Coach.Seed(-7, n) >= 0));
        }

        [Theory]
        [InlineData("play 123:4 P1 Melee 2", "card 123:4")]
        [InlineData("play 123:4+2 P2 Siege 0", "card 123:4+2")]
        [InlineData("pass", null)]
        [InlineData("card 123:4", null)]
        [InlineData(null, null)]
        public void APlayStepNamesItsCardStep(string play, string card)
        {
            Assert.Equal(card, Coach.CardKeyOfPlay(play));
        }

        [Fact]
        public void TheCoachsOwnStepIsBest()
        {
            Coach.Decision decision = Decided("pass", Step("pass", 900, 0.61), Step("card 1:2", 100, 0.40));
            Assert.Equal(Coach.Verdict.Best, decision.Verdict);
            Assert.Equal(0, decision.Loss);
        }

        [Fact]
        public void AClearLossIsGradedByItsSize()
        {
            Assert.Equal(Coach.Verdict.Inaccuracy, Decided("b", Step("a", 900, 0.60), Step("b", 300, 0.55)).Verdict);
            Assert.Equal(Coach.Verdict.Mistake, Decided("b", Step("a", 900, 0.60), Step("b", 300, 0.45)).Verdict);
            Assert.Equal(Coach.Verdict.Blunder, Decided("b", Step("a", 900, 0.60), Step("b", 300, 0.30)).Verdict);
        }

        // Within GoodLoss, or not clearly worse at two standard errors, a
        // step is good: few visits do not convict a step.
        [Fact]
        public void ASmallOrUncertainLossIsGood()
        {
            Assert.Equal(Coach.Verdict.Good, Decided("b", Step("a", 900, 0.60), Step("b", 300, 0.58)).Verdict);
            Coach.Decision noisy = Decided("b", Step("a", 900, 0.60, 0.01), Step("b", 4, 0.40, 0.2));
            Assert.Equal(Coach.Verdict.Good, noisy.Verdict);
            Assert.Equal(0.2, noisy.Loss.Value, 6);
        }

        [Fact]
        public void AStepTheSearchDidNotMeasureIsUnmeasured()
        {
            // Left out of the root (the AI's pass rules), one visit, or no match.
            Assert.Equal(Coach.Verdict.Unmeasured, Decided("pass", Step("a", 900, 0.60), Step("b", 100, 0.5)).Verdict);
            Assert.Equal(Coach.Verdict.Unmeasured, Decided("b", Step("a", 900, 0.60), Step("b", 1, 0.1, null)).Verdict);
            Assert.Equal(Coach.Verdict.Unmeasured, Decided(null, Step("a", 900, 0.60)).Verdict);
        }

        [Fact]
        public void APassThatWinsTheMatchHasNoMeans()
        {
            Coach.Decision took = new Coach.Decision { HumanKey = "pass", PassWins = true, Steps = { Step("pass", 0, 0) } };
            Coach.Judge(took);
            Assert.Equal(Coach.Verdict.Best, took.Verdict);
            Coach.Decision played = new Coach.Decision { HumanKey = "card 1:2", PassWins = true, Steps = { Step("pass", 0, 0) } };
            Coach.Judge(played);
            Assert.Equal(Coach.Verdict.Unmeasured, played.Verdict);
            Assert.Null(played.Record()["best_mean"]);
            Assert.Equal("Coach: pass now, it wins the match", Coach.HintText("pass", null, passWins: true));
        }

        // Accuracy counts the measured decisions made without a hint; the
        // worst is the largest clear loss among them.
        [Fact]
        public void TheSummaryCountsUnhintedMeasuredDecisions()
        {
            List<Coach.Decision> decisions = new List<Coach.Decision>
            {
                Decided("a", Step("a", 900, 0.60), Step("b", 300, 0.30)),
                Decided("b", Step("a", 900, 0.60), Step("b", 300, 0.45)),
                Decided("b", Step("a", 900, 0.70), Step("b", 300, 0.40)),
                Decided("pass", Step("a", 900, 0.60)),
                Decided("b", Step("a", 900, 0.90), Step("b", 300, 0.10)),
            };
            decisions[2].Round = 3;
            // A hint showed before the last decision's move: not counted.
            decisions[4].HintMs = 1000;
            decisions[4].HumanMs = 5000;
            for (int i = 0; i < decisions.Count; i++)
            {
                decisions[i].Index = i;
            }
            Coach.Summary summary = Coach.Summarize(decisions);
            Assert.Equal(5, summary.Decisions);
            Assert.Equal(1, summary.Hinted);
            Assert.Equal(3, summary.Measured);
            Assert.Equal(1, summary.OnTarget);
            Assert.Equal(1 / 3.0, summary.Accuracy.Value, 6);
            Assert.Same(decisions[2], summary.Worst);
            Assert.Equal("Coach: 1 of 3 decisions on target (33%), 1 hint", summary.Lines[0]);
            Assert.Equal("Biggest blunder, round 3: b (40%); better: a (70%)", summary.Lines[1]);
            Assert.Equal(2, summary.Record()["worst"]);
        }

        [Fact]
        public void AGameWithoutAClearLossSaysSo()
        {
            Coach.Summary clean = Coach.Summarize(new List<Coach.Decision> { Decided("a", Step("a", 900, 0.6), Step("b", 9, 0.5)) });
            Assert.Null(clean.Worst);
            Assert.Equal("No clear mistake this game. Well played!", clean.Lines[1]);
            Coach.Summary empty = Coach.Summarize(new List<Coach.Decision>());
            Assert.Null(empty.Accuracy);
            Assert.StartsWith("Coach: no decision measured", empty.Lines[0]);
        }

        [Fact]
        public void TheHintNamesTheStepAndItsChance()
        {
            Assert.Equal("Coach: pass, 61% to win the match", Coach.HintText(Coach.StepText("pass", null, null), 0.6123, passWins: false));
            Assert.Equal("Coach: play Geralt (opponent's siege), 9% to win the match",
                Coach.HintText(Coach.StepText("card", "Geralt", Coach.Row(false, "Siege")), 0.09, passWins: false));
            Assert.Equal("keep your hand", Coach.StepText("keep", null, null));
            Assert.Equal("target a hidden card", Coach.StepText("target", null, null));
            Assert.Equal("100%", Coach.Percent(1.2));
        }

        // The record entry the review page reads (the client integration).
        [Fact]
        public void ADecisionRecordsBothStepsWithTheirMeansAndVisits()
        {
            Coach.Decision decision = Decided("b", Step("a", 900, 0.6004), Step("b", 300, 0.30), Step("c", 50, 0.2));
            decision.HumanMs = 1234.4;
            decision.SearchMs = 999.6;
            decision.Stop = "human";
            Dictionary<string, object> record = decision.Record();
            Assert.Equal("b", record["human_key"]);
            Assert.Equal(0.3, record["human_mean"]);
            Assert.Equal(300, record["human_visits"]);
            Assert.Equal("a", record["best_key"]);
            Assert.Equal(0.6, record["best_mean"]);
            Assert.Equal(900, record["best_visits"]);
            Assert.Equal("blunder", record["verdict"]);
            Assert.Equal(1234.0, record["human_ms"]);
            Assert.Equal(1000.0, record["search_ms"]);
            Assert.Equal(3, ((List<object[]>)record["root"]).Count);
            string[] keys =
            {
                "index", "round", "request", "move_index", "legal", "human_key", "human_text", "human_move", "human_mean", "human_visits", "human_se",
                "best_key", "best_text", "best_next", "best_mean", "best_visits", "best_se", "value", "visits", "iterations", "human_ms", "search_ms",
                "yield_ms", "freed_at", "stop", "pass_wins", "source", "hint", "hint_ms", "hint_text", "verdict", "loss", "root",
            };
            Assert.Equal(keys.OrderBy(key => key), record.Keys.OrderBy(key => key));
        }

        [Fact]
        public void YieldsSumUpTheAisWaits()
        {
            Assert.Equal(0.0, Coach.Yields(new List<double>())["max_ms"]);
            Dictionary<string, object> waits = Coach.Yields(new List<double> { 10.4, 120.6, 30 });
            Assert.Equal(3, waits["count"]);
            Assert.Equal(121.0, waits["max_ms"]);
            Assert.Equal(54.0, waits["mean_ms"]);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GwentAI.Practice
{
    // Coach mode's rules (the client integration): the fair search also
    // searches the human's seat while the human thinks (PracticeCoach), and
    // the coach shows its best step on request, judges every human decision
    // against its own best, and sums the game up at its end. Everything here
    // is engine-free, so GwentAI.Tests reaches it (CoachTests).
    //
    // A decision's verdict compares two root means of one search: the
    // coach's most visited step and the human's step. The mean is the
    // search's estimate of the human's chance to win the match after that
    // step (a finished simulation scores 1 for a win, 0.5 a draw, 0 a loss,
    // with a 5 % share for the round's score margin). A step is clearly worse
    // only when the gap stays above zero at Confidence standard errors.
    public static class Coach
    {
        public const string Variable = "GWENT_AI_COACH";
        // Seconds of thinking after which the hint shows by itself (0: never).
        public const string HintVariable = "GWENT_AI_COACH_HINT_S";
        // The hard cap on one coach search, ms.
        public const string CapVariable = "GWENT_AI_COACH_MS";
        // The hint key (a UnityEngine.KeyCode name).
        public const string KeyVariable = "GWENT_AI_COACH_KEY";
        public const int DefaultHintSeconds = 25;
        public const int DefaultCapMs = 20000;
        // Not in the client's input map (InputActionDefinitions, UIKeyMapper)
        // nor read by any of its scripts or by our mods (the settings page uses F9).
        public const string DefaultKey = "H";
        // A hint asked on the key stops the search this long after it
        // started at the earliest, so the hint comes within seconds.
        public const int HintMinMs = 3000;
        public const int Schema = 1;
        // The record keeps this many root steps per decision.
        public const int RootSteps = 8;

        // Losses in win-chance points (0.03 = 3 points) at which a clearly
        // worse step is an inaccuracy, a mistake and a blunder. Below
        // GoodLoss, or not clearly worse, the step is good.
        public const double GoodLoss = 0.03;
        public const double MistakeLoss = 0.10;
        public const double BlunderLoss = 0.20;
        public const double Confidence = 2;

        public enum Verdict
        {
            Unmeasured,
            Best,
            Good,
            Inaccuracy,
            Mistake,
            Blunder,
        }

        // On only when the variable is exactly "1", and never in a client
        // bench (GWENT_BENCH): benches show no hint and record no coach.
        public static bool Enabled => On(Environment.GetEnvironmentVariable);

        public static bool On(Func<string, string> env)
        {
            return env(Variable) == "1" && string.IsNullOrEmpty(env("GWENT_BENCH"));
        }

        public sealed class Options
        {
            public int HintAfterMs = DefaultHintSeconds * 1000;
            public int CapMs = DefaultCapMs;
            public string Key = DefaultKey;
            // Values that did not parse, each kept at its default.
            public readonly List<string> Problems = new List<string>();
        }

        // The variables, each at its default when unset or unreadable. The
        // key name is checked by the client glue, which knows KeyCode.
        public static Options Read(Func<string, string> env)
        {
            Options options = new Options();
            string hint = env(HintVariable);
            if (!string.IsNullOrEmpty(hint))
            {
                if (double.TryParse(hint, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds >= 0 && seconds <= 3600)
                {
                    options.HintAfterMs = (int)Math.Round(seconds * 1000);
                }
                else
                {
                    options.Problems.Add($"{HintVariable}={hint} is not a number of seconds from 0 to 3600; the hint shows by itself after {DefaultHintSeconds} s");
                }
            }
            string cap = env(CapVariable);
            if (!string.IsNullOrEmpty(cap))
            {
                if (int.TryParse(cap, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms) && ms >= 500 && ms <= 120000)
                {
                    options.CapMs = ms;
                }
                else
                {
                    options.Problems.Add($"{CapVariable}={cap} is not a whole number of ms from 500 to 120000; the cap is {DefaultCapMs} ms");
                }
            }
            string key = env(KeyVariable);
            if (!string.IsNullOrEmpty(key))
            {
                options.Key = key;
            }
            return options;
        }

        // The hard cap of one coach search: the asked cap, never above the
        // longest think at the coach's clock (Budget: the AI's at full
        // strength) times the AI's extension. An AI on iterations alone (no
        // clock) leaves the asked cap.
        public static int Cap(int askedMs, int aiBudgetMs, double aiExtend)
        {
            if (aiBudgetMs <= 0)
            {
                return askedMs;
            }
            return (int)Math.Min(askedMs, aiBudgetMs * Math.Max(1, aiExtend));
        }

        // The coach's budget from the AI's (Tiers.cs): a teacher at full
        // strength whatever the opponent's tier. A tier that cuts the AI's
        // budget (Easy, Normal: a quicker clock, fewer simulations) gives the
        // coach the budget before the tier: the clock unscaled and Practice's
        // simulation cap (`practiceIterations`, GWENT_AI_ITERATIONS). Hard,
        // Impossible and no tier leave the AI's own, so the coach's budget is
        // at most the AI's at full strength. The root sample (Easy's draw from
        // the prior, or an agent's `:rsT`) is never the coach's: its hint is
        // the search's own choice.
        public static TierBudget Budget(Tier tier, TierBudget ai, int practiceIterations)
        {
            TierBudget coach = ai;
            coach.RootSample = 0;
            if (tier == null)
            {
                return coach;
            }
            if (tier.ThinkScale < 1 && ai.ThinkMs > 0)
            {
                coach.ThinkMs = (int)Math.Round(ai.ThinkMs / tier.ThinkScale);
            }
            if (tier.Iterations > 0 && tier.Iterations < practiceIterations)
            {
                coach.Iterations = practiceIterations;
            }
            return coach;
        }

        // The search seed of the coach's n-th searched decision in a game: a
        // pure function of the game's seed (SplitMix32-style, as
        // FairAgent.Seed), so the coach draws nothing from the dealer's or
        // the AI's streams.
        public static int Seed(int gameSeed, int decision)
        {
            unchecked
            {
                uint x = (uint)gameSeed * 0x9E3779B1u ^ 0xC0AC4u * 0x85EBCA77u ^ (uint)decision * 0xC2B2AE3Du;
                x ^= x >> 16;
                x *= 0x7FEB352Du;
                x ^= x >> 15;
                x *= 0x846CA68Bu;
                x ^= x >> 16;
                return (int)(x & 0x7FFFFFFF);
            }
        }

        // "card <template:power>" for a play step "play <template:power>
        // <owner> <row> <index>" (Actions.Legal's keys): with grouped plays
        // the search's first step names the card only. Null for any other key.
        public static string CardKeyOfPlay(string playKey)
        {
            if (playKey == null || !playKey.StartsWith("play ", StringComparison.Ordinal))
            {
                return null;
            }
            string[] words = playKey.Split(' ');
            return words.Length >= 2 ? "card " + words[1] : null;
        }

        // One root step of a coach search.
        public sealed class Root
        {
            public string Key;
            public int Visits;
            public double Mean;
            // The standard error of the mean; null below two visits.
            public double? Error;
        }

        // One coached decision of the human (the record's coach.decisions[]).
        public sealed class Decision
        {
            public int Index;
            public int Round;
            public string Request;
            // The moves of the game before this decision: the human's first
            // move of the response is moves[MoveIndex] of the record.
            public int MoveIndex;
            public int Legal;
            public string HumanKey;
            public string HumanText;
            public string HumanMove;
            public string BestKey;
            public string BestText;
            public string BestNext;
            public double? Value;
            public int Visits;
            public int Iterations;
            public double? HumanMs;
            public double SearchMs;
            // From the stop to the workers' hand-back (null: the search ended by its own rule),
            // and the hand-back's local time of day (HH:mm:ss.fff, as the workers' logs stamp lines).
            public double? YieldMs;
            public string FreedAt;
            public string Stop;
            public bool PassWins;
            public string Source;
            public string Hint;
            public double? HintMs;
            public string HintText;
            // Most visited first; the coach's best is Steps[0].
            public List<Root> Steps = new List<Root>();
            // Set by Judge.
            public Verdict Verdict;
            public double? Loss;

            public Root Best => Steps.Count > 0 && !PassWins ? Steps[0] : null;
            public Root Human => HumanKey == null ? null : Steps.Find(step => step.Key == HumanKey);
            // A hint showed before the human moved.
            public bool Hinted => HintMs != null && (HumanMs == null || HintMs <= HumanMs);

            public Dictionary<string, object> Record()
            {
                Root best = Best;
                Root human = Human;
                return new Dictionary<string, object>
                {
                    ["index"] = Index,
                    ["round"] = Round,
                    ["request"] = Request,
                    ["move_index"] = MoveIndex,
                    ["legal"] = Legal,
                    ["human_key"] = HumanKey,
                    ["human_text"] = HumanText,
                    ["human_move"] = HumanMove,
                    ["human_mean"] = human != null && human.Visits > 0 ? Round3(human.Mean) : (double?)null,
                    ["human_visits"] = human?.Visits ?? 0,
                    ["human_se"] = Round3(human?.Error),
                    ["best_key"] = Steps.Count > 0 ? Steps[0].Key : BestKey,
                    ["best_text"] = BestText,
                    ["best_next"] = BestNext,
                    ["best_mean"] = best != null && best.Visits > 0 ? Round3(best.Mean) : (double?)null,
                    ["best_visits"] = best?.Visits ?? 0,
                    ["best_se"] = Round3(best?.Error),
                    ["value"] = Round3(Value),
                    ["visits"] = Visits,
                    ["iterations"] = Iterations,
                    ["human_ms"] = HumanMs == null ? (double?)null : Math.Round(HumanMs.Value),
                    ["search_ms"] = Math.Round(SearchMs),
                    ["yield_ms"] = YieldMs == null ? (double?)null : Math.Round(YieldMs.Value),
                    ["freed_at"] = FreedAt,
                    ["stop"] = Stop,
                    ["pass_wins"] = PassWins,
                    ["source"] = Source,
                    ["hint"] = Hint,
                    ["hint_ms"] = HintMs == null ? (double?)null : Math.Round(HintMs.Value),
                    ["hint_text"] = HintText,
                    ["verdict"] = Name(Verdict),
                    ["loss"] = Round3(Loss),
                    ["root"] = Steps.Take(RootSteps).Select(step => new object[] { step.Key, step.Visits, Round3(step.Mean) }).ToList(),
                };
            }
        }

        public static string Name(Verdict verdict)
        {
            return verdict.ToString().ToLowerInvariant();
        }

        private static double? Round3(double? value)
        {
            return value == null || double.IsNaN(value.Value) || double.IsInfinity(value.Value) ? (double?)null : Math.Round(value.Value, 3);
        }

        // The decision's verdict and loss (the coach's best mean minus the
        // human's step's mean). Unmeasured: no searched best (a pass that
        // wins the match, a failed search) or the human's step has fewer than
        // two visits in the root (not searched: the search's pass rules can
        // leave a pass out, and a stopped search may never reach a step).
        public static void Judge(Decision decision)
        {
            decision.Loss = null;
            Root best = decision.Best;
            if (decision.PassWins)
            {
                decision.Verdict = decision.HumanKey == "pass" ? Verdict.Best : Verdict.Unmeasured;
                return;
            }
            if (best == null || best.Visits == 0 || decision.HumanKey == null)
            {
                decision.Verdict = Verdict.Unmeasured;
                return;
            }
            if (decision.HumanKey == best.Key)
            {
                decision.Verdict = Verdict.Best;
                decision.Loss = 0;
                return;
            }
            Root human = decision.Human;
            if (human == null || human.Visits < 2)
            {
                decision.Verdict = Verdict.Unmeasured;
                return;
            }
            double loss = best.Mean - human.Mean;
            decision.Loss = loss;
            bool clear = best.Error != null && human.Error != null &&
                         loss - Confidence * Math.Sqrt(best.Error.Value * best.Error.Value + human.Error.Value * human.Error.Value) > 0;
            decision.Verdict = !clear || loss < GoodLoss ? Verdict.Good
                : loss < MistakeLoss ? Verdict.Inaccuracy
                : loss < BlunderLoss ? Verdict.Mistake
                : Verdict.Blunder;
        }

        public static bool OnTarget(Verdict verdict)
        {
            return verdict == Verdict.Best || verdict == Verdict.Good;
        }

        // The game's summary (the record's coach.summary and the end toast):
        // accuracy over the measured decisions the human made without a hint,
        // and the biggest clear loss among them.
        public sealed class Summary
        {
            public int Decisions;
            public int Hinted;
            public int Measured;
            public int OnTarget;
            public double? Accuracy;
            public Decision Worst;
            public string[] Lines;

            public Dictionary<string, object> Record()
            {
                return new Dictionary<string, object>
                {
                    ["decisions"] = Decisions,
                    ["hinted"] = Hinted,
                    ["measured"] = Measured,
                    ["on_target"] = OnTarget,
                    ["accuracy"] = Round3(Accuracy),
                    ["worst"] = Worst?.Index,
                    ["lines"] = Lines,
                };
            }
        }

        public static Summary Summarize(IList<Decision> decisions)
        {
            Summary summary = new Summary { Decisions = decisions.Count };
            foreach (Decision decision in decisions)
            {
                if (decision.Hinted)
                {
                    summary.Hinted++;
                    continue;
                }
                if (decision.Verdict == Verdict.Unmeasured)
                {
                    continue;
                }
                summary.Measured++;
                if (OnTarget(decision.Verdict))
                {
                    summary.OnTarget++;
                }
                else if (summary.Worst == null || decision.Loss > summary.Worst.Loss)
                {
                    summary.Worst = decision;
                }
            }
            summary.Accuracy = summary.Measured == 0 ? (double?)null : summary.OnTarget / (double)summary.Measured;
            summary.Lines = SummaryLines(summary);
            return summary;
        }

        // The end toast's two lines.
        public static string[] SummaryLines(Summary summary)
        {
            string hints = summary.Hinted == 0 ? "" : summary.Hinted == 1 ? ", 1 hint" : $", {summary.Hinted} hints";
            string first = summary.Measured == 0
                ? $"Coach: no decision measured this game{hints}"
                : $"Coach: {summary.OnTarget} of {summary.Measured} decisions on target ({Percent(summary.Accuracy.Value)}){hints}";
            Decision worst = summary.Worst;
            string second = worst == null
                ? summary.Measured == 0 ? "Press the hint key while you think to ask the coach" : "No clear mistake this game. Well played!"
                : $"Biggest {Name(worst.Verdict)}, round {worst.Round}: {worst.HumanText ?? worst.HumanKey} ({Percent(worst.Human.Mean)}); " +
                  $"better: {worst.BestText ?? worst.Best.Key} ({Percent(worst.Best.Mean)})";
            return new[] { first, second };
        }

        // The hint for a finished search: its best step and mean.
        public static string HintText(string bestText, double? mean, bool passWins)
        {
            if (passWins)
            {
                return "Coach: pass now, it wins the match";
            }
            return mean == null ? $"Coach: {bestText}" : $"Coach: {bestText}, {Percent(mean.Value)} to win the match";
        }

        public const string ThinkingText = "Coach: thinking...";

        // "61%": a win chance as a whole percent.
        public static string Percent(double chance)
        {
            return Math.Round(Math.Max(0, Math.Min(1, chance)) * 100).ToString("F0", CultureInfo.InvariantCulture) + "%";
        }

        // What a step reads as in a hint or a summary. kind is the step's
        // kind as Actions.Legal names it (OptionKind, lower case); card the
        // card's name when the human can see it; row its row's text (Row).
        public static string StepText(string kind, string card, string row)
        {
            switch (kind)
            {
                case "pass":
                    return "pass";
                case "card":
                case "play":
                    return (card == null ? "play a card" : "play " + card) + (row == null ? "" : " (" + row + ")");
                case "mulligan":
                    return "mulligan " + (card ?? "a card");
                case "keep":
                    return "keep your hand";
                case "target":
                    return "target " + (card ?? "a hidden card");
                case "row":
                    return "target " + (row ?? "a row");
                case "choice":
                    return "choose " + (card ?? "a hidden card");
                case "done":
                    return "done";
                default:
                    return kind;
            }
        }

        // "melee", "opponent's siege": a row from the human's side.
        public static string Row(bool mine, string location)
        {
            string row = location.ToLowerInvariant();
            return mine ? row : "opponent's " + row;
        }

        // The AI's waits for the coach to give the workers back (yield
        // latency, ms), summed up for the record.
        public static Dictionary<string, object> Yields(IList<double> waits)
        {
            return new Dictionary<string, object>
            {
                ["count"] = waits.Count,
                ["max_ms"] = waits.Count == 0 ? 0 : Math.Round(waits.Max()),
                ["mean_ms"] = waits.Count == 0 ? 0 : Math.Round(waits.Average()),
            };
        }
    }
}

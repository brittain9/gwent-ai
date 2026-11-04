using System;
using System.Collections.Generic;

namespace GwentAI.Search
{
    // The early stop of a clocked search (SearchSettings.EarlyStop, `:qs`), free of the engine.
    //
    // The adaptive budget (SearchSettings.Extend) never stops before half of the time budget: 10 s
    // of a play on Practice's 20 s clock, 15 s of a mulligan, 3.3 s of a target or a choice. In
    // reported five Mac games of 2026-10-19 the decided positions took 22% of the wait (51 of 192
    // decisions, 6.6 minutes) and the plays whose steps were all within 0.01 another 5.6 minutes
    // (the search design, question 5). This rule lets the
    // search stop earlier where more simulations cannot matter, and nowhere else: it looks from
    // From of the budget (1.5 s of a 20 s play) until half of it, when the adaptive rule takes over.
    //
    // A position is settled when the most visited step (the one that would be played) has
    // MinBestVisits visits and one of three things holds, tested in this order:
    //
    //   won   its mean reward less Confidence standard errors is at least WonAt. Nothing can be
    //         worth more than 1, so the pick loses at most 1 - WonAt of winning chance whatever
    //         the other steps are.
    //   lost  its mean reward plus Confidence standard errors is at most LostAt, and no step of
    //         the root has shown a mean above LostAt + material (a loss can hide a swindle: a
    //         step that looked better must be searched on, even from few visits).
    //   tied  the runner-up and every other step with at least RootStat.TieVisitShare of the best
    //         step's visits (the contenders; the tree has moved away from the rest) are within
    //         material of it in mean, and none of them can be better than it by more than
    //         material: other.Mean - best.Mean + Confidence * sqrt(var + var) <= material, the
    //         adaptive rule's own indifference test on every contender, not on the runner-up
    //         alone. A lone contender is a clear favourite, not a tie: the half-budget rule
    //         decides it.
    //
    // At a mulligan every step it has searched must also lie within material of the best in mean,
    // so a mulligan whose steps differ never stops early, won or not. The decision is still the
    // most visited step: only the moment of stopping moves. The rule reads the summed root
    // statistics (trees, or worker processes at the coordinator), so a native worker's tree
    // counts as the managed worker's does.
    public static class EarlyStopRule
    {
        // The share of the budget before which the rule does not look: 1.5 s of a play's 20 s. It
        // keeps a settled move from snapping out at once, and it covers the workers' replay of the
        // game. A scaled clock (:msN) scales it.
        public const double From = 0.075;
        // Visits of the most visited step before the rule acts: its mean's standard error is then
        // at most 0.5 / sqrt(1000) = 0.016 whatever the rewards are.
        public const int MinBestVisits = 1000;
        public const double WonAt = 0.97;
        public const double LostAt = 0.03;
        public const string Won = "won", Lost = "lost", Tied = "tied";

        // Whether the rule looks at the roots now. Only on the clock: the flag on, a time budget
        // and no work budget (a work-budget search is read at its checkpoints, reproducibly) and
        // the adaptive extension on. A search worker runs with Extend 1 (SearchWorker.WorkerSettings),
        // so only the coordinator of the workers, or a search in one process, ever stops early.
        // Between From and half of the budget; from half of it the adaptive rule takes over.
        public static bool Looks(bool earlyStop, int timeBudgetMs, int workBudgetMs, double extend, double used)
        {
            return earlyStop && timeBudgetMs > 0 && workBudgetMs == 0 && extend > 1 && used >= From && used < 0.5;
        }

        // One look of a search that has used the given share of its budget: whether it stops now. The first look that finds the
        // decision settled writes the note (stop: the search stops, Stopped true; shadow: it only notes it and runs on); after that
        // the rule looks no more, and a stopped note keeps saying stop. ranked is read only when the rule looks.
        public static bool Look(bool stop, bool shadow, int timeBudgetMs, int workBudgetMs, double extend, bool mulligan, double used, long elapsedMs,
                                Func<List<RootStat>> ranked, double material, double confidence, ref EarlyStopNote note)
        {
            if (note == null && Looks(stop || shadow, timeBudgetMs, workBudgetMs, extend, used))
            {
                List<RootStat> roots = ranked();
                string reason = Settled(roots, mulligan, material, confidence);
                if (reason != null)
                {
                    note = EarlyStopNote.Of(reason, elapsedMs, roots, stop);
                }
            }
            return note != null && note.Stopped;
        }

        // "won", "lost" or "tied" when the search may stop now, else null. ranked is the root's
        // steps, most visited first (Ismcts.Rank). material and confidence are the adaptive rule's
        // (SearchSettings.Material and Confidence).
        public static string Settled(IList<RootStat> ranked, bool mulligan, double material, double confidence)
        {
            if (ranked.Count < 2 || ranked[0].Visits < MinBestVisits)
            {
                return null;
            }
            RootStat best = ranked[0];
            if (mulligan && Spread(ranked, best, 1) > material)
            {
                return null;
            }
            double error = confidence * Math.Sqrt(best.MeanVariance);
            if (best.Mean - error >= WonAt)
            {
                return Won;
            }
            if (best.Mean + error <= LostAt && NoWayOut(ranked, LostAt + material))
            {
                return Lost;
            }
            return Tie(ranked, best, material, confidence) ? Tied : null;
        }

        // The largest distance in mean from the best step among the steps with at least minVisits visits.
        private static double Spread(IList<RootStat> ranked, RootStat best, int minVisits)
        {
            double spread = 0;
            foreach (RootStat stat in ranked)
            {
                if (stat.Visits >= minVisits)
                {
                    spread = Math.Max(spread, Math.Abs(stat.Mean - best.Mean));
                }
            }
            return spread;
        }

        // No step has shown a mean above the line.
        private static bool NoWayOut(IList<RootStat> ranked, double line)
        {
            foreach (RootStat stat in ranked)
            {
                if (stat.Visits > 0 && stat.Mean > line)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool Tie(IList<RootStat> ranked, RootStat best, double material, double confidence)
        {
            double share = RootStat.TieVisitShare * best.Visits;
            if (ranked[1].Visits < share)
            {
                return false;
            }
            foreach (RootStat stat in ranked)
            {
                if (stat == best || stat.Visits < share)
                {
                    continue;
                }
                double upside = stat.Mean - best.Mean + confidence * Math.Sqrt(best.MeanVariance + stat.MeanVariance);
                if (Math.Abs(stat.Mean - best.Mean) > material || !(upside <= material))
                {
                    return false;
                }
            }
            return true;
        }
    }

    // What a decision's record keeps of the early stop (the Extra field "EarlyStop"): the first look at
    // which the rule found the position settled, and whether the search stopped there (SearchSettings.
    // EarlyStop) or only noted it and ran on (EarlyStopShadow). Key and Mean are the step that would
    // have been played then; the decision's own Key and RootVisits say what the full search played.
    public class EarlyStopNote
    {
        public string Reason;
        // The search's clock when the rule fired, and the simulations summed over its trees or workers.
        public long Ms;
        public int Visits;
        public string Key;
        public double Mean;
        public bool Stopped;

        public static EarlyStopNote Of(string reason, long ms, IList<RootStat> ranked, bool stopped)
        {
            int visits = 0;
            foreach (RootStat stat in ranked)
            {
                visits += stat.Visits;
            }
            return new EarlyStopNote { Reason = reason, Ms = ms, Visits = visits, Key = ranked[0].Key, Mean = ranked[0].Mean, Stopped = stopped };
        }
    }
}

using System;
using System.Collections.Generic;

namespace GwentAI.Search
{
    // The root sample (SearchSettings.RootSample, `:rsT`), free of the engine:
    // the first step of a play decision is drawn from the policy prior at a
    // temperature instead of taken as the search's choice. The draw is among
    // the root steps the search visited at least MinShare of the root's
    // visits whose mean value is at most Guard below the chosen step's, so a
    // step is a mistake a player could make (the prior rates it), never one
    // the search sees throwing the game, nor one it barely looked at.
    // Practice's Easy tier plays with it (GwentAI/Practice/Tiers.cs).
    //
    // The temperature is the raw net's. A step's prior at the root
    // (RootStat.Prior) is the mean over the determinizations of
    // softmax(scores / PriorTemperature) (:psX); raised to
    // PriorTemperature / T and renormalised it is softmax(scores / T), up to
    // the mean being taken before the power. So `:rs1` draws from the net's own
    // distribution under any `:ps`, and below 1 sharpens it toward the net's
    // favourite. A step the prior never scored takes a uniform share, as PUCT
    // does (Ismcts.SelectPuct).
    //
    // The draw is a function of the decision's seed, the response's prefix and
    // the request type (PolicySampling.Draw), so a game replays by seed and
    // the fairness check's re-ask draws alike.
    public static class RootSampleRule
    {
        // Win-chance points below the chosen step's mean at which a step leaves
        // the draw: the blunder line Easy is read by (regret 0.08, the loop's
        // class line). Unmeasured (the search design "Conventions").
        public const double Guard = 0.08;
        // The share of the root's visits a step needs to enter the draw: a
        // step with fewer has a mean too noisy to trust against the guard
        // (oracle_regret.py's MIN_SHARE).
        public const double MinShare = 0.01;
        // A prior below this is scored as this, so a softmax that underflowed
        // to 0 still has a logarithm.
        public const double PriorFloor = 1e-12;

        public const string NoPriorNet = "no prior net is loaded";
        public const string NoPriorSample = "no root step carries a prior sample";

        // The index of the step to play among the root steps (ranked[0] the
        // search's current choice) and each step's chance in the draw (0 for a
        // step out of it). -1, with no chances, when the rule does not apply:
        // the temperature is not positive, fewer than two steps, or no step
        // carries a prior sample.
        public static int Choose(IList<RootStat> ranked, double temperature, double priorTemperature, int seed, int prefixCount, int requestType,
                                 out double[] chances)
        {
            chances = null;
            if (!(temperature > 0) || ranked.Count < 2)
            {
                return -1;
            }
            bool anyPrior = false;
            foreach (RootStat stat in ranked)
            {
                anyPrior |= stat.PriorCount > 0;
            }
            if (!anyPrior)
            {
                return -1;
            }
            double exponent = (priorTemperature > 0 ? priorTemperature : 1) / temperature;
            double floor = ranked[0].Mean - Guard;
            long visits = 0;
            foreach (RootStat stat in ranked)
            {
                visits += stat.Visits;
            }
            double fewest = Math.Max(1, MinShare * visits);
            double uniform = 1.0 / ranked.Count;
            // Log-weights, shifted by their largest so the power cannot underflow
            // every candidate; the chosen step is always a candidate.
            double[] logs = new double[ranked.Count];
            double top = double.NegativeInfinity;
            for (int i = 0; i < ranked.Count; i++)
            {
                RootStat stat = ranked[i];
                bool candidate = i == 0 || (stat.Visits >= fewest && stat.Mean >= floor);
                double prior = stat.PriorCount > 0 ? stat.Prior : uniform;
                logs[i] = candidate ? exponent * Math.Log(Math.Max(prior, PriorFloor)) : double.NegativeInfinity;
                top = Math.Max(top, logs[i]);
            }
            chances = new double[ranked.Count];
            double total = 0;
            for (int i = 0; i < ranked.Count; i++)
            {
                chances[i] = double.IsNegativeInfinity(logs[i]) ? 0 : Math.Exp(logs[i] - top);
                total += chances[i];
            }
            string[] keys = new string[ranked.Count];
            for (int i = 0; i < ranked.Count; i++)
            {
                chances[i] /= total;
                keys[i] = ranked[i].Key;
            }
            return PolicySampling.Draw(keys, chances, ranked.Count, seed, prefixCount, requestType);
        }

        // The draw's choice (index, as Choose) and its record for the decision.
        // A configured sample that does not apply (no prior net, priorLoaded
        // false; or no root step with a prior sample) returns -1 and a record
        // whose Skipped says why, so a read under the flag never measures the
        // plain search unnoticed.
        public static RootSampleRecord Describe(IList<RootStat> ranked, double temperature, double priorTemperature, bool priorLoaded,
                                                int seed, int prefixCount, int requestType, out int index)
        {
            RootSampleRecord record = new RootSampleRecord { Temperature = temperature, Guard = Guard };
            double[] chances = null;
            index = priorLoaded ? Choose(ranked, temperature, priorTemperature, seed, prefixCount, requestType, out chances) : -1;
            if (index < 0)
            {
                record.Skipped = priorLoaded ? NoPriorSample : NoPriorNet;
                return record;
            }
            record.Steps = new List<object[]>();
            for (int i = 0; i < ranked.Count; i++)
            {
                RootStat stat = ranked[i];
                record.Steps.Add(new object[] { stat.Key, stat.Visits, stat.Mean, stat.Prior, chances[i] });
            }
            record.First = ranked[0].Key;
            record.Chosen = ranked[index].Key;
            record.Changed = index != 0;
            return record;
        }
    }

    // What the root sample saw and drew at one decision: the record of the
    // decision's step (DecisionStat.Extra["RootSample"]).
    public class RootSampleRecord
    {
        public double Temperature;
        public double Guard;
        // Every root step: [key, visits, mean, prior, chance in the draw], in
        // the search's order (its choice first).
        public List<object[]> Steps;
        // The search's choice, the drawn step, and whether they differ.
        public string First;
        public string Chosen;
        public bool Changed;
        // Why a configured sample did not apply (RootSampleRule.NoPriorNet,
        // NoPriorSample); null when it ran.
        public string Skipped;
    }
}

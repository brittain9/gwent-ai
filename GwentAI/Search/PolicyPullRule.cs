using System;
using System.Collections.Generic;

namespace GwentAI.Search
{
    // The final-step rule of the policy pull (SearchSettings.PolicyPull), free
    // of the engine. Ataraxos (Sokota et al. 2026) eq. 8 plays
    //
    //     pi(a) proportional to [exp(q_a) rho(a)^alpha pi_theta(a)^beta]^(1/(alpha+beta))
    //
    // with q_a each candidate's mean value, rho a fixed reference policy and
    // pi_theta the net's policy. Here q_a is the root step's mean reward (the
    // search's own scale: the seat's chance to win, 0 to 1), rho the root's
    // visit distribution (the loop's nearest fixed reference without a second
    // net), pi_theta the PUCT prior's mean over the determinizations that
    // scored the step at the root (RootStat.Prior), beta the flag's weight and
    // alpha = beta * ReferenceShare (Ataraxos: 0.002 against 0.02). The step is
    // the arg-max, not a sample, so a game stays reproducible by seed; the
    // power 1/(alpha+beta) is a positive constant and drops out of the arg-max,
    // so the score is q_a + alpha ln rho(a) + beta ln pi_theta(a). exp(q) at q
    // in [0, 1] means a temperature of one unit of winning chance: at beta 0.02
    // a prior ten times larger is worth 0.046 of winning chance, and a step
    // the search never visited (ln 0) is never chosen.
    public static class PolicyPullRule
    {
        public const double ReferenceShare = 0.1;
        // A prior below this is scored as this, so a softmax that underflowed
        // to 0 does not make the step's score minus infinity.
        public const double PriorFloor = 1e-12;

        // The index of the step to play among the root steps (ranked[0] the
        // search's current choice), and each step's score; ties keep the lower
        // index. -1, with no scores, when the rule does not apply: beta is not
        // positive, fewer than two steps, or no step carries a prior (no prior
        // net sampled the root). A step the prior never scored takes a uniform
        // share, as PUCT does (Ismcts.SelectPuct).
        public static int Choose(IList<RootStat> ranked, double beta, out double[] scores)
        {
            scores = null;
            if (beta <= 0 || ranked.Count < 2)
            {
                return -1;
            }
            long total = 0;
            bool anyPrior = false;
            foreach (RootStat stat in ranked)
            {
                total += stat.Visits;
                anyPrior |= stat.PriorCount > 0;
            }
            if (!anyPrior || total == 0)
            {
                return -1;
            }
            double alpha = beta * ReferenceShare;
            double uniform = 1.0 / ranked.Count;
            scores = new double[ranked.Count];
            int chosen = 0;
            for (int i = 0; i < ranked.Count; i++)
            {
                RootStat stat = ranked[i];
                double prior = stat.PriorCount > 0 ? stat.Prior : uniform;
                scores[i] = stat.Visits == 0 ? double.NegativeInfinity
                    : stat.Mean + alpha * Math.Log((double)stat.Visits / total) + beta * Math.Log(Math.Max(prior, PriorFloor));
                if (scores[i] > scores[chosen])
                {
                    chosen = i;
                }
            }
            return chosen;
        }

        public const string NoPriorNet = "no prior net is loaded";
        public const string NoPriorSample = "no root step carries a prior sample";

        // The pull's choice (index, as Choose) and its record for the
        // decision. A configured pull that does not apply (no prior net,
        // priorLoaded false; or no root step with a prior sample, as the roots
        // of a worker pool built without the prior's sums would be) returns
        // -1 and a record whose Skipped says why, so a read under the flag can
        // never measure the plain search unnoticed.
        public static PolicyPullRecord Describe(IList<RootStat> ranked, double beta, bool priorLoaded, out int index)
        {
            PolicyPullRecord record = new PolicyPullRecord { Beta = beta, Alpha = beta * ReferenceShare };
            double[] scores = null;
            index = priorLoaded ? Choose(ranked, beta, out scores) : -1;
            if (index < 0)
            {
                record.Skipped = priorLoaded ? NoPriorSample : NoPriorNet;
                return record;
            }
            record.Steps = new List<object[]>();
            for (int i = 0; i < ranked.Count; i++)
            {
                RootStat stat = ranked[i];
                record.Steps.Add(new object[] { stat.Key, stat.Visits, stat.Mean, stat.Prior, scores[i] });
            }
            record.First = ranked[0].Key;
            record.Chosen = ranked[index].Key;
            record.Changed = index != 0;
            return record;
        }
    }

    // What the policy pull saw at one decision and what it chose: the record
    // of the decision's step (DecisionStat.Extra["PolicyPull"]).
    public class PolicyPullRecord
    {
        public double Beta;
        public double Alpha;
        // Every root step: [key, visits, mean, prior, score], in the search's
        // order (the current choice first).
        public List<object[]> Steps;
        // The search's choice before the pull, the pull's choice, and whether
        // they differ.
        public string First;
        public string Chosen;
        public bool Changed;
        // Why a configured pull did not apply (PolicyPullRule.NoPriorNet,
        // NoPriorSample); null when it ran.
        public string Skipped;
    }
}

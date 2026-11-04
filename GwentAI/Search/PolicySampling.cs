using System;

namespace GwentAI.Search
{
    // The draw behind a policy agent with a temperature (bench agent
    // `policy:NAME:tempX`, validation) and behind the root sample (RootSample,
    // `:rsT`). Engine-free, so the unit tests compile it.
    //
    // The draw depends on the position's seed and on nothing else that the
    // live ask and the fairness re-ask do not share: FairAgent asks the search
    // again, from a redrawn copy of the game, with the same seed, prefix and
    // request, and compares the answer. A clock or a generator with state
    // would give the re-ask another draw, and that would count as a fairness
    // violation.
    public static class PolicySampling
    {
        // The index of the step PolicySearch plays: with no temperature (0) the
        // favourite, otherwise a draw with the net's probabilities sharpened by
        // the temperature. keys are the steps' keys, probabilities the net's own
        // (summing to 1), count the number of steps.
        public static int Choose(string[] keys, double[] probabilities, int count, double temperature, int seed, int prefixCount, int requestType)
        {
            return temperature > 0
                ? Draw(keys, Sharpen(probabilities, count, temperature), count, seed, prefixCount, requestType)
                : Favourite(keys, probabilities, count);
        }

        // The step with the highest probability; a tie (rare in floating point)
        // goes to the first key in ordinal order, so the choice depends on the
        // position alone.
        public static int Favourite(string[] keys, double[] probabilities, int count)
        {
            int best = 0;
            for (int i = 1; i < count; i++)
            {
                if (probabilities[i] > probabilities[best]
                    || (probabilities[i] == probabilities[best] && string.CompareOrdinal(keys[i], keys[best]) < 0))
                {
                    best = i;
                }
            }
            return best;
        }

        // Probabilities raised to 1/temperature and renormalised: the softmax of
        // the net's scores at that temperature. 1 keeps the net's own
        // distribution, below 1 sharpens it, above 1 flattens it. When the
        // power underflows every entry, the favourite takes all.
        public static double[] Sharpen(double[] probabilities, int count, double temperature)
        {
            double[] sharp = new double[count];
            double total = 0;
            int best = 0;
            for (int i = 0; i < count; i++)
            {
                sharp[i] = Math.Pow(probabilities[i], 1 / temperature);
                total += sharp[i];
                if (probabilities[i] > probabilities[best])
                {
                    best = i;
                }
            }
            if (!(total > 0) || double.IsInfinity(total))
            {
                Array.Clear(sharp, 0, count);
                sharp[best] = 1;
                return sharp;
            }
            for (int i = 0; i < count; i++)
            {
                sharp[i] /= total;
            }
            return sharp;
        }

        // The index of the step drawn with the given probabilities (summing to
        // 1). The generator starts from the search seed mixed with the number
        // of steps already chosen in this response and the request's type, so
        // two asks of the same position draw alike and the steps of one
        // response draw independently. The draw walks the steps in key order,
        // so it does not depend on the order the legal steps came in.
        public static int Draw(string[] keys, double[] probabilities, int count, int seed, int prefixCount, int requestType)
        {
            unchecked
            {
                // The seed is hashed first: SplitMix64 streams from adjacent seeds
                // are one another shifted by a draw (see SplitMixRandom).
                int mixed = (int)((uint)seed ^ (uint)prefixCount * 0x85EBCA77u ^ (uint)requestType * 0xC2B2AE3Du);
                double u = new SplitMix64(new SplitMix64(mixed).NextULong()).NextDouble();
                int[] order = new int[count];
                for (int i = 0; i < count; i++)
                {
                    order[i] = i;
                }
                Array.Sort(order, (a, b) => string.CompareOrdinal(keys[a], keys[b]));
                double cumulative = 0;
                foreach (int i in order)
                {
                    cumulative += probabilities[i];
                    if (u < cumulative)
                    {
                        return i;
                    }
                }
                // u reached the sum, which rounding left just below 1: the
                // last step with any probability.
                for (int k = count - 1; k >= 0; k--)
                {
                    if (probabilities[order[k]] > 0)
                    {
                        return order[k];
                    }
                }
                return order[count - 1];
            }
        }
    }
}

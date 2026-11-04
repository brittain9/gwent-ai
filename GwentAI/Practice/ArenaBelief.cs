using System;
using System.Collections.Generic;
using System.Linq;

namespace GwentAI.Practice
{
    // A sampling model of how an arena opponent built his deck (Belief
    // .ArenaDraftModel): his unseen cards are guessed the way he picked them.
    // One sample is a simulated draft over the arena rules (ArenaDraft: 26
    // steps whose tiers are a shuffled 9 gold, 8 silver, 9 bronze; four
    // offered cards a step, drawn without replacement) in which the picker
    // chooses every step it is free to choose.
    //
    // The cards the observer has seen in his deck are conditioned on, not
    // guessed: each takes a random step of its tier, its offer is that card
    // and three others, and the draft takes it there. So a sample holds every
    // seen card, and the picks around them are made with them in the deck.
    //
    // The leader is public and the arena sets no faction rule (any faction, no
    // limits); the sampler does not condition on it. The draft's leader step
    // offers one dummy leader and its pick is thrown away. Plain card pools
    // and a picker only, so the tests compile it alone.
    //
    // With a temperature T above 0 (Belief.ArenaDraftTemperature, :adtT) the
    // drafter is noisy-rational: at a free step it takes card i of the offer
    // with chance exp(v_i / T) over the offer's sum, v the picker's values
    // in rating points (a softmax, Luce/McFadden choice). T = 0 is the
    // picker's own choice (today's :adraft, no extra draw); a large T tends
    // to a random drafter, whose decks are the uniform fill. A human sits
    // between (drafter calibration fits T to his picks).
    public sealed class ArenaDraftSampler
    {
        private readonly ArenaDraft.Pools m_Pools;
        private readonly ArenaDraft.IPicker m_Picker;
        private readonly double m_Temperature;
        private readonly Dictionary<int, ArenaDraft.Tier> m_Tiers = new Dictionary<int, ArenaDraft.Tier>();

        public ArenaDraftSampler(ArenaDraft.Pools pools, ArenaDraft.IPicker picker, double temperature = 0)
        {
            if (temperature < 0 || double.IsNaN(temperature) || double.IsInfinity(temperature))
            {
                throw new ArgumentOutOfRangeException(nameof(temperature), temperature, "a draft temperature is 0 or a positive number of points");
            }
            m_Pools = pools;
            m_Picker = picker;
            m_Temperature = temperature;
            foreach (ArenaDraft.Tier tier in new[] { ArenaDraft.Tier.Gold, ArenaDraft.Tier.Silver, ArenaDraft.Tier.Bronze })
            {
                foreach (int id in pools.Of(tier))
                {
                    m_Tiers[id] = tier;
                }
            }
        }

        // K sampled decks for one decision, drawn from their own generator
        // (`seed`), never the determinization stream: a world's determinizations
        // must reproduce, and the pool is built once for all of them.
        public List<Dictionary<int, int>> Pool(Dictionary<int, int> known, int seed, int size)
        {
            Random random = new Random(seed);
            List<Dictionary<int, int>> pool = new List<Dictionary<int, int>>(size);
            for (int i = 0; i < size; i++)
            {
                pool.Add(Sample(known, random));
            }
            return pool;
        }

        // One deck of the pool, by one draw of the determinization stream.
        public static Dictionary<int, int> Draw(List<Dictionary<int, int>> pool, Random random) => pool[random.Next(pool.Count)];

        // A deck (template id to copies) holding every card of `known`. A
        // known card the pools do not list (a token, a card of another
        // kind), a copy past the first, and a card past its tier's steps
        // join the deck as seen, outside the draft.
        public Dictionary<int, int> Sample(Dictionary<int, int> known, Random random)
        {
            List<ArenaDraft.Tier> schedule = Enumerable.Repeat(ArenaDraft.Tier.Gold, ArenaDraft.Golds)
                .Concat(Enumerable.Repeat(ArenaDraft.Tier.Silver, ArenaDraft.Silvers))
                .Concat(Enumerable.Repeat(ArenaDraft.Tier.Bronze, ArenaDraft.Bronzes)).ToList();
            Shuffle(schedule, random);
            // The seen cards, in id order so a seed gives one sample, each at
            // a random free step of its tier.
            List<int>[] forced = new List<int>[schedule.Count];
            Dictionary<int, int> deck = new Dictionary<int, int>(known);
            HashSet<int> fixedCards = new HashSet<int>();
            foreach (int id in known.Keys.OrderBy(card => card))
            {
                if (!m_Tiers.TryGetValue(id, out ArenaDraft.Tier tier))
                {
                    continue;
                }
                List<int> free = Enumerable.Range(0, schedule.Count).Where(step => schedule[step] == tier && forced[step] == null).ToList();
                if (free.Count == 0)
                {
                    continue;
                }
                forced[free[random.Next(free.Count)]] = new List<int> { id };
                fixedCards.Add(id);
            }
            Dictionary<ArenaDraft.Tier, List<int>> open = new Dictionary<ArenaDraft.Tier, List<int>>();
            foreach (ArenaDraft.Tier tier in new[] { ArenaDraft.Tier.Gold, ArenaDraft.Tier.Silver, ArenaDraft.Tier.Bronze })
            {
                open[tier] = m_Pools.Of(tier).Where(id => !known.ContainsKey(id)).ToList();
            }
            ArenaDraft.Offers offers = new ArenaDraft.Offers { Leaders = new List<int> { m_Pools.Leaders[0] } };
            for (int step = 0; step < schedule.Count; step++)
            {
                List<int> offer = forced[step] ?? new List<int>();
                while (offer.Count < ArenaDraft.Choices && open[schedule[step]].Count > 0)
                {
                    int index = random.Next(open[schedule[step]].Count);
                    offer.Add(open[schedule[step]][index]);
                    open[schedule[step]].RemoveAt(index);
                }
                Shuffle(offer, random);
                offers.Tiers.Add(schedule[step]);
                offers.Cards.Add(offer);
            }
            ArenaDraft.IPicker drafter = m_Temperature > 0 ? new TemperedPicker(m_Picker, m_Temperature, random) : m_Picker;
            ArenaDraft.Result draft = ArenaDraft.Pick(offers, m_Pools, new ConditionedPicker(drafter, fixedCards));
            foreach (int id in draft.Cards.Where(id => !deck.ContainsKey(id)))
            {
                deck[id] = 1;
            }
            return deck;
        }

        // Takes the seen card of a step that offers one, else the inner
        // picker's choice.
        private sealed class ConditionedPicker : ArenaDraft.IPicker
        {
            private readonly ArenaDraft.IPicker m_Inner;
            private readonly HashSet<int> m_Fixed;

            public ConditionedPicker(ArenaDraft.IPicker inner, HashSet<int> fixedCards)
            {
                m_Inner = inner;
                m_Fixed = fixedCards;
            }

            public string Name => m_Inner.Name;

            public int Pick(ArenaDraft.Tier tier, IList<int> offer, ArenaDraft.Context context, out List<double> values)
            {
                for (int i = 0; i < offer.Count; i++)
                {
                    if (m_Fixed.Contains(offer[i]))
                    {
                        values = null;
                        return i;
                    }
                }
                return m_Inner.Pick(tier, offer, context, out values);
            }
        }

        // A softmax over the inner picker's values at a temperature, drawn
        // from the sample's own stream. A picker without values (the random
        // one) keeps its choice.
        public sealed class TemperedPicker : ArenaDraft.IPicker
        {
            private readonly ArenaDraft.IPicker m_Inner;
            private readonly double m_Temperature;
            private readonly Random m_Random;
            private readonly string m_Name;

            public TemperedPicker(ArenaDraft.IPicker inner, double temperature, Random random, string name = null)
            {
                m_Inner = inner;
                m_Temperature = temperature;
                m_Random = random;
                m_Name = name ?? inner.Name;
            }

            public string Name => m_Name;

            public int Pick(ArenaDraft.Tier tier, IList<int> offer, ArenaDraft.Context context, out List<double> values)
            {
                int choice = m_Inner.Pick(tier, offer, context, out values);
                // The leader keeps the inner picker's choice: the temperature is
                // fitted on card picks only (arena_drafts.py --temperature).
                if (tier == ArenaDraft.Tier.Leader || values == null || values.Count != offer.Count || offer.Count < 2)
                {
                    return choice;
                }
                return Draw(values, m_Temperature, m_Random.NextDouble());
            }

            // The index whose cumulative softmax weight first exceeds u (0 <= u < 1).
            public static int Draw(IList<double> values, double temperature, double u)
            {
                double top = values.Max();
                double[] weights = values.Select(value => Math.Exp((value - top) / temperature)).ToArray();
                double target = u * weights.Sum();
                double sum = 0;
                for (int i = 0; i < weights.Length; i++)
                {
                    sum += weights[i];
                    if (target < sum)
                    {
                        return i;
                    }
                }
                return weights.Length - 1;
            }
        }

        private static void Shuffle<T>(List<T> items, Random random)
        {
            for (int i = items.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                T swap = items[i];
                items[i] = items[j];
                items[j] = swap;
            }
        }
    }
}

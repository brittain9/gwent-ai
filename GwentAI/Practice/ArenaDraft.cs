using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GwentAI.Practice
{
    // An arena draft for the AI's seat, from plain card pools (no client
    // types, so the tests compile it alone).
    //
    // The rule is the local server's draft for the human's run
    // (server/deploy/arena.py draft_offers, server/docs/arena.md), so both
    // seats draft alike: 26 card steps whose tiers are a shuffled schedule
    // of 9 gold, 8 silver and 9 bronze; each step offers 4 cards of its
    // tier; the offered cards are drawn without replacement over the whole
    // draft, from every faction and neutral, so the deck has no repeats.
    // Then a leader, one of 4 offered.
    //
    // The offers are drawn first and the picker chooses from them after, so
    // the offers of a random stream do not depend on the picker: the bench
    // lets two drafters pick from the same offers (draft comparisons).
    // The picker sees only the offers up to its step. The random picker
    // takes a random card of each offer; the scored picker (ScoredPicker)
    // the card its ratings and the deck's synergy value most, with
    // GWENT_AI_ARENA_DRAFT=scored.
    public static class ArenaDraft
    {
        public const int Golds = 9;
        public const int Silvers = 8;
        public const int Bronzes = 9;
        public const int Picks = Golds + Silvers + Bronzes;
        public const int Choices = 4;
        public const int LeaderChoices = 4;
        public const string PickerVariable = "GWENT_AI_ARENA_DRAFT";
        // Practice's arena belief: "draft" guesses the opponent's unseen
        // cards by a simulated draft (ArenaDraftSampler), "draft-tT" by a
        // simulated noisy-rational draft at temperature T points
        // (BeliefSelected); anything else keeps the uniform fill.
        public const string BeliefVariable = "GWENT_AI_ARENA_BELIEF";

        // Whether GWENT_AI_ARENA_BELIEF turns the draft belief on, and its
        // drafter temperature (0 for "draft").
        public static bool BeliefSelected(string value, out double temperature)
        {
            temperature = 0;
            if (value == "draft")
            {
                return true;
            }
            const string prefix = "draft-t";
            return value != null && value.StartsWith(prefix, StringComparison.Ordinal)
                && TemperatureText(value.Substring(prefix.Length), out temperature);
        }

        public enum Tier
        {
            Gold,
            Silver,
            Bronze,
            Leader,
        }

        // Only the exact value: a typo keeps Practice's random draft.
        public static bool ScoredSelected(string value) => value == "scored";

        // The drafters by name: "scored" (scored drafter: the ratings' scores and the
        // deck's synergy), "learned" (the same picker over the scores
        // learned from arena games, the learned scores), "random".
        // Only an exact name selects one; anything else is random.
        public const string LearnedName = "learned";
        public static readonly string[] Drafters = { "random", "scored", LearnedName };

        public static bool KnownDrafter(string value) => Array.IndexOf(Drafters, value) >= 0 || TemperedSelected(value, out _);

        // "scored-tT": the scored picker made noisy-rational, a softmax over
        // its values at T rating points (ArenaDraftSampler.TemperedPicker), a
        // human-like drafter for the bench (T fitted to a human's picks by
        // drafter calibration). T above 0, at most 1000.
        public const string TemperedPrefix = "scored-t";

        public static bool TemperedSelected(string value, out double temperature)
        {
            temperature = 0;
            return value != null && value.StartsWith(TemperedPrefix, StringComparison.Ordinal)
                && TemperatureText(value.Substring(TemperedPrefix.Length), out temperature);
        }

        // The one temperature grammar of every name and flag (C# and
        // headless comparisons, draft comparisons): digits, optionally a point
        // and one to three digits, above 0 and at most 1000, so the label
        // prints back the same text in C# and Python.
        public static bool TemperatureText(string text, out double temperature)
        {
            temperature = 0;
            return text != null && System.Text.RegularExpressions.Regex.IsMatch(text, @"^[0-9]+(\.[0-9]{1,3})?$")
                && double.TryParse(text, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out temperature)
                && temperature > 0 && temperature <= 1000;
        }

        // Collectible template ids of each tier and the leaders.
        public sealed class Pools
        {
            public readonly List<int> Golds;
            public readonly List<int> Silvers;
            public readonly List<int> Bronzes;
            public readonly List<int> Leaders;

            public Pools(IEnumerable<int> golds, IEnumerable<int> silvers, IEnumerable<int> bronzes, IEnumerable<int> leaders)
            {
                Golds = golds.Distinct().ToList();
                Silvers = silvers.Distinct().ToList();
                Bronzes = bronzes.Distinct().ToList();
                Leaders = leaders.Distinct().ToList();
            }

            public List<int> Of(Tier tier) => tier == Tier.Gold ? Golds : tier == Tier.Silver ? Silvers : tier == Tier.Bronze ? Bronzes : Leaders;

            public IEnumerable<int> All => Golds.Concat(Silvers).Concat(Bronzes).Concat(Leaders);

            public static int Steps(Tier tier) => tier == Tier.Gold ? ArenaDraft.Golds : tier == Tier.Silver ? ArenaDraft.Silvers : tier == Tier.Bronze ? ArenaDraft.Bronzes : 1;
        }

        // Every offer of one draft: the card steps in order, then the leaders.
        public sealed class Offers
        {
            public List<Tier> Tiers = new List<Tier>();
            public List<List<int>> Cards = new List<List<int>>();
            public List<int> Leaders = new List<int>();
        }

        // One pick: what was offered, the picker's value of each offered
        // card (null for the random picker) and the card it took.
        public sealed class Step
        {
            public Tier Tier;
            public List<int> Offer;
            public List<double> Values;
            public int Pick;
        }

        public class Result
        {
            public string Picker;
            public int Leader;
            // Template ids in pick order.
            public List<int> Cards = new List<int>();
            public List<Tier> Tiers = new List<Tier>();
            // The 26 card steps, then the leader step.
            public List<Step> Steps = new List<Step>();
        }

        // What a picker knows at a step: the cards it has picked, every card
        // offered so far (the current offer included), and how many steps of
        // each tier are still to come after this one.
        public sealed class Context
        {
            public readonly Pools Pools;
            public readonly List<int> Picked;
            public readonly HashSet<int> Seen;
            private readonly Dictionary<Tier, int> m_StepsLeft;

            public Context(Pools pools, IEnumerable<int> picked, IEnumerable<int> seen, IDictionary<Tier, int> stepsLeft)
            {
                Pools = pools;
                Picked = picked.ToList();
                Seen = new HashSet<int>(seen);
                m_StepsLeft = new Dictionary<Tier, int>(stepsLeft);
            }

            public int StepsLeft(Tier tier) => m_StepsLeft.TryGetValue(tier, out int left) ? left : 0;
        }

        public interface IPicker
        {
            string Name { get; }

            // The index of the offered card to take; values are the
            // picker's value of each offered card, or null.
            int Pick(Tier tier, IList<int> offer, Context context, out List<double> values);
        }

        public sealed class RandomPicker : IPicker
        {
            private readonly Random m_Random;

            public RandomPicker(Random random)
            {
                m_Random = random;
            }

            public string Name => "random";

            public int Pick(Tier tier, IList<int> offer, Context context, out List<double> values)
            {
                values = null;
                return m_Random.Next(offer.Count);
            }
        }

        public static Offers Draw(Pools pools, Random random)
        {
            if (pools.Golds.Count == 0 || pools.Silvers.Count == 0 || pools.Bronzes.Count == 0 || pools.Leaders.Count == 0)
            {
                throw new ArgumentException("an arena draft needs cards of every tier and a leader");
            }
            List<Tier> schedule = Enumerable.Repeat(Tier.Gold, Golds)
                .Concat(Enumerable.Repeat(Tier.Silver, Silvers))
                .Concat(Enumerable.Repeat(Tier.Bronze, Bronzes))
                .ToList();
            Shuffle(schedule, random);
            Dictionary<Tier, List<int>> open = new Dictionary<Tier, List<int>>
            {
                [Tier.Gold] = pools.Golds.ToList(),
                [Tier.Silver] = pools.Silvers.ToList(),
                [Tier.Bronze] = pools.Bronzes.ToList(),
            };
            Offers offers = new Offers();
            foreach (Tier tier in schedule)
            {
                List<int> offered = Offer(open[tier], Choices, random);
                if (offered.Count == 0)
                {
                    throw new ArgumentException($"the {tier} pool ran out in an arena draft");
                }
                offers.Tiers.Add(tier);
                offers.Cards.Add(offered);
            }
            offers.Leaders = Offer(pools.Leaders.ToList(), LeaderChoices, random);
            return offers;
        }

        public static Result Pick(Offers offers, Pools pools, IPicker picker)
        {
            Result result = new Result { Picker = picker.Name };
            HashSet<int> seen = new HashSet<int>();
            Dictionary<Tier, int> left = new Dictionary<Tier, int>
            {
                [Tier.Gold] = Golds, [Tier.Silver] = Silvers, [Tier.Bronze] = Bronzes, [Tier.Leader] = 1,
            };
            for (int i = 0; i <= offers.Cards.Count; i++)
            {
                bool leader = i == offers.Cards.Count;
                Tier tier = leader ? Tier.Leader : offers.Tiers[i];
                List<int> offer = leader ? offers.Leaders : offers.Cards[i];
                seen.UnionWith(offer);
                left[tier]--;
                int index = picker.Pick(tier, offer, new Context(pools, result.Cards, seen, left), out List<double> values);
                int pick = offer[index];
                result.Steps.Add(new Step { Tier = tier, Offer = offer.ToList(), Values = values, Pick = pick });
                if (leader)
                {
                    result.Leader = pick;
                }
                else
                {
                    result.Cards.Add(pick);
                    result.Tiers.Add(tier);
                }
            }
            return result;
        }

        // The human's draft for one game record: filled from a background
        // thread, read once when the record is written.
        public sealed class HumanDraftSlot
        {
            private readonly object m_Lock = new object();
            private Dictionary<string, object> m_Draft;
            private bool m_Read;

            // False when the record was written already: the draft is lost.
            public bool Fill(Dictionary<string, object> draft)
            {
                lock (m_Lock)
                {
                    m_Draft = draft;
                    return !m_Read;
                }
            }

            public Dictionary<string, object> Read()
            {
                lock (m_Lock)
                {
                    m_Read = true;
                    return m_Draft;
                }
            }
        }

        // A human's draft from the local server's run (GET
        // /internal/arena/{user}, server/docs/arena.md): every step's offer
        // and the picks in template ids (the server's ids are template x
        // 100), the picks being the deck's cards in pick order, then the
        // leader once picked.
        public static Dictionary<string, object> HumanDraft(string runJson)
        {
            JObject run = JObject.Parse(runJson);
            int Template(JToken id) => (int)((long)id / 100);
            List<int> picks = run["deck"]["cards"].Select(Template).ToList();
            if (run["deck"]["leader"].Type != JTokenType.Null)
            {
                picks.Add(Template(run["deck"]["leader"]));
            }
            return new Dictionary<string, object>
            {
                ["quest_id"] = (long)run["user_quest_id"],
                ["offers"] = run["offers"].Select(offer => offer.Select(Template).ToList()).ToList(),
                ["picks"] = picks,
            };
        }

        // Up to `size` cards drawn at random and taken out of `open`.
        private static List<int> Offer(List<int> open, int size, Random random)
        {
            List<int> offered = new List<int>();
            while (offered.Count < size && open.Count > 0)
            {
                int index = random.Next(open.Count);
                offered.Add(open[index]);
                open.RemoveAt(index);
            }
            return offered;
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

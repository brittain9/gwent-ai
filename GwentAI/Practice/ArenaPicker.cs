using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;
using Newtonsoft.Json.Linq;

namespace GwentAI.Practice
{
    // The arena card ratings (data/arena/card-ratings.json, embedded in the
    // mod): per collectible template a score in power-equivalent points from
    // an average drafted deck, the upside its needs add when the deck meets
    // them, synergy tags, and for a tutor with named or category targets
    // those targets (roles.json's tutor_targets in the arena pool).
    public sealed class ArenaRatings
    {
        public sealed class Card
        {
            public int Id;
            public double Score;
            public double Upside;
            public List<string> Tags = new List<string>();
            public List<int> Targets = new List<int>();
        }

        public readonly Dictionary<int, Card> Cards = new Dictionary<int, Card>();

        private static readonly HashSet<string> s_Mechanics = new HashSet<string>
        {
            "weather", "frost", "fog", "rain", "storm", "moon", "clear", "consume", "spawn", "boost", "armor", "lock",
            "reveal", "spy", "discard", "deathwish", "graveyard", "wounded", "carryover", "thin", "draw", "removal",
            "row_punish", "tall_punish", "engine", "handbuff",
        };

        // Ratings contain our judgments. Category memberships and tutor targets
        // are completed from the card data generated on the player's machine.
        public ArenaRatings Complete(CardRoles.Data data)
        {
            HashSet<string> categories = new HashSet<string>(Cards.Values.SelectMany(card => card.Tags)
                .Where(tag => tag.StartsWith("needs:", StringComparison.Ordinal))
                .Select(tag => tag.Substring("needs:".Length)).Where(tag => !s_Mechanics.Contains(tag)));
            foreach (Card card in Cards.Values)
            {
                if (!data.Roles.TryGetValue(card.Id, out HashSet<string> roles) ||
                    !data.ArenaCategories.TryGetValue(card.Id, out List<string> membership))
                {
                    throw new InvalidOperationException("Arena card data is incomplete; rerun setup to regenerate it from your client");
                }
                foreach (string role in new[] { "deathwish", "spy" })
                {
                    if (roles.Contains(role) && !card.Tags.Contains("gives:" + role))
                    {
                        card.Tags.Add("gives:" + role);
                    }
                }
                foreach (string category in membership)
                {
                    if (categories.Contains(category) && !card.Tags.Contains("gives:" + category))
                    {
                        card.Tags.Add("gives:" + category);
                    }
                }
                card.Targets = data.ArenaTutorTargets.TryGetValue(card.Id, out List<int> targets)
                    ? targets.Where(id => id != card.Id && Cards.ContainsKey(id)).Distinct().OrderBy(id => id).ToList()
                    : new List<int>();
            }
            return this;
        }

        public static ArenaRatings Parse(string json)
        {
            ArenaRatings ratings = new ArenaRatings();
            foreach (JToken entry in (JArray)JObject.Parse(json)["cards"])
            {
                Card card = new Card
                {
                    Id = (int)entry["id"],
                    Score = (double)entry["score"],
                    Upside = (double)entry["upside"],
                    Tags = entry["tags"].Select(tag => (string)tag).ToList(),
                    Targets = entry["targets"] == null ? new List<int>() : entry["targets"].Select(id => (int)id).ToList(),
                };
                ratings.Cards[card.Id] = card;
            }
            return ratings;
        }
    }

    // Values each offered card as its rating plus its synergy with the
    // cards already picked, and takes the best (ties: the lower template id).
    //
    // A card's needs (its needs:X tags, met by cards that give X, and a
    // tutor's targets) are each met to m(k) = 1 - 0.5^k by k providers, so
    // the first provider counts most. Its value is
    //
    //   base + upside x met + (what it adds to the needs of the deck's
    //   cards and of cards still to come) + 1 point x (1 - 0.5^s) per
    //   archetype it shares with s picked cards,
    //
    // where base = score - upside x the met share of an average random
    // draft, so the score stays what the card adds to an average deck and
    // a deck that cannot meet a need pays for it. Later offers are unknown:
    // a provider not yet seen counts as drafted with the chance an offer
    // shows it and the drafter takes it (Take), so early in the draft a card
    // is worth its potential and late only what the deck holds. This is
    // synergy coherence, not faction coherence: a faction matters only
    // through its cards' tags.
    public sealed class ScoredPicker : ArenaDraft.IPicker
    {
        // The chance the drafter takes a provider an offer shows it: above
        // a random pick's 1 in 4, since it looks for them.
        public const double Take = 0.5;
        // The most a shared archetype adds, in points.
        public const double ShareValue = 1.0;
        // The tags that name a plan cards share; generic roles (removal,
        // draw, engine, thin, row and tall punish, clear) do not.
        private static readonly HashSet<string> s_Archetypes = new HashSet<string>
        {
            "weather", "frost", "fog", "rain", "storm", "moon", "consume", "spawn", "boost", "armor", "lock",
            "reveal", "spy", "discard", "deathwish", "graveyard", "wounded", "carryover", "handbuff",
        };

        private readonly Dictionary<int, ArenaRatings.Card> m_Cards = new Dictionary<int, ArenaRatings.Card>();
        private readonly Dictionary<int, ArenaDraft.Tier> m_Tiers = new Dictionary<int, ArenaDraft.Tier>();
        private readonly Dictionary<int, List<HashSet<int>>> m_Needs = new Dictionary<int, List<HashSet<int>>>();
        private readonly Dictionary<int, List<int>> m_NeededBy = new Dictionary<int, List<int>>();
        private readonly Dictionary<int, List<string>> m_Shared = new Dictionary<int, List<string>>();
        private readonly Dictionary<int, double> m_Base = new Dictionary<int, double>();
        private readonly ArenaDraft.Pools m_Pools;
        private readonly string m_Name;

        // `name` is the drafter's name in the records: "scored" over Hydra's
        // ratings, "learned" over the learned scores (the same picker).
        public ScoredPicker(ArenaRatings ratings, ArenaDraft.Pools pools, string name = "scored")
        {
            m_Pools = pools;
            m_Name = name;
            foreach (ArenaDraft.Tier tier in new[] { ArenaDraft.Tier.Gold, ArenaDraft.Tier.Silver, ArenaDraft.Tier.Bronze, ArenaDraft.Tier.Leader })
            {
                foreach (int id in pools.Of(tier))
                {
                    if (!ratings.Cards.TryGetValue(id, out ArenaRatings.Card card))
                    {
                        throw new ArgumentException($"no arena rating for template {id}");
                    }
                    m_Cards[id] = card;
                    m_Tiers[id] = tier;
                }
            }
            Dictionary<string, HashSet<int>> givers = new Dictionary<string, HashSet<int>>();
            foreach (ArenaRatings.Card card in m_Cards.Values)
            {
                foreach (string tag in card.Tags.Where(tag => tag.StartsWith("gives:", StringComparison.Ordinal)))
                {
                    string mechanic = tag.Substring("gives:".Length);
                    if (!givers.ContainsKey(mechanic))
                    {
                        givers[mechanic] = new HashSet<int>();
                    }
                    givers[mechanic].Add(card.Id);
                }
            }
            foreach (ArenaRatings.Card card in m_Cards.Values)
            {
                List<HashSet<int>> needs = card.Tags.Where(tag => tag.StartsWith("needs:", StringComparison.Ordinal))
                    .Select(tag => givers.TryGetValue(tag.Substring("needs:".Length), out HashSet<int> set) ? new HashSet<int>(set) : new HashSet<int>())
                    .ToList();
                if (card.Targets.Count > 0)
                {
                    needs.Add(new HashSet<int>(card.Targets.Where(m_Cards.ContainsKey)));
                }
                foreach (HashSet<int> set in needs)
                {
                    set.Remove(card.Id);
                    foreach (int provider in set)
                    {
                        if (!m_NeededBy.ContainsKey(provider))
                        {
                            m_NeededBy[provider] = new List<int>();
                        }
                        if (!m_NeededBy[provider].Contains(card.Id))
                        {
                            m_NeededBy[provider].Add(card.Id);
                        }
                    }
                }
                m_Needs[card.Id] = needs;
                m_Shared[card.Id] = card.Tags.Where(s_Archetypes.Contains).ToList();
            }
            foreach (ArenaRatings.Card card in m_Cards.Values)
            {
                m_Base[card.Id] = card.Score - card.Upside * AverageMet(card.Id);
            }
        }

        public string Name => m_Name;

        public int Pick(ArenaDraft.Tier tier, IList<int> offer, ArenaDraft.Context context, out List<double> values)
        {
            values = Values(offer, context);
            int best = 0;
            for (int i = 1; i < offer.Count; i++)
            {
                if (values[i] > values[best] || (values[i] == values[best] && offer[i] < offer[best]))
                {
                    best = i;
                }
            }
            return best;
        }

        public List<double> Values(IList<int> offer, ArenaDraft.Context context)
        {
            HashSet<int> deck = new HashSet<int>(context.Picked);
            Dictionary<ArenaDraft.Tier, double> chance = Chances(context);
            List<double> values = new List<double>();
            foreach (int card in offer)
            {
                double value = m_Base[card] + m_Cards[card].Upside * Met(card, deck, -1, context, chance);
                if (m_NeededBy.TryGetValue(card, out List<int> needers))
                {
                    foreach (int needer in needers)
                    {
                        double weight = deck.Contains(needer) ? 1 : context.Seen.Contains(needer) ? 0 : chance[m_Tiers[needer]];
                        if (weight > 0)
                        {
                            value += weight * m_Cards[needer].Upside * (Met(needer, deck, card, context, chance) - Met(needer, deck, -1, context, chance));
                        }
                    }
                }
                foreach (string archetype in m_Shared[card])
                {
                    int shared = context.Picked.Count(picked => m_Shared[picked].Contains(archetype));
                    value += ShareValue * (1 - Math.Pow(0.5, shared));
                }
                values.Add(Math.Round(value, 3));
            }
            return values;
        }

        // The chance that a card of each tier not yet seen ends in the deck.
        private Dictionary<ArenaDraft.Tier, double> Chances(ArenaDraft.Context context)
        {
            Dictionary<ArenaDraft.Tier, double> chance = new Dictionary<ArenaDraft.Tier, double>();
            foreach (ArenaDraft.Tier tier in new[] { ArenaDraft.Tier.Gold, ArenaDraft.Tier.Silver, ArenaDraft.Tier.Bronze, ArenaDraft.Tier.Leader })
            {
                List<int> pool = m_Pools.Of(tier);
                int unseen = pool.Count(id => !context.Seen.Contains(id));
                int choices = tier == ArenaDraft.Tier.Leader ? ArenaDraft.LeaderChoices : ArenaDraft.Choices;
                chance[tier] = unseen == 0 ? 0 : Math.Min(1, Take * choices * context.StepsLeft(tier) / (double)unseen);
            }
            return chance;
        }

        // The mean met share of the card's needs: providers in the deck (and
        // `extra`, a card about to join it) count whole, providers not yet
        // seen by their chance to be drafted.
        private double Met(int card, HashSet<int> deck, int extra, ArenaDraft.Context context, Dictionary<ArenaDraft.Tier, double> chance)
        {
            List<HashSet<int>> needs = m_Needs[card];
            if (needs.Count == 0)
            {
                return 0;
            }
            double sum = 0;
            foreach (HashSet<int> providers in needs)
            {
                int held = 0;
                double missed = 1;
                foreach (int provider in providers)
                {
                    if (provider == extra || deck.Contains(provider))
                    {
                        held++;
                    }
                    else if (!context.Seen.Contains(provider))
                    {
                        missed *= 1 - chance[m_Tiers[provider]] / 2;
                    }
                }
                sum += 1 - Math.Pow(0.5, held) * missed;
            }
            return sum / needs.Count;
        }

        // The met share in an average random draft, where each card of a tier
        // ends in the deck with the tier's steps over its pool.
        private double AverageMet(int card)
        {
            List<HashSet<int>> needs = m_Needs[card];
            if (needs.Count == 0)
            {
                return 0;
            }
            double sum = 0;
            foreach (HashSet<int> providers in needs)
            {
                double missed = 1;
                foreach (int provider in providers)
                {
                    ArenaDraft.Tier tier = m_Tiers[provider];
                    missed *= 1 - ArenaDraft.Pools.Steps(tier) / (double)m_Pools.Of(tier).Count / 2;
                }
                sum += 1 - missed;
            }
            return sum / needs.Count;
        }
    }
}

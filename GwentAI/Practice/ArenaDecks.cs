using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;
using GwentGameplay;

namespace GwentAI.Practice
{
    // Arena drafts over the client's card pool for Practice's arena seat.
    public static class ArenaDecks
    {
        public const string RatingsResource = "arena/card-ratings.json";
        public const string LearnedRatingsResource = "arena/card-ratings.learned.json";
        private static readonly object s_CacheLock = new object();
        private static ArenaDraft.Pools s_ClientPools;
        private static string s_RatingsText;
        private static string s_LearnedRatingsText;
        private static ArenaRatings s_Ratings;
        private static ArenaRatings s_LearnedRatings;

        // The arena pool: the client's collectible base set (Belief.ArenaPool), cached once.
        public static ArenaDraft.Pools ClientPools()
        {
            lock (s_CacheLock)
            {
                if (s_ClientPools == null)
                {
                    List<int> Ids(ECardTier tier) => Belief.ArenaPool(tier).Select(template => template.Id).ToList();
                    s_ClientPools = new ArenaDraft.Pools(Ids(ECardTier.Gold), Ids(ECardTier.Silver), Ids(ECardTier.Bronze), Ids(ECardTier.Leader));
                }
                return s_ClientPools;
            }
        }

        // Cached embedded ratings JSON text for both in-process and native worker drafts.
        public static string RatingsText(bool learned)
        {
            lock (s_CacheLock)
            {
                if (learned)
                {
                    return s_LearnedRatingsText ?? (s_LearnedRatingsText = PracticeAI.Resource(typeof(ArenaDecks).Assembly, LearnedRatingsResource));
                }
                return s_RatingsText ?? (s_RatingsText = PracticeAI.Resource(typeof(ArenaDecks).Assembly, RatingsResource));
            }
        }

        // The ratings embedded in the mod (data/arena/card-ratings.json).
        public static ArenaRatings Ratings()
        {
            return s_Ratings ?? (s_Ratings = ArenaRatings.Parse(RatingsText(learned: false)).Complete(CardRoles.Loaded));
        }

        // The learned drafter's ratings, completed from the same local card data.
        public static ArenaRatings LearnedRatings()
        {
            return s_LearnedRatings ?? (s_LearnedRatings = ArenaRatings.Parse(RatingsText(learned: true)).Complete(CardRoles.Loaded));
        }

        private static readonly Dictionary<double, ArenaDraftSampler> s_Samplers = new Dictionary<double, ArenaDraftSampler>();
        private static readonly object s_SamplerLock = new object();

        // The draft-aware arena belief's sampler (Belief.ArenaDraftModel):
        // the scored picker over the client's pools at a drafter temperature
        // (Belief.ArenaDraftTemperature, 0 = the picker's own choice), built
        // once per temperature.
        public static ArenaDraftSampler DraftSampler(double temperature = 0)
        {
            lock (s_SamplerLock)
            {
                if (!s_Samplers.TryGetValue(temperature, out ArenaDraftSampler sampler))
                {
                    ArenaDraft.Pools pools = ClientPools();
                    sampler = s_Samplers[temperature] = new ArenaDraftSampler(pools, new ScoredPicker(Ratings(), pools), temperature);
                }
                return sampler;
            }
        }

        // "scored", "learned", "scored-tT" or anything else (random): the
        // picker of that name; the random and tempered ones draw from `random`.
        public static ArenaDraft.IPicker Picker(string name, ArenaDraft.Pools pools, Random random)
        {
            if (ArenaDraft.TemperedSelected(name, out double temperature))
            {
                return new ArenaDraftSampler.TemperedPicker(new ScoredPicker(Ratings(), pools), temperature, random, name);
            }
            return ArenaDraft.ScoredSelected(name) ? new ScoredPicker(Ratings(), pools)
                : name == ArenaDraft.LearnedName ? new ScoredPicker(LearnedRatings(), pools, ArenaDraft.LearnedName)
                : (ArenaDraft.IPicker)new ArenaDraft.RandomPicker(random);
        }

        // The drafted deck, in the leader's faction (a drafted deck has no
        // other).
        public static DeckSpec Deck(ArenaDraft.Result draft, string name)
        {
            CardTemplate leader = Belief.ArenaPool(ECardTier.Leader).First(template => template.Id == draft.Leader);
            return new DeckSpec
            {
                Name = name,
                Faction = leader.FactionId.ToString(),
                Leader = new CardRef { Id = draft.Leader },
                Cards = draft.Cards.Select(id => new CardRef { Id = id }).ToList(),
                Kind = "arena",
            };
        }

        // The draft step by step, for a record: what each step offered, the
        // picker's value of each offered card and the pick.
        public static Dictionary<string, object> Record(ArenaDraft.Result draft)
        {
            return new Dictionary<string, object>
            {
                ["picker"] = draft.Picker,
                ["steps"] = draft.Steps.Select(step => new Dictionary<string, object>
                {
                    ["tier"] = step.Tier.ToString().ToLowerInvariant(),
                    ["offer"] = step.Offer,
                    ["values"] = step.Values,
                    ["pick"] = step.Pick,
                }).ToList(),
            };
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GwentAI.Practice
{
    // The deck population (the roster tool) as Practice uses it: the
    // decks the AI plays, dealt like a ladder deals opponents, and the decks
    // its belief expects people to play.
    public class Roster
    {
        // The layers file (GwentAI-layers.json, beside the roster):
        // each layer's share of games, and the layers of the AI's prior.
        private class Layers
        {
            public Dictionary<string, double> Shares = new Dictionary<string, double>();
            public List<string> Prior = new List<string>();
            // Optional: the only decks the AI may play (names), e.g. the
            // tier 1-2 set. The prior keeps the whole roster. Null: every roster deck.
            public List<string> AiDecks = null;
        }
        // Layers.AiDecks as a set: a roster with deck variants holds about 2,000 files, and a list lookup per
        // file made a draw take 0.4 s.
        private readonly HashSet<string> m_AiDecks;

        private readonly List<DeckSpec> m_Decks;
        private readonly Layers m_Layers;
        private string m_Last;
        private string m_LastRanked;

        public int Count => m_Decks.Count;
        // Every deck file, in file order (DealModes' surprise draws from them all).
        public IList<DeckSpec> Decks => m_Decks.AsReadOnly();

        private Roster(List<DeckSpec> decks, Layers layers)
        {
            m_Decks = decks;
            m_Layers = layers;
            m_AiDecks = layers.AiDecks == null ? null : new HashSet<string>(layers.AiDecks);
        }

        // Every deck file in the directory, with the layers file; empty when
        // either is missing.
        public static Roster Load(string directory, string layersPath)
        {
            if (!Directory.Exists(directory) || !File.Exists(layersPath))
            {
                return new Roster(new List<DeckSpec>(), new Layers());
            }
            return new Roster(Directory.GetFiles(directory, "*.json").OrderBy(path => path, StringComparer.Ordinal)
                                  .Select(path => JsonConvert.DeserializeObject<DeckSpec>(File.ReadAllText(path)))
                                  .ToList(),
                              JsonConvert.DeserializeObject<Layers>(File.ReadAllText(layersPath)));
        }

        // The prior layers: what a player knows people play. A deck tagged
        // with the local profile's name (DeckSpec.Owner) is never in the
        // prior when that profile plays.
        public List<DeckSpec> Prior(string human)
        {
            return m_Decks.Where(deck => m_Layers.Prior.Contains(deck.Kind) && !Owned(deck, human)).ToList();
        }

        // The tracked development folds exclude held-out decks. Local decks
        // imported from the client's assets may also play in the rookie band.
        public static HashSet<string> RankedDeckNames(string deckFolds)
        {
            return new HashSet<string>(JObject.Parse(deckFolds)["folds"].Children<JProperty>()
                .SelectMany(fold => fold.Value.Values<string>()), StringComparer.Ordinal);
        }

        public List<DeckSpec> RankedPrior(string human, HashSet<string> developmentDecks)
        {
            return Prior(human).Where(deck => developmentDecks.Contains(deck.Name)).ToList();
        }

        public DeckSpec DrawRanked(Random random, string human, RankedOpponent opponent, HashSet<string> developmentDecks)
        {
            var eligible = m_Decks.Where(deck => !Owned(deck, human) && deck.Versus == null &&
                (developmentDecks.Contains(deck.Name) || (deck.Kind == "low" && deck.Source != null &&
                    deck.Source.StartsWith("client asset ", StringComparison.Ordinal))))
                .GroupBy(RankedDeckBand).ToDictionary(band => band.Key, band => band.ToList());
            for (int band = opponent.DeckBand; band >= 0; band--)
            {
                if (!eligible.TryGetValue(band, out List<DeckSpec> pool))
                {
                    continue;
                }
                List<DeckSpec> alternatives = pool.Where(deck => deck.Name != m_LastRanked).ToList();
                if (alternatives.Count > 0)
                {
                    pool = alternatives;
                }
                // Deal each faction evenly, regardless of how many lists it has.
                DeckSpec drawn = pool[DealModes.Surprise(pool.Select(deck => deck.Faction).ToList(), random)];
                m_LastRanked = drawn.Name;
                return drawn;
            }
            return null;
        }

        private static int RankedDeckBand(DeckSpec deck)
        {
            switch (deck.Kind)
            {
                case "low":
                case "meme":
                    return 0;
                case "netdeck":
                    return 1;
                case "meta":
                    switch (deck.Tier)
                    {
                        case "Tier 3":
                        case "Low Tier 2":
                            return 2;
                        case "Tier 1":
                        case "High Tier 2":
                        case "Tournament":
                            return 3;
                    }
                    break;
            }
            return -1;
        }

        // An opponent deck: a layer by its share, a deck by its weight within
        // the layer; never a deck tagged with the playing profile's name or
        // the previous opponent; never a variant made against another faction
        // than the human deck's (DeckSpec.Versus). One draw of `random`.
        // Null when no deck qualifies (the client's own deck then stays).
        public DeckSpec Draw(Random random, string human, string humanFaction = null)
        {
            List<DeckSpec> open = m_Decks.Where(deck => !Owned(deck, human) && deck.Name != m_Last && m_Layers.Shares.ContainsKey(deck.Kind ?? "") &&
                                                        (m_AiDecks == null || m_AiDecks.Contains(deck.Name)) &&
                                                        (humanFaction == null || deck.Versus == null || deck.Versus == humanFaction)).ToList();
            if (open.Count == 0)
            {
                return null;
            }
            Dictionary<string, double> totals = open.GroupBy(deck => deck.Kind).ToDictionary(group => group.Key, group => group.Sum(deck => deck.Weight));
            double pick = random.NextDouble() * totals.Keys.Sum(kind => m_Layers.Shares[kind]);
            foreach (DeckSpec deck in open)
            {
                pick -= m_Layers.Shares[deck.Kind] * deck.Weight / totals[deck.Kind];
                if (pick < 0)
                {
                    m_Last = deck.Name;
                    return deck;
                }
            }
            m_Last = open[open.Count - 1].Name;
            return open[open.Count - 1];
        }

        // Strict deck pool for one DealMode (without fallback), respecting profile ownership,
        // optional Layers.AiDecks subsetting, and faction-specific variant tags. Competitive
        // tiers strictly exclude low/tutorial decks and belief-only prior variants.
        public List<DeckSpec> EligibleForMode(DealMode mode, string human, string humanFaction = null)
        {
            return m_Decks.Where(deck => !Owned(deck, human) &&
                                         (m_AiDecks == null || m_AiDecks.Contains(deck.Name)) &&
                                         (humanFaction == null || deck.Versus == null || deck.Versus == humanFaction) &&
                                         MatchesMode(deck, mode)).ToList();
        }

        // Faction-balanced draw for a Practice/Casual DealMode: uniform faction first via
        // DealModes.Surprise, then uniform deck within the faction. Never repeats m_Last when
        // more than one deck is eligible; competitive modes fall back only across broader
        // non-low pools (never DealMode.All). Returns null when no eligible deck exists.
        public DeckSpec DrawForMode(DealMode mode, Random random, string human, string humanFaction = null)
        {
            List<DeckSpec> pool = null;
            foreach (DealMode candidate in FallbackOrder(mode))
            {
                List<DeckSpec> found = EligibleForMode(candidate, human, humanFaction);
                if (found.Count > 0)
                {
                    pool = found;
                    break;
                }
            }
            if (pool == null || pool.Count == 0)
            {
                return null;
            }
            List<DeckSpec> alternatives = pool.Where(deck => deck.Name != m_Last).ToList();
            if (alternatives.Count > 0)
            {
                pool = alternatives;
            }
            int index = DealModes.Surprise(pool.Select(deck => deck.Faction ?? "").ToList(), random);
            if (index < 0)
            {
                return null;
            }
            DeckSpec drawn = pool[index];
            m_Last = drawn.Name;
            return drawn;
        }

        private static DealMode[] FallbackOrder(DealMode mode)
        {
            switch (mode)
            {
                case DealMode.UltraMeta:
                    return new[] { DealMode.UltraMeta, DealMode.Meta, DealMode.MetaVariants, DealMode.OffMeta };
                case DealMode.Meta:
                    return new[] { DealMode.Meta, DealMode.MetaVariants, DealMode.OffMeta };
                case DealMode.MetaVariants:
                    return new[] { DealMode.MetaVariants, DealMode.Meta, DealMode.OffMeta };
                case DealMode.OffMeta:
                    return new[] { DealMode.OffMeta, DealMode.MetaVariants, DealMode.Meta };
                default:
                    return new[] { DealMode.All };
            }
        }

        private static bool MatchesMode(DeckSpec deck, DealMode mode)
        {
            if (deck == null || string.Equals(deck.Kind, "prior-variant", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (mode == DealMode.All)
            {
                return true;
            }
            if (IsLowOrClientAsset(deck))
            {
                return false;
            }
            switch (mode)
            {
                case DealMode.UltraMeta:
                    return deck.Kind == "meta" &&
                           (deck.Tier == "Tier 1" || deck.Tier == "High Tier 2" || deck.Tier == "Tournament");
                case DealMode.Meta:
                    return deck.Kind == "meta";
                case DealMode.MetaVariants:
                    return deck.Kind == "meta" || deck.Kind == "netdeck" ||
                           (deck.Kind != null && deck.Kind.StartsWith("variant-", StringComparison.OrdinalIgnoreCase));
                case DealMode.OffMeta:
                    return deck.Kind == "netdeck" || deck.Kind == "meme";
                default:
                    return false;
            }
        }

        private static bool IsLowOrClientAsset(DeckSpec deck)
        {
            if (deck == null)
            {
                return true;
            }
            if (string.Equals(deck.Kind, "low", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(deck.Kind, "variant-low", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(deck.Kind, "prior-variant", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return deck.Source != null && deck.Source.StartsWith("client asset", StringComparison.OrdinalIgnoreCase);
        }

        private static bool Owned(DeckSpec deck, string human)
        {
            return deck.Owner != null && string.Equals(deck.Owner, human, StringComparison.OrdinalIgnoreCase);
        }
    }
}

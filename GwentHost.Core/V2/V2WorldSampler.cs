using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using GwentAI.Search;
using GwentCore;
using GwentGameplay;
using HarmonyLib;
using RedTools;

namespace GwentHost.V2
{
    internal sealed class V2WorldSampler
    {
        private static readonly AccessTools.FieldRef<CardPower, int> s_BasePower =
            AccessTools.FieldRefAccess<CardPower, int>("<BasePower>k__BackingField");
        private static readonly AccessTools.FieldRef<CardPower, int> s_CurrentPower =
            AccessTools.FieldRefAccess<CardPower, int>("<CurrentPower>k__BackingField");
        private static readonly AccessTools.FieldRef<RequestMulliganAction, HashSet<int>> s_Blacklist =
            AccessTools.FieldRefAccess<RequestMulliganAction, HashSet<int>>("m_BlacklistedTemplates");

        private readonly V2Catalog m_Catalog;
        private readonly EPlayerId m_Seat, m_Opponent;
        private readonly EFactionId m_Faction;
        private readonly CardDefinition m_Leader;
        private readonly BattleDeck m_OwnInitialDeck;
        private readonly bool m_Arena;
        private readonly int m_OppDeckSize, m_OppLeaderId, m_InitialUnseen;
        private readonly int[] m_Golds, m_Silvers, m_Bronzes, m_Ambushes, m_ExtraCandidates;
        private readonly double[] m_HandWeights, m_DeckWeights, m_CombinedWeights;
        private readonly float[] m_Buffs;
        private readonly PublicBuffSummary m_PublicBuffs;
        private readonly Dictionary<ushort, int> m_Recalled;
        private readonly ushort[] m_RecalledIds;
        private readonly Dictionary<int, int> m_Known;
        private readonly Dictionary<ushort, List<int>> m_CreatedAmbushes;
        private readonly Dictionary<ushort, (int Curr, int Base)> m_RememberedPower;
        private readonly ushort[] m_Hand, m_Deck, m_Board;
        private readonly ushort[] m_InitialHand, m_InitialDeck, m_ExtraHand, m_ExtraDeck;
        private readonly HashSet<ushort> m_OwnPinned, m_Shown, m_OppPublicTop;

        internal V2WorldSampler(V2Catalog catalog, GameController game, V2Tracker tracker, EPlayerId seat, bool arena, V2FullOutputs root)
        {
            if (root.VocabSize != catalog.VocabSize)
            {
                throw new InvalidOperationException($"model vocabulary size {root.VocabSize} differs from client size {catalog.VocabSize}");
            }
            m_Catalog = catalog;
            m_Seat = seat;
            m_Opponent = game.PlayerManager.GetOpponentPlayerId(seat);
            m_Arena = arena;
            m_Faction = game.PlayerManager.GetPlayer(m_Opponent).FactionId;
            m_OwnInitialDeck = game.GameInstance.Settings.GetPlayerSettings(seat).Deck;
            BattleDeck opponentDeck = game.GameInstance.Settings.GetPlayerSettings(m_Opponent).Deck;
            // Both seats know each starting deck's size and leader.
            m_Leader = new CardDefinition(opponentDeck.Leader.TemplateId, isPremium: false);
            m_OppDeckSize = opponentDeck.Cards.Count;
            m_OppLeaderId = m_Opponent == EPlayerId.P1 ? 1 : m_OwnInitialDeck.Cards.Count + 2;
            int seatIndex = seat.ToIndex();
            int opponentIndex = m_Opponent.ToIndex();
            Dictionary<ushort, int> memory = tracker.Remembered[seatIndex];
            m_RememberedPower = tracker.RememberedPower[seatIndex];
            m_PublicBuffs = tracker.GetPublicBuffSummary(game, seat, memory, m_Opponent);

            var belief = new Belief(null) { CreatedFaceDown = true };
            Belief.Preparation prepared = belief.Prepare(game, seat, memory);
            m_Recalled = prepared.RecalledCards.ToDictionary();
            m_RecalledIds = m_Recalled.Keys.Order().ToArray();
            m_CreatedAmbushes = prepared.CreatedCards.ToDictionary();
            m_Shown = Belief.Shown(game, seat).Keys.ToHashSet();
            // Instance IDs distinguish starting cards from generated cards and transformed leaders.
            // Scan both sides because an original spy can be visible on the observer's board.
            m_Known = new Dictionary<int, int>();
            const ELocation seenZones = ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged |
                ELocation.Siege | ELocation.Graveyard | ELocation.Void;
            foreach (Card card in game.CardManager.BoardManager.GetCardsInLocation(EPlayerId.P1 | EPlayerId.P2, seenZones))
            {
                if (IsOriginal(card.Id) && card.IsVisibleTo(seat) && IsCollectible(card.Template.Id))
                {
                    Add(m_Known, card.Template.Id);
                }
            }
            foreach (var (id, template) in m_Recalled)
            {
                if (IsOriginal(id) && IsCollectible(template) && (m_Shown.Contains(id) || memory.ContainsKey(id)))
                {
                    Add(m_Known, template);
                }
            }

            BoardSide side = game.CardManager.BoardManager.BoardSides[opponentIndex];
            m_Hand = Hidden(side.Hand.Cards);
            m_Deck = Hidden(side.Deck.Cards);
            m_Board = Hidden(side.Melee.Cards.Concat(side.Ranged.Cards).Concat(side.Siege.Cards));
            m_InitialHand = m_Hand.Where(IsOriginal).ToArray();
            m_InitialDeck = m_Deck.Where(IsOriginal).ToArray();
            m_ExtraHand = m_Hand.Where(id => !IsOriginal(id)).ToArray();
            m_ExtraDeck = m_Deck.Where(id => !IsOriginal(id)).ToArray();
            m_InitialUnseen = m_OppDeckSize - m_Known.Values.Sum() - m_Board.Count(IsOriginal);
            m_OwnPinned = tracker.ActiveOwnTop(game, seat).Concat(m_Shown).ToHashSet();
            m_OppPublicTop = tracker.PublicTopSpawns[opponentIndex].ToHashSet();

            m_Golds = Pool(ECardTier.Gold);
            m_Silvers = Pool(ECardTier.Silver);
            m_Bronzes = Pool(ECardTier.Bronze);
            m_Ambushes = m_Silvers.Concat(m_Bronzes).Concat(m_Golds)
                .Where(id => m_Catalog.TemplatesById[id].IsAmbush).ToArray();
            if (!m_Arena)
            {
                m_Ambushes = m_Ambushes.Length == 0 ? m_Bronzes : m_Ambushes.Order().ToArray();
            }
            m_ExtraCandidates = m_ExtraHand.Length + m_ExtraDeck.Length == 0
                ? Array.Empty<int>() : m_Golds.Concat(m_Silvers).Concat(m_Bronzes).ToArray();
            m_HandWeights = Array.ConvertAll(root.BeliefHandProbs, value => value > 0 ? (double)value : 0d);
            m_DeckWeights = Array.ConvertAll(root.BeliefDeckProbs, value => value > 0 ? (double)value : 0d);
            m_Buffs = root.BeliefBuffs;
            // Cards created during play do not contribute to the starting-deck belief.
            int totalUnknown = Math.Max(1, m_InitialHand.Length + m_InitialDeck.Length);
            float handFraction = (float)m_InitialHand.Length / totalUnknown;
            float deckFraction = (float)m_InitialDeck.Length / totalUnknown;
            m_CombinedWeights = m_HandWeights.Zip(m_DeckWeights,
                (hand, deck) => (double)(handFraction * (float)hand + deckFraction * (float)deck)).ToArray();

            ushort[] Hidden(IEnumerable<Card> cards) =>
                cards.Where(card => !card.IsInExecutionStack && !card.IsWaitingToDie && !card.IsVisibleTo(seat) && !m_Recalled.ContainsKey(card.Id))
                    .Select(card => card.Id).Order().ToArray();
        }

        private bool IsOriginal(ushort id) => id > m_OppLeaderId && id <= m_OppLeaderId + m_OppDeckSize;

        private bool IsCollectible(int id) => m_Catalog.TryGetTemplate(id, out CardTemplate template)
            && template.Availability == EAvailability.BaseSet && template.Tier != ECardTier.Leader;

        private int[] Pool(ECardTier tier) => m_Arena
            ? Belief.ArenaPool(tier).Select(card => card.Id).ToArray()
            : m_Catalog.TemplatesById.Values.Where(card => card.Availability == EAvailability.BaseSet && card.Tier == tier
                && (card.FactionId == m_Faction || card.FactionId == EFactionId.Neutral)).Select(card => card.Id).Order().ToArray();

        private ECardTier Tier(int id) => m_Catalog.TemplatesById[id].Tier;

        internal BattleDeck[] Apply(GameController game, V2WorldRandom random, int worldIndex)
        {
            if (m_InitialUnseen < m_InitialHand.Length + m_InitialDeck.Length)
            {
                throw new InvalidOperationException("public cards leave too few slots in the sampled starting deck");
            }
            // Alternate sharper and wider Constructed beliefs by admitted world index.
            double uniformMix = m_Arena ? 0.15 : worldIndex % 2 == 0 ? 0.04 : 0.14;
            var templatePlan = new List<KeyValuePair<ushort, int>>(m_RecalledIds.Length + m_Board.Length + m_Hand.Length + m_Deck.Length);
            for (int i = 0; i < m_RecalledIds.Length; i++)
            {
                ushort rid = m_RecalledIds[i];
                templatePlan.Add(KeyValuePair.Create(rid, m_Recalled[rid]));
            }
            var counts = new Dictionary<int, int>(m_Known);
            int golds = Math.Max(0, (m_Arena ? ArenaDraft.Golds : 4) - TierCount(counts, ECardTier.Gold));
            int silvers = Math.Max(0, (m_Arena ? ArenaDraft.Silvers : 6) - TierCount(counts, ECardTier.Silver));
            int bronzes = Math.Max(0, Math.Max(ArenaDraft.Bronzes, m_OppDeckSize - ArenaDraft.Golds - ArenaDraft.Silvers)
                - TierCount(counts, ECardTier.Bronze));
            foreach (ushort id in m_Board)
            {
                IEnumerable<int> candidates = m_CreatedAmbushes.TryGetValue(id, out List<int> created) && created.Count > 0
                    ? created : m_Ambushes;
                bool original = IsOriginal(id);
                if (original)
                {
                    candidates = candidates.Where(template => Tier(template) switch
                    {
                        ECardTier.Gold => golds > 0 && !counts.ContainsKey(template),
                        ECardTier.Silver => silvers > 0 && !counts.ContainsKey(template),
                        ECardTier.Bronze when m_Arena => bronzes > 0 && !counts.ContainsKey(template),
                        ECardTier.Bronze => counts.GetValueOrDefault(template) < 3,
                        _ => false,
                    });
                }
                int chosen = Draw(candidates, m_HandWeights, uniformMix, random);
                if (original)
                {
                    Add(counts, chosen);
                    switch (Tier(chosen))
                    {
                        case ECardTier.Gold: golds--; break;
                        case ECardTier.Silver: silvers--; break;
                        case ECardTier.Bronze: bronzes = Math.Max(0, bronzes - 1); break;
                    }
                }
                templatePlan.Add(KeyValuePair.Create(id, chosen));
            }

            int[] knownBronzes = counts.Where(entry => Tier(entry.Key) == ECardTier.Bronze).Select(entry => entry.Value).ToArray();
            int singletons = knownBronzes.Count(count => count == 1);
            int maxCopies = knownBronzes.DefaultIfEmpty().Max();
            bool CanPair(int count) => maxCopies <= 2 && count >= singletons && (count - singletons) % 2 == 0;
            (int needGold, int needSilver, int needBronze) = m_Arena
                ? ArenaBudget(m_InitialUnseen, golds, silvers, bronzes, random)
                : ConstructedBudget(m_InitialUnseen, golds, silvers,
                    counts.ContainsKey(V2Catalog.TplCiriNova) && !counts.ContainsKey(V2Catalog.TplShupe) ? CanPair : null, random);

            var unseen = new List<int>(m_InitialUnseen);
            for (int i = 0; i < needGold; i++)
            {
                AddUnseen(Draw(m_Golds.Where(id => !counts.ContainsKey(id) && (m_Arena || id switch
                {
                    V2Catalog.TplCiriNova => CanPair(needBronze) && !counts.ContainsKey(V2Catalog.TplShupe),
                    V2Catalog.TplShupe => maxCopies <= 1 && !counts.ContainsKey(V2Catalog.TplCiriNova),
                    _ => true,
                })), m_CombinedWeights, uniformMix, random));
            }
            for (int i = 0; i < needSilver; i++)
            {
                AddUnseen(Draw(m_Silvers.Where(id => !counts.ContainsKey(id)), m_CombinedWeights, uniformMix, random));
            }

            int cap = m_Arena ? 1 : CanPair(needBronze) && counts.ContainsKey(V2Catalog.TplCiriNova) ? 2
                : maxCopies <= 1 && counts.ContainsKey(V2Catalog.TplShupe) ? 1 : 3;
            if (cap == 2)
            {
                int[] singles = counts.Where(entry => entry.Value == 1 && Tier(entry.Key) == ECardTier.Bronze).Select(entry => entry.Key).Order().ToArray();
                foreach (int id in singles)
                {
                    AddUnseen(id);
                    needBronze--;
                }
                while (needBronze >= 2)
                {
                    int id = Draw(m_Bronzes.Where(id => !counts.ContainsKey(id)), m_CombinedWeights, uniformMix, random);
                    AddUnseen(id);
                    AddUnseen(id);
                    needBronze -= 2;
                }
            }
            for (int i = 0; i < needBronze; i++)
            {
                AddUnseen(Draw(m_Bronzes.Where(id => counts.GetValueOrDefault(id) < cap), m_CombinedWeights, uniformMix, random));
            }

            var hand = new List<int>(m_InitialHand.Length);
            for (int i = 0; i < m_InitialHand.Length; i++)
            {
                int index = Pick(unseen.Count, j => HandOdds(unseen[j]), random);
                hand.Add(unseen[index]);
                unseen[index] = unseen[^1];
                unseen.RemoveAt(unseen.Count - 1);
            }
            DeckOrder.Shuffle(hand, random);
            DeckOrder.Shuffle(unseen, random);
            for (int i = 0; i < m_InitialHand.Length; i++)
            {
                templatePlan.Add(KeyValuePair.Create(m_InitialHand[i], hand[i]));
            }
            for (int i = 0; i < m_InitialDeck.Length; i++)
            {
                templatePlan.Add(KeyValuePair.Create(m_InitialDeck[i], unseen[i]));
            }
            foreach (var (ids, weights) in new[] { (m_ExtraHand, m_HandWeights), (m_ExtraDeck, m_DeckWeights) })
            {
                foreach (ushort id in ids)
                {
                    templatePlan.Add(KeyValuePair.Create(id, Draw(m_ExtraCandidates, weights, uniformMix, random)));
                }
            }

            var cards = counts.OrderBy(entry => entry.Key)
                .SelectMany(entry => Enumerable.Repeat(new CardDefinition(entry.Key, isPremium: false), entry.Value)).ToList();
            if (cards.Count != m_OppDeckSize)
            {
                throw new InvalidOperationException("sampled starting deck does not have the public deck size");
            }
            BattleDeck[] initial = new BattleDeck[2];
            initial[m_Seat.ToIndex()] = m_OwnInitialDeck;
            initial[m_Opponent.ToIndex()] = new BattleDeck(m_Faction, m_Leader, cards, null);
            ApplyPlan(game, templatePlan, random);
            return initial;

            void AddUnseen(int id)
            {
                Add(counts, id);
                unseen.Add(id);
            }
        }

        private void ApplyPlan(GameController game, List<KeyValuePair<ushort, int>> templatePlan, V2WorldRandom random)
        {
            try
            {
                BoardManager board = game.CardManager.BoardManager;
                Location ownDeck = board.GetLocation(m_Seat, ELocation.Deck);
                Location oppDeck = board.GetLocation(m_Opponent, ELocation.Deck);
                Card[] ownOrder = ReorderedCards(ownDeck, m_OwnPinned, null, random);
                Card[] oppOrder = ReorderedCards(oppDeck, m_Shown, m_OppPublicTop, random);
                int worldSeed = random.NextGameSeed();
                Belief.ApplyWorldTemplates(game, templatePlan.Select(entry => KeyValuePair.Create(
                    game.CardManager.GetCard(entry.Key) ?? throw new InvalidOperationException($"sampled card {entry.Key} is missing"),
                    entry.Value)).ToList());
                ApplyDeckOrder(ownDeck, ownOrder);
                ApplyDeckOrder(oppDeck, oppOrder);
                foreach (ARequestAction request in game.RequestManager.Requests)
                {
                    if (request is RequestMulliganAction mulligan && request.PlayerId == m_Opponent)
                    {
                        s_Blacklist(mulligan).Clear();
                    }
                }
                Belief.SyncDeckState(game, m_Seat);
                Belief.SyncDeckState(game, m_Opponent);
                game.RandomGenerator.Copy(new MersenneTwisterRandom(worldSeed));
                ApplyBuffs(game, oppDeck, random);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Applying a plan can partially mutate a clone. The search discards it on failure.
                throw new InvalidOperationException("failed to apply the sampled world", error);
            }
        }

        internal static void Reorder(Location deck, ISet<ushort> fixedIds, ISet<ushort> publicTop, Random random) =>
            ApplyDeckOrder(deck, ReorderedCards(deck, fixedIds, publicTop, random));

        private static Card[] ReorderedCards(Location deck, ISet<ushort> fixedIds, ISet<ushort> publicTop, Random random)
        {
            bool Stays(Card card) => fixedIds.Contains(card.Id) || card.IsInExecutionStack || card.IsWaitingToDie;
            // Keep the slots of shown and in-flight cards. Publicly spawned
            // Guardian tokens take the first remaining slots in stable ID order.
            var free = deck.Cards.Where(card => !Stays(card)).OrderBy(card => card.Id).ToList();
            var top = free.Where(card => publicTop?.Contains(card.Id) == true).ToList();
            free.RemoveAll(card => publicTop?.Contains(card.Id) == true);
            DeckOrder.Shuffle(free, random);
            var replacements = new Queue<Card>(top.Concat(free));
            return deck.Cards.Select(card => Stays(card) ? card : replacements.Dequeue()).ToArray();
        }

        private static void ApplyDeckOrder(Location deck, Card[] order)
        {
            if (deck.Cards.Count != order.Length)
            {
                throw new InvalidOperationException("transform changed the sampled deck's size");
            }
            for (int i = 0; i < order.Length; i++)
            {
                order[i].Position = new CardPosition(deck.PlayerId, ELocation.Deck, i);
                deck.Cards[i] = order[i];
            }
        }

        private static void Add(Dictionary<int, int> counts, int id) => counts[id] = counts.GetValueOrDefault(id) + 1;

        private int TierCount(Dictionary<int, int> counts, ECardTier tier) =>
            counts.Where(entry => Tier(entry.Key) == tier).Sum(entry => entry.Value);

        private static (int, int, int) ArenaBudget(int count, int golds, int silvers, int bronzes, Random random)
        {
            if (count >= golds + silvers + bronzes)
            {
                return (golds, silvers, count - golds - silvers);
            }
            int[] remaining = { golds, silvers, bronzes };
            int[] needed = new int[remaining.Length];
            int available = remaining.Sum();
            for (int i = 0; i < count; i++)
            {
                int slot = random.Next(available--);
                int tier = slot < remaining[0] ? 0 : slot < remaining[0] + remaining[1] ? 1 : 2;
                remaining[tier]--;
                needed[tier]++;
            }
            return (needed[0], needed[1], needed[2]);
        }

        private static (int, int, int) ConstructedBudget(int count, int golds, int silvers, Func<int, bool> canPair, Random random)
        {
            var budgets = new List<(int Gold, int Silver, int Bronze, float Weight)>();
            for (int g = 0; g <= Math.Min(golds, count); g++)
            {
                for (int s = 0; s <= Math.Min(silvers, count - g); s++)
                {
                    // Full gold/silver budgets are more likely. Each unfilled slot costs a factor of four.
                    budgets.Add((g, s, count - g - s, MathF.Pow(0.25f, golds + silvers - g - s)));
                }
            }
            if (canPair != null && budgets.Any(budget => canPair(budget.Bronze)))
            {
                budgets.RemoveAll(budget => !canPair(budget.Bronze));
            }
            float draw = (float)random.NextDouble() * budgets.Sum(budget => budget.Weight);
            foreach (var budget in budgets)
            {
                if ((draw -= budget.Weight) <= 0f) return (budget.Gold, budget.Silver, budget.Bronze);
            }
            var fallback = budgets[^1];
            return (fallback.Gold, fallback.Silver, fallback.Bronze);
        }

        private int Draw(IEnumerable<int> ids, double[] weights, double uniformMix, Random random)
        {
            int[] pool = ids.ToArray();
            if (pool.Length == 0)
            {
                throw new InvalidOperationException("no legal templates remain in the belief pool");
            }
            if (pool.Length == 1)
            {
                return pool[0];
            }
            double total = pool.Sum(id => weights[m_Catalog.ToVocab(id)]);
            double uniform = 1d / pool.Length;
            double draw = random.NextDouble();
            double cumulative = 0;
            foreach (int id in pool)
            {
                double posterior = total > 1e-8 ? weights[m_Catalog.ToVocab(id)] / total : uniform;
                cumulative += (1 - uniformMix) * posterior + uniformMix * uniform;
                if (draw <= cumulative) return id;
            }
            return pool[^1];
        }

        private double HandOdds(int id)
        {
            int vocab = m_Catalog.ToVocab(id);
            double hand = Math.Max(1e-4f, m_HandWeights[vocab]);
            double deck = Math.Max(1e-4f, m_DeckWeights[vocab]);
            return Math.Clamp(hand / (hand + deck), 0.05, 0.95);
        }

        private static int Pick(int count, Func<int, double> weight, Random random)
        {
            double total = 0;
            for (int i = 0; i < count; i++)
            {
                total += weight(i);
            }
            double draw = total * random.NextDouble();
            for (int i = 0; i < count - 1; i++)
            {
                if ((draw -= weight(i)) <= 0)
                {
                    return i;
                }
            }
            return count - 1;
        }

        private void ApplyBuffs(GameController game, Location deck, Random random)
        {
            int handApplied = 0;
            int deckApplied = 0;
            // 1. Restore last-seen power of previously-visible concealed/bounced opponent cards.
            for (int i = 0; i < m_RecalledIds.Length; i++)
            {
                ushort id = m_RecalledIds[i];
                if (m_RememberedPower.TryGetValue(id, out var power))
                {
                    Card card = game.CardManager.GetCard(id);
                    if (card == null) continue;
                    s_BasePower(card.Data.Power) = Math.Max(0, power.Base);
                    s_CurrentPower(card.Data.Power) = Math.Max(0, power.Curr);
                    int restored = Math.Max(0, card.Data.Power.CurrentPower - card.Template.Power);
                    if (card.Position.Location == ELocation.Hand) handApplied += restored;
                    if (card.Position.Location == ELocation.Deck) deckApplied += restored;
                }
            }

            // 2. Exact deterministic public global buffs on hidden opponent hand & deck units.
            Card[] hand = new Card[m_Hand.Length];
            for (int i = 0; i < m_Hand.Length; i++)
            {
                Card c = game.CardManager.GetCard(m_Hand[i]);
                hand[i] = c;
                if (c != null) handApplied += ApplyPublicBuff(c);
            }
            Card[] deckCards = new Card[m_Deck.Length];
            for (int i = 0; i < m_Deck.Length; i++)
            {
                Card c = game.CardManager.GetCard(m_Deck[i]);
                deckCards[i] = c;
                if (c != null) deckApplied += ApplyPublicBuff(c);
            }

            // 2b. Apply deterministic public buffs to concealed recalled opponent cards in deck/hand
            // (especially Nekker Warrior copies spawned into deck with no remembered power, and
            // recalled deck/hand units that gained further public buffs without double-counting).
            for (int i = 0; i < m_RecalledIds.Length; i++)
            {
                ushort id = m_RecalledIds[i];
                Card card = game.CardManager.GetCard(id);
                if (card == null) continue;
                ELocation loc = card.Position.Location;
                if (card.IsVisibleTo(m_Seat) || (loc != ELocation.Deck && loc != ELocation.Hand))
                {
                    continue;
                }
                var (boostDelta, strengthenDelta) = CalcPublicDeltas(card);
                if (boostDelta == 0 && strengthenDelta == 0)
                {
                    continue;
                }
                int extraBoost, extraStr;
                if (!m_RememberedPower.ContainsKey(id))
                {
                    extraBoost = boostDelta;
                    extraStr = strengthenDelta;
                }
                else if (card.Data.Power.CurrentPower >= card.Data.Power.BasePower)
                {
                    int alreadyStr = Math.Max(0, card.Data.Power.BasePower - card.Template.Power);
                    int alreadyBoost = Math.Max(0, card.Data.Power.CurrentPower - card.Data.Power.BasePower);
                    extraBoost = Math.Max(0, boostDelta - alreadyBoost);
                    extraStr = Math.Max(0, strengthenDelta - alreadyStr);
                }
                else
                {
                    extraBoost = 0;
                    extraStr = 0;
                }
                int totalD = extraBoost + extraStr;
                if (totalD > 0)
                {
                    s_BasePower(card.Data.Power) += extraStr;
                    s_CurrentPower(card.Data.Power) += totalD;
                    if (loc == ELocation.Hand) handApplied += totalD;
                    else deckApplied += totalD;
                }
            }

            // Stefan Skellen (+5 boost on opponent's known pending top-of-deck card, even if recalled).
            // Skip if deck[0] is a publicly-spawned top token (e.g. Lesser Guardian) or already visible.
            Card top = deck.Cards.Count > 0 ? deck.Cards[0] : null;
            if (m_PublicBuffs.SkellenTopPending > 0 && top != null
                && !m_OppPublicTop.Contains(top.Id) && !top.IsVisibleTo(m_Seat) && Meta(top).IsUnit)
            {
                s_CurrentPower(top.Data.Power) += 5;
                deckApplied += 5;
            }

            // 3. Fair residual hidden hand/deck buff distribution from fair neural belief_buffs
            // (with minimal legacy fallback only when belief_buffs is missing or exact zero).
            bool legacyZero = m_Buffs == null || m_Buffs.Length < 3
                || (m_Buffs[0] == 0f && m_Buffs[1] == 0f && m_Buffs[2] == 0f && (m_Buffs.Length < 4 || m_Buffs[3] == 0f));
            float targetHand = legacyZero
                ? Math.Min(18f, (m_PublicBuffs.HawkerSupport * 3 + m_PublicBuffs.DragoonTicks + m_PublicBuffs.MahakamHorn * 3) * 0.65f)
                : Math.Clamp(m_Buffs[0] * 20f, 0f, 35f);
            float targetMax = legacyZero ? Math.Min(9f, targetHand) : Math.Clamp(m_Buffs[1] * 20f, 0f, 25f);
            float targetDeck = legacyZero ? Math.Min(12f, m_PublicBuffs.Dandelion * 6 * 0.65f) : Math.Clamp(m_Buffs[2] * 30f, 0f, 35f);
            int Rounded(float power) => (int)MathF.Round(power, MidpointRounding.AwayFromZero);

            int remHand = Math.Clamp(Rounded(targetHand) - handApplied, 0, 30);
            if (remHand > 0)
            {
                var eligibleHand = new List<Card>(hand.Length + m_RecalledIds.Length);
                for (int i = 0; i < hand.Length; i++)
                {
                    Card c = hand[i];
                    if (c != null && Meta(c) is { IsUnit: true, IsDisloyal: false })
                    {
                        eligibleHand.Add(c);
                    }
                }
                // Also include concealed non-disloyal recalled hand units as residual rem_hand targets.
                for (int i = 0; i < m_RecalledIds.Length; i++)
                {
                    Card c = game.CardManager.GetCard(m_RecalledIds[i]);
                    if (c != null && c.Position.Location == ELocation.Hand && !c.IsVisibleTo(m_Seat)
                        && Meta(c) is { IsUnit: true, IsDisloyal: false })
                    {
                        eligibleHand.Add(c);
                    }
                }
                ApplyResidualEligible(eligibleHand, remHand, Rounded(targetMax), 3, random);
            }

            int remDeck = Math.Clamp(Rounded(targetDeck) - deckApplied, 0, 30);
            if (remDeck > 0 && deckCards.Length > 0)
            {
                var eligibleDeck = new List<Card>(deckCards.Length);
                for (int i = 0; i < deckCards.Length; i++)
                {
                    Card c = deckCards[i];
                    if (c != null && Meta(c) is { IsUnit: true, IsDisloyal: false })
                    {
                        eligibleDeck.Add(c);
                    }
                }
                ApplyResidualEligible(eligibleDeck, remDeck, 0, 2, random);
            }
        }

        private StaticCardMeta Meta(Card card) => m_Catalog.MetaByVocab[m_Catalog.ToVocab(card.Template.Id)];

        private (int BoostDelta, int StrengthenDelta) CalcPublicDeltas(Card card)
        {
            StaticCardMeta meta = Meta(card);
            if (!meta.IsUnit)
            {
                return (0, 0);
            }
            int id = card.Template.Id;
            int strengthen = (m_Catalog.HasCategoryBit(id, V2Catalog.CatDwarfBit) ? m_PublicBuffs.DennisCranmer : 0) +
                (m_Catalog.HasCategoryBit(id, V2Catalog.CatTuirseachBit) ? m_PublicBuffs.ClanVeteran : 0);
            int boost = (meta.IsDisloyal ? 0 : m_PublicBuffs.Foltest) +
                (id == V2Catalog.TplNekker ? m_PublicBuffs.Consumes : 0) +
                (id == V2Catalog.TplBloodyBaron ? m_PublicBuffs.EnemyDestroys : 0);
            return (boost, strengthen);
        }

        private int ApplyPublicBuff(Card card)
        {
            var (boost, strengthen) = CalcPublicDeltas(card);
            int total = boost + strengthen;
            if (total > 0)
            {
                s_BasePower(card.Data.Power) += strengthen;
                s_CurrentPower(card.Data.Power) += total;
            }
            return total;
        }

        private static void ApplyResidualEligible(List<Card> eligible, int remaining, int focus, int chunkSize, Random random)
        {
            if (remaining <= 0 || eligible.Count == 0)
            {
                return;
            }
            int first = Math.Clamp(focus, 0, remaining);
            if (chunkSize == 3)
            {
                Card card = eligible[Pick(eligible.Count, i => HandBuffWeight(eligible[i].Template.Id), random)];
                if (first > 0)
                {
                    s_CurrentPower(card.Data.Power) += first;
                    remaining -= first;
                }
            }
            while (remaining > 0)
            {
                int step = Math.Min(remaining, chunkSize);
                int index = chunkSize == 3
                    ? Pick(eligible.Count, i => HandBuffWeight(eligible[i].Template.Id), random)
                    : random.Next(eligible.Count);
                s_CurrentPower(eligible[index].Data.Power) += step;
                remaining -= step;
            }
        }

        private static double HandBuffWeight(int id) => id switch
        {
            V2Catalog.TplHattori or V2Catalog.TplBraenn or V2Catalog.TplElvenSwordmaster => 5,
            V2Catalog.TplVriheddVanguard or V2Catalog.TplFarseer or V2Catalog.TplSheldonSkaggs => 2,
            _ => 1,
        };
    }
}

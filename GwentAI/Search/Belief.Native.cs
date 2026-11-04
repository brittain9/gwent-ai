using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Native;
using GwentGameplay;

namespace GwentAI.Search
{
    // The belief on a native state (GWENT_NATIVE=1): Belief.cs's reads from
    // st_view and st_zone, its sampling unchanged, and the write half of
    // Determinize applied by st_determinize (plan 4.3).
    public partial class Belief
    {
        // The meta decks the belief draws opponents from, as the native search takes them
        // (GwSearchAgent.meta_json): the "prior" record of the belief golden. A weight crosses
        // as the 16 hex digits of its bits, since Mono's "R" does not always round-trip.
        internal string MetaJson()
        {
            System.Text.StringBuilder text = new System.Text.StringBuilder("[");
            for (int i = 0; i < m_Meta.Count; i++)
            {
                MetaDeck deck = m_Meta[i];
                text.Append(i > 0 ? "," : "").Append("{\"name\":").Append(Newtonsoft.Json.JsonConvert.ToString(deck.Name))
                    .Append(",\"faction\":").Append(deck.Faction == null ? "null" : Newtonsoft.Json.JsonConvert.ToString(deck.Faction))
                    .Append(",\"leader\":").Append(deck.Leader)
                    .Append(",\"weight\":\"").Append(BitConverter.DoubleToInt64Bits(deck.Weight).ToString("x16", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("\",\"cards\":[");
                bool first = true;
                foreach (KeyValuePair<int, int> card in deck.Counts)
                {
                    text.Append(first ? "" : ",").Append('[').Append(card.Key).Append(',').Append(card.Value).Append(']');
                    first = false;
                }
                text.Append("]}");
            }
            return text.Append(']').ToString();
        }

        private const ELocation Seen = ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege |
                                       ELocation.Graveyard | ELocation.Void;
        private const ELocation Hidden = ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege;

        private static void DeckIds(NState game, EPlayerId player, out int first, out int last)
        {
            int p1 = game.Decks.DeckSize(EPlayerId.P1);
            first = player == EPlayerId.P1 ? 1 : p1 + 2;
            last = player == EPlayerId.P1 ? p1 + 1 : p1 + game.Decks.DeckSize(EPlayerId.P2) + 2;
        }

        private static bool OwnedDeckCard(GwCard card, int first, int last)
        {
            CardTemplate template = Template(card.TemplateId);
            return card.Id >= first && card.Id <= last && template.Availability != EAvailability.NonOwnable && template.Tier != ECardTier.Leader;
        }

        public static Dictionary<int, int> KnownOpponentCards(NState game, EPlayerId observer)
        {
            EPlayerId opponent = NativeSeat.OpponentOf(observer);
            DeckIds(game, opponent, out int first, out int last);
            Dictionary<int, int> known = new Dictionary<int, int>();
            NView view = game.View(observer);
            foreach (GwCard card in view.InLocation(EPlayerId.P1 | EPlayerId.P2, Seen))
            {
                if (view.Visible(card) && OwnedDeckCard(card, first, last))
                {
                    known.TryGetValue(card.TemplateId, out int count);
                    known[card.TemplateId] = count + 1;
                }
            }
            return known;
        }

        // Known, with the recalled cards by id.
        public static Dictionary<int, int> Known(NState game, EPlayerId observer, IDictionary<ushort, int> remembered, Dictionary<ushort, int> shown,
                                                 out Dictionary<ushort, int> recalled)
        {
            EPlayerId opponent = NativeSeat.OpponentOf(observer);
            Dictionary<int, int> known = KnownOpponentCards(game, observer);
            recalled = new Dictionary<ushort, int>();
            if (remembered != null || shown.Count > 0)
            {
                NView view = game.View(observer);
                foreach (GwCard card in view.InLocation(opponent, Hidden))
                {
                    ushort id = (ushort)card.Id;
                    if (!view.Visible(card) && (shown.TryGetValue(id, out int seen) || (remembered != null && remembered.TryGetValue(id, out seen))))
                    {
                        recalled[id] = seen;
                        known.TryGetValue(seen, out int count);
                        known[seen] = count + 1;
                    }
                }
            }
            return known;
        }

        public static void Remember(NState game, EPlayerId observer, IDictionary<ushort, int> seen)
        {
            EPlayerId opponent = NativeSeat.OpponentOf(observer);
            DeckIds(game, opponent, out int first, out int last);
            NView view = game.View(observer);
            foreach (GwCard card in view.InLocation(EPlayerId.P1 | EPlayerId.P2, Seen))
            {
                if (view.Visible(card) && OwnedDeckCard(card, first, last))
                {
                    seen[(ushort)card.Id] = card.TemplateId;
                }
            }
            foreach (KeyValuePair<ushort, int> shown in Shown(game, observer))
            {
                if (shown.Key >= first && shown.Key <= last)
                {
                    seen[shown.Key] = shown.Value;
                }
            }
        }

        public static Dictionary<ushort, int> Shown(NState game, EPlayerId observer)
        {
            Dictionary<ushort, int> shown = new Dictionary<ushort, int>();
            foreach (NRequest request in game.Requests())
            {
                if (request.Type != ERequestType.Choice || request.TargetPlayer != observer || request.Player != observer)
                {
                    continue;
                }
                NRequestInfo info = game.Info(request.Id, observer);
                // OriginalChoices.Count == ValidChoices.Count: every copy has its original.
                if (info.Choices.Any(choice => choice.OriginalId == 0))
                {
                    continue;
                }
                NView view = game.View(observer);
                foreach (GwChoiceCard choice in info.Choices)
                {
                    if (view.Has(choice.OriginalId) && ((EPlayerId)view.Card(choice.OriginalId).Owner == observer || info.Header.RevealChoices != 0))
                    {
                        shown[(ushort)choice.OriginalId] = choice.DefinitionTemplate;
                    }
                }
            }
            return shown;
        }

        private List<MetaDeck> BestFits(NState game, EPlayerId observer, Dictionary<int, int> known, out int mismatches)
        {
            int leader = game.Decks.Leader[NativeSeat.OpponentOf(observer).ToIndex()];
            List<MetaDeck> best = new List<MetaDeck>();
            mismatches = int.MaxValue;
            foreach (MetaDeck deck in m_Meta)
            {
                if (deck.Leader != leader)
                {
                    continue;
                }
                int misses = Excess(known, deck.Counts).Values.Sum();
                if (misses < mismatches)
                {
                    best.Clear();
                    mismatches = misses;
                }
                if (misses == mismatches)
                {
                    best.Add(deck);
                }
            }
            if (best.Count == 0)
            {
                mismatches = 0;
            }
            return best;
        }

        public Preparation Prepare(NState game, EPlayerId observer, IDictionary<ushort, int> remembered)
        {
            EPlayerId opponent = NativeSeat.OpponentOf(observer);
            Preparation prepared = new Preparation { Shown = Shown(game, observer) };
            prepared.Known = Known(game, observer, remembered, prepared.Shown, out Dictionary<ushort, int> recalled);
            if (CreatedFaceDown)
            {
                Dictionary<ushort, int> memory = remembered == null ? new Dictionary<ushort, int>() : new Dictionary<ushort, int>(remembered);
                foreach (KeyValuePair<ushort, int> entry in recalled)
                {
                    memory[entry.Key] = entry.Value;
                }
                List<FaceDownGuess.Trace> history = game.CreationHistory(observer, memory);
                NView view = game.View(observer);
                HashSet<ushort> hidden = new HashSet<ushort>(view.InLocation(opponent, Hidden)
                    .Where(card => !view.Visible(card) && !recalled.ContainsKey((ushort)card.Id)).Select(card => (ushort)card.Id));
                foreach (KeyValuePair<ushort, int> entry in FaceDownGuess.Named(history, hidden, SpawnSourceOf))
                {
                    // A publicly named creation is recalled, not counted against the original list.
                    recalled[entry.Key] = entry.Value;
                }
                HashSet<ushort> faceDown = new HashSet<ushort>(view.InLocation(opponent, ELocation.Melee | ELocation.Ranged | ELocation.Siege)
                    .Where(card => !view.Visible(card) && !recalled.ContainsKey((ushort)card.Id)).Select(card => (ushort)card.Id));
                prepared.Created = FaceDownGuess.Created(history, faceDown,
                    creator => FaceDownGuess.Pool(creator, CreatedAmbushes(creator), WeightedFaceDown, SelfPlayStyle));
            }
            prepared.Recalled = recalled;
            if (PosteriorDecks)
            {
                int leader = game.Decks.Leader[opponent.ToIndex()];
                prepared.Candidates = m_Meta.Where(deck => deck.Leader == leader).ToList();
                if (prepared.Candidates.Count == 0)
                {
                    string faction = Normalized(NativeSeat.Of(game, opponent).Faction.ToString());
                    prepared.Candidates = m_Meta.Where(deck => deck.Faction != null && Normalized(deck.Faction) == faction).ToList();
                }
                prepared.Misses = prepared.Candidates.Select(deck => Excess(prepared.Known, deck.Counts).Values.Sum()).ToArray();
                prepared.Weights = prepared.Candidates.Select((deck, i) => deck.Weight * Math.Pow(MisfitWeight, prepared.Misses[i])).ToArray();
                prepared.WeightSum = prepared.Weights.Sum();
            }
            else
            {
                prepared.Fits = BestFits(game, observer, prepared.Known, out prepared.Mismatches);
            }
            prepared.OwnStates = CardStates(game, observer);
            return prepared;
        }

        // CardStates of the observer's Location.Cards in its deck, every entry.
        private static CardState[] CardStates(NState game, EPlayerId observer)
        {
            NView view = game.View(observer);
            List<int> deck = view.Zone(observer, ELocation.Deck);
            CardState[] states = new CardState[deck.Count];
            for (int i = 0; i < states.Length; i++)
            {
                GwCard card = view.Card(deck[i]);
                states[i] = new CardState { Template = card.TemplateId, Power = card.Power, Armor = card.Armor };
            }
            Array.Sort(states);
            return states;
        }

        public unsafe Determinization Determinize(NState copy, EPlayerId observer, Random random, Preparation prepared)
        {
            EPlayerId opponent = NativeSeat.OpponentOf(observer);
            NativeSeat opponentSeat = NativeSeat.Of(copy, opponent);
            Dictionary<ushort, int> shown = prepared.Shown;
            Dictionary<int, int> known = prepared.Known;
            MetaDeck guess;
            int mismatches;
            if (PosteriorDecks)
            {
                guess = PosteriorPick(prepared, random, out mismatches);
            }
            else
            {
                mismatches = prepared.Mismatches;
                guess = prepared.Fits.Count > 0 && mismatches < UnknownDeckMismatches ? Pick(prepared.Fits, random) : null;
            }
            Determinization result = new Determinization { Mismatches = mismatches };
            Dictionary<int, int> deck;
            if (guess != null)
            {
                result.Deck = guess.Name;
                deck = guess.Counts;
            }
            else
            {
                result.Deck = null;
                prepared.BronzeRule = prepared.BronzeRule ?? CopyRule(known);
                deck = RandomDeck(opponentSeat.Faction, copy.Decks.DeckSize(opponent), known, prepared.BronzeRule.Value, random);
            }
            List<int> unseen = Expand(Excess(deck, known));
            DeckOrder.Shuffle(unseen, random);

            NView view = copy.View(observer);
            List<KeyValuePair<int, int>> plan = new List<KeyValuePair<int, int>>();
            List<GwCard> hidden = new List<GwCard>();
            List<GwCard> faceDown = new List<GwCard>();
            foreach (GwCard card in view.InLocation(opponent, Hidden))
            {
                if (prepared.Recalled.TryGetValue((ushort)card.Id, out int seen))
                {
                    plan.Add(new KeyValuePair<int, int>(card.Id, seen));
                }
                else if (!view.Visible(card))
                {
                    ELocation location = (ELocation)card.Location;
                    (location == ELocation.Hand || location == ELocation.Deck ? hidden : faceDown).Add(card);
                }
            }
            foreach (GwCard card in faceDown)
            {
                List<int> created = null;
                if (prepared.Created != null)
                {
                    prepared.Created.TryGetValue((ushort)card.Id, out created);
                }
                int template = FaceDownGuess.Template(unseen, s_IsAmbush, created, random);
                if (template == FaceDownGuess.Invent)
                {
                    template = RandomTemplate(opponentSeat.Faction, random, PoolKind.Ambush);
                    result.Invented++;
                }
                plan.Add(new KeyValuePair<int, int>(card.Id, template));
            }
            SplitMix64 style = OpponentStyle ? new SplitMix64(random.Next()) : null;
            int round = copy.Header.RoundIndex;
            foreach (GwCard card in hidden.Where(c => (ELocation)c.Location == ELocation.Hand).Concat(hidden.Where(c => (ELocation)c.Location != ELocation.Hand)))
            {
                int template;
                if (unseen.Count > 0)
                {
                    int index = (ELocation)card.Location == ELocation.Hand && (HandBias != 1 || AnswerBias != 1 || OpponentStyle)
                        ? Weighted(unseen, style != null ? style.NextDouble() : random.NextDouble(), round) : unseen.Count - 1;
                    template = unseen[index];
                    unseen.RemoveAt(index);
                }
                else
                {
                    template = RandomTemplate(opponentSeat.Faction, random, PoolKind.Bronze);
                    result.Invented++;
                }
                plan.Add(new KeyValuePair<int, int>(card.Id, template));
            }
            result.Hidden = hidden.Count + faceDown.Count + prepared.Recalled.Count;
            if (!KeepDeckState)
            {
                plan.AddRange(ReshuffleOwnDeck(view.InLocation(observer, ELocation.Deck), shown, random));
            }
            List<int> deckOrder = KeepDeckState ? ReorderOwnDeck(view, observer, shown, random) : null;
            // :odr (Belief.cs, after the own deck, before the final reseed): with a remembered card in the
            // opponent's deck, the deck is reordered as the own deck is, by the templates the plan gives.
            List<int> opponentOrder = ShuffleOpponentDeck && view.Zone(opponent, ELocation.Deck).Any(id => prepared.Recalled.ContainsKey((ushort)id))
                ? ReorderDeck(view, opponent, plan, shown, random) : null;
            // The opponent's starting list as the guess (ToBattleDeck), the
            // observer's own from the settings: P1 then P2.
            List<int> initial = new List<int>();
            foreach (EPlayerId seat in new[] { EPlayerId.P1, EPlayerId.P2 })
            {
                if (seat == observer)
                {
                    initial.Add((int)copy.Decks.Faction[seat.ToIndex()]);
                    initial.Add(copy.Decks.Leader[seat.ToIndex()]);
                    initial.Add(copy.Decks.Cards[seat.ToIndex()].Count);
                    initial.AddRange(copy.Decks.Cards[seat.ToIndex()]);
                }
                else
                {
                    List<int> cards = Expand(deck);
                    initial.Add((int)opponentSeat.Faction);
                    initial.Add(copy.Decks.Leader[seat.ToIndex()]);
                    initial.Add(cards.Count);
                    initial.AddRange(cards);
                }
            }
            int seed = random.Next();
            ushort[] planCards = plan.Select(entry => (ushort)entry.Key).ToArray();
            int[] planTemplates = plan.Select(entry => entry.Value).ToArray();
            ushort[] order = deckOrder?.Select(id => (ushort)id).ToArray() ?? new ushort[0];
            ushort[] opponentDeckOrder = opponentOrder?.Select(id => (ushort)id).ToArray() ?? new ushort[0];
            int[] decks = initial.ToArray();
            fixed (ushort* cardsPointer = planCards)
            fixed (int* templatesPointer = planTemplates)
            fixed (ushort* orderPointer = order)
            fixed (ushort* opponentPointer = opponentDeckOrder)
            fixed (int* decksPointer = decks)
            {
                GwDeterminize d = new GwDeterminize
                {
                    Observer = (int)observer,
                    ArmedFaceDown = ArmedFaceDown ? 1 : 0,
                    PlaceholderTemplate = Placeholder(),
                    PlanCards = cardsPointer,
                    PlanTemplates = templatesPointer,
                    PlanLen = planCards.Length,
                    DeckOrder = deckOrder == null ? null : orderPointer,
                    DeckOrderLen = order.Length,
                    Seed = seed,
                    InitialDecks = decksPointer,
                    InitialDecksLen = decks.Length,
                    OpponentDeckOrder = opponentOrder == null ? null : opponentPointer,
                    OpponentDeckOrderLen = opponentDeckOrder.Length,
                };
                result.Changed = copy.Determinize(&d);
            }
            result.DeckStatesLost = Lost(prepared.OwnStates, CardStates(copy, observer));
            return result;
        }

        private static List<KeyValuePair<int, int>> ReshuffleOwnDeck(List<GwCard> cards, Dictionary<ushort, int> shown, Random random)
        {
            List<int> templates = cards.Select(card => card.TemplateId).OrderBy(id => id).ToList();
            List<KeyValuePair<int, int>> plan = new List<KeyValuePair<int, int>>();
            List<GwCard> free = new List<GwCard>();
            foreach (GwCard card in cards)
            {
                if (shown.TryGetValue((ushort)card.Id, out int template) && templates.Remove(template))
                {
                    plan.Add(new KeyValuePair<int, int>(card.Id, template));
                }
                else
                {
                    free.Add(card);
                }
            }
            DeckOrder.Shuffle(templates, random);
            plan.AddRange(free.Select((card, i) => new KeyValuePair<int, int>(card.Id, templates[i])));
            return plan;
        }

        // ReorderOwnDeck's new Location.Cards order of the observer's deck,
        // every slot.
        private static List<int> ReorderOwnDeck(NView view, EPlayerId observer, Dictionary<ushort, int> shown, Random random)
        {
            return ReorderDeck(view, observer, null, shown, random);
        }

        // ReorderDeck of Belief.cs for a seat's deck: the cards not shown and settled are sorted by template (the
        // plan's where it names the card, as Transform has applied it) and id, shuffled, and put back in their places.
        private static List<int> ReorderDeck(NView view, EPlayerId seat, List<KeyValuePair<int, int>> plan, Dictionary<ushort, int> shown, Random random)
        {
            Dictionary<int, int> planned = plan == null ? null : plan.ToDictionary(entry => entry.Key, entry => entry.Value);
            Func<GwCard, int> template = card => planned != null && planned.TryGetValue(card.Id, out int value) ? value : card.TemplateId;
            List<int> deck = view.Zone(seat, ELocation.Deck);
            List<int> places = new List<int>();
            List<GwCard> free = new List<GwCard>();
            for (int i = 0; i < deck.Count; i++)
            {
                GwCard card = view.Card(deck[i]);
                if (!shown.ContainsKey((ushort)card.Id) && NView.Settled(card))
                {
                    places.Add(i);
                    free.Add(card);
                }
            }
            free.Sort((a, b) => template(a) != template(b) ? template(a).CompareTo(template(b)) : a.Id.CompareTo(b.Id));
            DeckOrder.Shuffle(free, random);
            List<int> order = new List<int>(deck);
            for (int k = 0; k < places.Count; k++)
            {
                order[places[k]] = free[k].Id;
            }
            return order;
        }

        // CopyRule from the native template table (HasNCopiesOfDefinitions).
        private static int CopyRule(Dictionary<int, int> known)
        {
            foreach (int template in known.Keys.OrderBy(id => id))
            {
                int rule = NativeTemplates.Of(template).NCopies;
                if (rule > 0 && known.All(entry => Template(entry.Key).Tier != ECardTier.Bronze || entry.Value <= rule))
                {
                    return rule;
                }
            }
            return 0;
        }
    }
}

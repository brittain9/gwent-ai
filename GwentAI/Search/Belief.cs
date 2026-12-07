using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using GwentCore;
using GwentGameplay;

namespace GwentAI.Search
{
    // What one seat may believe about the cards it cannot see, and the
    // determinization that turns a copy of the game into one world consistent
    // with that belief.
    //
    // The seat knows its own hand and deck contents (not the deck order), the
    // board, both graveyards, every card revealed so far, and the opponent's
    // leader. It also knows the meta: the decks people commonly play. The
    // opponent's deck is guessed as one of the meta decks for their leader
    // that best fits the cards seen so far; with none, as a random legal deck
    // of their faction built around the cards seen.
    //
    // Fairness rule: nothing here reads a hidden card's template, and the
    // game settings (which hold both real deck lists) are read for the
    // opponent's leader and the observer's own deck only. Abilities that
    // read a starting deck list see the guess (SearchPatches). RevealHand
    // and RevealDeckList (cheating references) are the exceptions.
    public partial class Belief
    {
        private readonly List<MetaDeck> m_Meta;
        // How much likelier a player keeps silvers (HandBias) and golds
        // (squared) in hand than bronzes; 1 is a uniform draw.
        public double HandBias = 1;
        // How much likelier a player keeps a gold or silver answer (card
        // role removal or weather, CardRoles) in hand than the hand bias
        // alone says: players hold Igni and Scorch for the round that
        // decides. 1: off. Reads only
        // the templates of the guessed deck's unseen rest.
        public double AnswerBias = 1;
        // The opponent's hidden hand holds golds and silvers as the recorded
        // games' players keep them, by round (OpponentStyle.HoldWeight, in place of
        // HandBias): the search's opponent model.
        public bool OpponentStyle;
        // With OpponentStyle, the self-play fitted hold weights in place of
        // the recorded games' (OpponentStyle.Select).
        public bool SelfPlayStyle;
        // The observer's own deck is reshuffled by moving its cards, which
        // keep their state (boosts, armour), instead of re-templating them
        // in place, which resets each card to its template's defaults: a
        // buffed deck card (Reaver Scout, Battering Ram) loses its buff in
        // every simulation. False: re-templates in place.
        public bool KeepDeckState;
        // The opponent's deck is drawn from a posterior over every meta deck
        // for their leader (none: every meta deck of their faction), each
        // weighted by its prior weight times MisfitWeight per seen card it
        // cannot hold, instead of from the best fits alone with a random
        // deck past UnknownDeckMismatches. False: the best fits alone.
        public bool PosteriorDecks;
        public const double MisfitWeight = 0.1;
        // The opponent drafted their deck (arena): no meta deck is guessed,
        // and the unseen cards are drawn in a drafted deck's shape
        // (ArenaRandomDeck) in place of RandomDeck's constructed one.
        public bool ArenaDeck;
        // With ArenaDeck: the unseen cards are drawn by a simulated draft
        // (ArenaDraftSampler: four offers a step, the scored picker's choice,
        // the seen cards kept) in place of a uniform fill, which fits a random
        // drafter only. False: the uniform fill.
        public bool ArenaDraftModel;
        // With ArenaDraftModel: the simulated drafter's softmax temperature in
        // rating points (ArenaDraftSampler, :adtT). 0: the scored picker's own
        // choice, as :adraft alone.
        public double ArenaDraftTemperature;
        // Pegasus: the opponent's deck order is a sample too. When the
        // opponent's deck holds a remembered card, after the transforms its
        // cards are reordered as the observer's own deck is (ReorderDeck), so
        // a card the engine put back at a random place (Ciri: Dash, Assire)
        // is not drawn at its real place in every world. False: the
        // opponent's deck cards keep their real places.
        public bool ShuffleOpponentDeck;
        // Created hidden cards are sampled from public creation history instead
        // of the guessed deck list. Known copies keep their observed template;
        // other created face-down cards use their creator's available ambush pool.
        // An unseen creator uses the combined pool.
        public bool CreatedFaceDown;
        // Optional smoothed creator-pick frequencies replace uniform sampling.
        // The opponent model selects the human or AI frequency table.
        public bool WeightedFaceDown;
        // Preserve an armed face-down card's Ambush token after template changes.
        // Transform clears tokens, and an ambush triggers only while armed.
        public bool ArmedFaceDown;
        // A drafted deck's tiers (ArenaDraft: 9.3 gold, 8.3 silver, 8.3
        // bronze on average), one copy of each card, any faction.
        private const int ArenaGolds = 9;
        private const int ArenaSilvers = 8;
        private static readonly System.Reflection.FieldInfo s_Blacklist = HarmonyLib.AccessTools.Field(typeof(RequestMulliganAction), "m_BlacklistedTemplates");
        private static readonly System.Reflection.FieldInfo s_CopiesCount = HarmonyLib.AccessTools.Field(typeof(HasNCopiesOfDefinitions), "Count");
        private static readonly Dictionary<int, int> s_CopyRules = new Dictionary<int, int>();
        private const int DeckGolds = 4;
        private const int DeckSilvers = 6;
        private const int BronzeCopies = 3;
        // Seen cards the best-fitting meta deck cannot hold before the
        // opponent's deck counts as unknown. One or two are tech swaps.
        private const int UnknownDeckMismatches = 3;
        // How much likelier a guessed card is to be from the faction than
        // neutral: real decks lean on their faction.
        private const int FactionWeight = 3;

        internal sealed class MetaDeck
        {
            public string Name;
            public string Faction;
            public int Leader;
            public double Weight;
            public Dictionary<int, int> Counts;
        }

        // The wire (WorkerMessage) rebuilds a belief from its public fields
        // alone; the decks it believes in travel as the message's Prior.
        [Newtonsoft.Json.JsonConstructor]
        public Belief(IEnumerable<DeckSpec> meta)
        {
            m_Meta = (meta ?? Enumerable.Empty<DeckSpec>()).Select(deck => new MetaDeck
            {
                Name = deck.Name,
                Faction = deck.Faction,
                Leader = deck.Leader.Id,
                Weight = deck.Weight,
                Counts = deck.Cards.GroupBy(card => card.Id).ToDictionary(group => group.Key, group => group.Sum(card => card.Count)),
            }).ToList();
        }

        // The cards from the opponent's deck the observer has seen, on
        // either side of the board (spies sit on the other side). A card's
        // origin is its instance id: the engine registers P1's leader and
        // deck, then P2's, before anything else, so each deck owns a range of
        // ids, and cards created during the game (Dagon's fog, Adda's cursed
        // units) come after both. Only the public deck sizes are read.
        public static Dictionary<int, int> KnownOpponentCards(GameController game, EPlayerId observer)
        {
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(observer);
            int first, last;
            DeckIds(game, opponent, out first, out last);
            Dictionary<int, int> known = new Dictionary<int, int>();
            const ELocation seen = ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege |
                                   ELocation.Graveyard | ELocation.Void;
            foreach (Card card in game.CardManager.BoardManager.GetCardsInLocation(EPlayerId.P1 | EPlayerId.P2, seen))
            {
                if (card.Id < first || card.Id > last || !card.IsVisibleTo(observer))
                {
                    continue;
                }
                CardTemplate template = card.Template;
                if (template.Availability != EAvailability.NonOwnable && template.Tier != ECardTier.Leader)
                {
                    known.TryGetValue(template.Id, out int count);
                    known[template.Id] = count + 1;
                }
            }
            return known;
        }

        // The opponent's deck cards the observer knows, by template: those it
        // sees now (KnownOpponentCards) and the hidden ones it saw before or
        // an open choice shows it (recalled, by card). What the belief fits
        // meta decks against.
        public static Dictionary<int, int> Known(GameController game, EPlayerId observer, IDictionary<ushort, int> remembered, Dictionary<ushort, int> shown,
                                                 out Dictionary<Card, int> recalled)
        {
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(observer);
            Dictionary<int, int> known = KnownOpponentCards(game, observer);
            recalled = new Dictionary<Card, int>();
            if (remembered != null || shown.Count > 0)
            {
                foreach (Card card in game.CardManager.BoardManager.GetCardsInLocation(opponent, ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege))
                {
                    if (!card.IsVisibleTo(observer) && (shown.TryGetValue(card.Id, out int seen) || (remembered != null && remembered.TryGetValue(card.Id, out seen))))
                    {
                        recalled[card] = seen;
                        known.TryGetValue(seen, out int count);
                        known[seen] = count + 1;
                    }
                }
            }
            return known;
        }

        // Recalls the opponent's hidden hand and face-down board cards by their
        // real templates, as Known does for those the observer remembers. Only
        // opponent deck cards (ownable, not the leader) join the known counts
        // the deck guess fits against; a card created in the game is recalled
        // but not counted, as the observer's own memory treats it.
        private static void RevealHand(GameController game, EPlayerId observer, Dictionary<int, int> known, Dictionary<Card, int> recalled)
        {
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(observer);
            DeckIds(game, opponent, out int first, out int last);
            foreach (Card card in game.CardManager.BoardManager.GetCardsInLocation(opponent, ELocation.Hand | ELocation.Melee | ELocation.Ranged | ELocation.Siege))
            {
                if (card.IsVisibleTo(observer) || recalled.ContainsKey(card))
                {
                    continue;
                }
                CardTemplate template = card.Template;
                recalled[card] = template.Id;
                if (card.Id >= first && card.Id <= last && template.Availability != EAvailability.NonOwnable && template.Tier != ECardTier.Leader)
                {
                    known.TryGetValue(template.Id, out int count);
                    known[template.Id] = count + 1;
                }
            }
        }

        // Reads the opponent's real deck list (the game settings' list, which
        // the deck-list abilities read through SearchPatches) and the real
        // templates of its hidden deck cards that are not recalled, sorted:
        // the true remaining list, which every determinization deals to
        // those cards in a fresh order. Read from the hidden cards
        // themselves, not as the list minus the known cards, so a card
        // transformed or created during the game counts as it is.
        private static void RevealDeckList(GameController game, EPlayerId observer, Preparation prepared)
        {
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(observer);
            BattleDeck list = game.GameInstance.Settings.GetPlayerSettings(opponent).Deck;
            prepared.TrueList = list.Cards.GroupBy(card => card.TemplateId).ToDictionary(group => group.Key, group => group.Count());
            prepared.TrueListName = list.Name;
            prepared.TrueRemaining = game.CardManager.BoardManager.GetCardsInLocation(opponent, ELocation.Deck)
                .Where(card => !card.IsVisibleTo(observer) && !prepared.Recalled.ContainsKey(card.Id))
                .Select(card => card.Template.Id).OrderBy(id => id).ToList();
        }

        // Adds the opponent's deck cards the observer sees now to what it
        // remembers, by instance id: a player remembers a card that went
        // back to its owner's hand or deck (Ciri: Dash, a revealed card).
        public static void Remember(GameController game, EPlayerId observer, IDictionary<ushort, int> seen)
        {
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(observer);
            DeckIds(game, opponent, out int first, out int last);
            const ELocation anywhere = ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege |
                                       ELocation.Graveyard | ELocation.Void;
            foreach (Card card in game.CardManager.BoardManager.GetCardsInLocation(EPlayerId.P1 | EPlayerId.P2, anywhere))
            {
                CardTemplate template = card.Template;
                if (card.IsVisibleTo(observer) && card.Id >= first && card.Id <= last && template.Availability != EAvailability.NonOwnable &&
                    template.Tier != ECardTier.Leader)
                {
                    seen[card.Id] = template.Id;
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

        // The hidden cards an open choice shows the observer, by instance id:
        // a pick from its own deck (Wild Hunt Navigator, a Shupe mode, a
        // tutor), or a revealed pick among the opponent's (Xarthisius).
        // The choice shows copies, but a pick resolves to the original
        // instance (RequestCardChoicesAction.OriginalChoices), so those
        // instances must keep the template shown, or a simulated "choose
        // Rider" plays whatever card the reshuffle put there. The engine's
        // own rule decides what is shown: the chooser's own cards, or any
        // card when the choice is revealed.
        public static Dictionary<ushort, int> Shown(GameController game, EPlayerId observer)
        {
            Dictionary<ushort, int> shown = new Dictionary<ushort, int>();
            foreach (ARequestAction request in game.RequestManager.Requests)
            {
                if (!(request is RequestCardChoicesAction choices) || choices.TargetPlayer != observer || choices.PlayerId != observer ||
                    choices.OriginalChoices.Count != choices.ValidChoices.Count)
                {
                    continue;
                }
                for (int i = 0; i < choices.OriginalChoices.Count; i++)
                {
                    Card original = game.CardManager.GetCard(choices.OriginalChoices[i]);
                    if (original != null && (original.GetPlayerId() == observer || choices.RevealChoices))
                    {
                        shown[original.Id] = choices.ValidChoices[i].Definition.TemplateId;
                    }
                }
            }
            return shown;
        }

        // The meta decks the opponent may be playing: those for their leader
        // with the fewest seen cards they cannot hold. Empty when no meta
        // deck has their leader.
        public List<string> Candidates(GameController game, EPlayerId observer, out int mismatches)
        {
            List<MetaDeck> best = BestFits(game, observer, KnownOpponentCards(game, observer), out mismatches);
            return best.Select(deck => deck.Name).ToList();
        }

        private List<MetaDeck> BestFits(GameController game, EPlayerId observer, Dictionary<int, int> known, out int mismatches)
        {
            int leader = OpponentLeader(game, observer);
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

        // The instance ids of a player's leader and deck: P1 holds 1 to
        // n1 + 1, P2 the next n2 + 1.
        private static void DeckIds(GameController game, EPlayerId player, out int first, out int last)
        {
            int p1 = DeckSize(game, EPlayerId.P1);
            first = player == EPlayerId.P1 ? 1 : p1 + 2;
            last = player == EPlayerId.P1 ? p1 + 1 : p1 + DeckSize(game, EPlayerId.P2) + 2;
        }

        // Both players see each deck's size.
        private static int DeckSize(GameController game, EPlayerId player)
        {
            return game.GameInstance.Settings.GetPlayerSettings(player).Deck.Cards.Count;
        }

        // A list drawn from the posterior (PosteriorDecks): the meta decks
        // for the opponent's leader, or, with none, those of its faction,
        // each weighted by how often it is met times MisfitWeight per known
        // card it cannot hold. Null with no candidate.
        private static MetaDeck PosteriorPick(Preparation prepared, Random random, out int mismatches)
        {
            mismatches = 0;
            List<MetaDeck> candidates = prepared.Candidates;
            if (candidates.Count == 0)
            {
                return null;
            }
            double pick = random.NextDouble() * prepared.WeightSum;
            for (int i = 0; i < candidates.Count; i++)
            {
                pick -= prepared.Weights[i];
                if (pick < 0)
                {
                    mismatches = prepared.Misses[i];
                    return candidates[i];
                }
            }
            mismatches = prepared.Misses[candidates.Count - 1];
            return candidates[candidates.Count - 1];
        }

        private static string Normalized(string faction)
        {
            return new string(faction.Where(char.IsLetter).ToArray()).ToLowerInvariant();
        }

        // A best-fitting list, by how often it is met.
        private static MetaDeck Pick(List<MetaDeck> fits, Random random)
        {
            double total = fits.Sum(deck => deck.Weight);
            double pick = random.NextDouble() * total;
            foreach (MetaDeck deck in fits)
            {
                pick -= deck.Weight;
                if (pick < 0)
                {
                    return deck;
                }
            }
            return fits[fits.Count - 1];
        }

        private static int OpponentLeader(GameController game, EPlayerId observer)
        {
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(observer);
            return game.GameInstance.Settings.GetPlayerSettings(opponent).Deck.Leader.TemplateId;
        }

        // Counts in a that b does not cover.
        private static Dictionary<int, int> Excess(Dictionary<int, int> a, Dictionary<int, int> b)
        {
            Dictionary<int, int> excess = new Dictionary<int, int>();
            foreach (KeyValuePair<int, int> entry in a)
            {
                b.TryGetValue(entry.Key, out int covered);
                if (entry.Value > covered)
                {
                    excess[entry.Key] = entry.Value - covered;
                }
            }
            return excess;
        }

        // Replaces everything the observer cannot see in a copy of the game
        // with a sample from the belief:
        // - the opponent's unseen hand, deck and face-down (ambush) cards
        //   become the unseen rest of a guessed deck, in random order;
        // - the observer's own deck is reshuffled, and with
        //   ShuffleOpponentDeck the opponent's deck is reordered;
        // - the random generator is re-seeded, since a copied generator
        //   would foretell draws and random effects.
        // Remembered (see Remember): hidden opponent cards the observer saw
        // before keep the template it saw.
        public Determinization Determinize(GameController copy, EPlayerId observer, Random random, IDictionary<ushort, int> remembered = null)
        {
            return Determinize(copy, observer, random, Prepare(copy, observer, remembered));
        }

        // What the observer's view of a game fixes for all the
        // determinizations of its copies, read once (Prepare): a search
        // copies one live game again and again, and a copy holds the live
        // game's state when it is determinized.
        public sealed class Preparation
        {
            internal Dictionary<ushort, int> Shown;
            internal Dictionary<int, int> Known;
            // The hidden opponent cards the observer remembers or is shown
            // (Known's recalled), by instance id.
            internal Dictionary<ushort, int> Recalled;
            // The best-fitting meta decks (empty past UnknownDeckMismatches)
            // and the seen cards they cannot hold; or, with PosteriorDecks,
            // the candidates, their weights and the weights' sum.
            internal List<MetaDeck> Fits;
            internal int Mismatches;
            internal List<MetaDeck> Candidates;
            internal int[] Misses;
            internal double[] Weights;
            internal double WeightSum;
            // The observer's own deck cards' states, sorted (CardStates).
            internal CardState[] OwnStates;
            // CopyRule, when a determinization first needs it.
            internal int? BronzeRule;
            // ArenaDraftModel: the seed of this decision's pool of sampled
            // decks (null: each determinization samples its own), and the
            // pool, built when a determinization first needs it.
            internal int? PoolSeed;
            internal List<Dictionary<int, int>> DraftPool;
            // RevealDeckList (SearchSettings.ListOracle, a cheating
            // reference): the opponent's real deck list as the game settings
            // hold it (what the deck-list abilities read), its name, and the
            // real templates of the opponent's hidden deck cards, sorted (the
            // true remaining list). Null for a belief that samples the list.
            internal Dictionary<int, int> TrueList;
            internal string TrueListName;
            internal List<int> TrueRemaining;
            // CreatedFaceDown: the opponent's created face-down cards the
            // observer does not remember or name, by instance id, with the
            // ambushes their creators can create (FaceDownGuess.Created); the
            // named ones are in Recalled. Null with the flag off.
            internal Dictionary<ushort, List<int>> Created;

            // The fair observations a different sampler can use to build a world.
            // These sequences never include the hand or deck oracle inputs.
            public IEnumerable<KeyValuePair<int, int>> KnownDeckCards => Known;
            public IEnumerable<KeyValuePair<ushort, int>> RecalledCards => Recalled;
            public IEnumerable<KeyValuePair<ushort, List<int>>> CreatedCards => Created;
        }

        // The sampled decks one tree keeps for a decision (ArenaDraftModel).
        public const int DraftPoolSize = 64;

        // revealHand (SearchSettings.HandOracle, a cheating reference): the
        // opponent's hidden hand and face-down cards count as recalled with
        // their real templates, so every determinization keeps them and fits
        // the guessed deck around them. The deck is still a sample.
        // revealDeckList (SearchSettings.ListOracle, a cheating reference):
        // the hand as above, and the opponent's deck list is the real one:
        // every determinization gives the hidden deck cards the true
        // remaining list's templates in a fresh order (RevealDeckList), and
        // the deck-list abilities read the real list. The deck order and the
        // random generator stay sampled as in the fair search.
        public Preparation Prepare(GameController game, EPlayerId observer, IDictionary<ushort, int> remembered, bool revealHand = false, int? poolSeed = null,
                                   bool revealDeckList = false)
        {
            Preparation prepared = new Preparation { Shown = Shown(game, observer), PoolSeed = poolSeed };
            prepared.Known = Known(game, observer, remembered, prepared.Shown, out Dictionary<Card, int> recalled);
            if (revealHand || revealDeckList)
            {
                RevealHand(game, observer, prepared.Known, recalled);
            }
            List<FaceDownGuess.Trace> history = CreatedFaceDown ? CreationHistory(game, observer, recalled, remembered) : null;
            if (CreatedFaceDown)
            {
                // After Known: a named card is recalled but not counted, as RevealHand treats a created card.
                NameCreated(game, observer, history, recalled);
            }
            prepared.Recalled = recalled.ToDictionary(entry => entry.Key.Id, entry => entry.Value);
            if (revealDeckList)
            {
                RevealDeckList(game, observer, prepared);
            }
            if (CreatedFaceDown)
            {
                prepared.Created = CreatedCards(game, observer, history, prepared.Recalled,
                                                creator => FaceDownGuess.Pool(creator, CreatedAmbushes(creator), WeightedFaceDown, SelfPlayStyle));
            }
            if (PosteriorDecks)
            {
                int leader = OpponentLeader(game, observer);
                prepared.Candidates = m_Meta.Where(deck => deck.Leader == leader).ToList();
                if (prepared.Candidates.Count == 0)
                {
                    string faction = Normalized(game.PlayerManager.GetPlayer(game.PlayerManager.GetOpponentPlayerId(observer)).FactionId.ToString());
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
            prepared.OwnStates = CardStates(game.CardManager.BoardManager.GetLocation(observer, ELocation.Deck).Cards);
            return prepared;
        }

        public Determinization Determinize(GameController copy, EPlayerId observer, Random random, Preparation prepared)
        {
            BoardManager board = copy.CardManager.BoardManager;
            EPlayerId opponent = copy.PlayerManager.GetOpponentPlayerId(observer);
            Dictionary<ushort, int> shown = prepared.Shown;
            Dictionary<int, int> known = prepared.Known;
            MetaDeck guess;
            int mismatches;
            if (prepared.TrueRemaining != null)
            {
                // The list oracle: no guess, the real list.
                mismatches = 0;
                guess = null;
            }
            else if (ArenaDeck)
            {
                mismatches = prepared.Mismatches;
                guess = null;
            }
            else if (PosteriorDecks)
            {
                guess = PosteriorPick(prepared, random, out mismatches);
            }
            else
            {
                mismatches = prepared.Mismatches;
                // Past UnknownDeckMismatches: not a deck the observer knows,
                // a variant or a home brew.
                guess = prepared.Fits.Count > 0 && mismatches < UnknownDeckMismatches ? Pick(prepared.Fits, random) : null;
            }
            Determinization result = new Determinization { Mismatches = mismatches };
            Dictionary<int, int> deck;
            if (guess != null)
            {
                result.Deck = guess.Name;
                deck = guess.Counts;
            }
            else if (prepared.TrueRemaining != null)
            {
                result.Deck = prepared.TrueListName;
                deck = prepared.TrueList;
            }
            else
            {
                result.Deck = null;
                if (ArenaDeck)
                {
                    deck = ArenaDraftModel ? DraftDeck(prepared, known, ArenaDraftTemperature, random) : ArenaRandomDeck(DeckSize(copy, opponent), known, random);
                }
                else
                {
                    prepared.BronzeRule = prepared.BronzeRule ?? CopyRule(copy, known);
                    deck = RandomDeck(copy.PlayerManager.GetPlayer(opponent).FactionId, DeckSize(copy, opponent), known, prepared.BronzeRule.Value, random);
                }
            }
            // The hidden cards' templates: the guessed list's unseen rest, or
            // with the list oracle the true remaining list, in a fresh order
            // either way.
            List<int> unseen = prepared.TrueRemaining != null ? new List<int>(prepared.TrueRemaining) : Expand(Excess(deck, known));
            DeckOrder.Shuffle(unseen, random);

            List<KeyValuePair<Card, int>> plan = new List<KeyValuePair<Card, int>>();
            List<Card> hidden = new List<Card>();
            List<Card> faceDown = new List<Card>();
            foreach (Card card in board.GetCardsInLocation(opponent, ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege))
            {
                if (prepared.Recalled.TryGetValue(card.Id, out int seen))
                {
                    plan.Add(new KeyValuePair<Card, int>(card, seen));
                }
                else if (!card.IsVisibleTo(observer))
                {
                    (card.Position.Location == ELocation.Hand || card.Position.Location == ELocation.Deck ? hidden : faceDown).Add(card);
                }
            }
            // Face-down cards are ambushes, so their guesses come from the
            // ambush cards left unseen first; with CreatedFaceDown, a created
            // card's from its creator's ambushes (FaceDownGuess).
            foreach (Card card in faceDown)
            {
                List<int> created = null;
                if (prepared.Created != null)
                {
                    prepared.Created.TryGetValue(card.Id, out created);
                }
                int template = FaceDownGuess.Template(unseen, s_IsAmbush, created, random);
                if (template == FaceDownGuess.Invent)
                {
                    template = RandomTemplate(copy.PlayerManager.GetPlayer(opponent).FactionId, random, PoolKind.Ambush);
                    result.Invented++;
                }
                plan.Add(new KeyValuePair<Card, int>(card, template));
            }
            // The hand first: with a hand bias, players' hands hold their
            // golds and silvers more often than a uniform draw would. The
            // opponent style draws its weighted picks from its own generator
            // (SplitMix64), so its fitted weights are realized.
            SplitMix64 style = OpponentStyle ? new SplitMix64(random.Next()) : null;
            foreach (Card card in hidden.Where(c => c.Position.Location == ELocation.Hand).Concat(hidden.Where(c => c.Position.Location != ELocation.Hand)))
            {
                int template;
                if (unseen.Count > 0)
                {
                    int index = card.Position.Location == ELocation.Hand && (HandBias != 1 || AnswerBias != 1 || OpponentStyle)
                        ? Weighted(unseen, style != null ? style.NextDouble() : random.NextDouble(), copy.RoundManager.CurrentRoundIndex) : unseen.Count - 1;
                    template = unseen[index];
                    unseen.RemoveAt(index);
                }
                else
                {
                    // More hidden cards than the guess leaves: effects added
                    // cards to the opponent's hand or deck.
                    template = RandomTemplate(copy.PlayerManager.GetPlayer(opponent).FactionId, random, PoolKind.Bronze);
                    result.Invented++;
                }
                plan.Add(new KeyValuePair<Card, int>(card, template));
            }
            result.Hidden = hidden.Count + faceDown.Count + prepared.Recalled.Count;
            Location ownDeck = board.GetLocation(observer, ELocation.Deck);
            if (!KeepDeckState)
            {
                plan.AddRange(ReshuffleOwnDeck(board.GetCardsInLocation(observer, ELocation.Deck), shown, random));
            }
            result.Changed = Transform(copy, plan, ArmedFaceDown);
            if (KeepDeckState)
            {
                ReorderDeck(ownDeck, shown, random);
            }
            // Without a remembered card in it, each place of the opponent's
            // deck already holds a sampled template, and a reorder would
            // change the random stream alone.
            Location opponentDeck = board.GetLocation(opponent, ELocation.Deck);
            if (ShuffleOpponentDeck && opponentDeck.Cards.Any(card => prepared.Recalled.ContainsKey(card.Id)))
            {
                ReorderDeck(opponentDeck, shown, random);
            }
            result.DeckStatesLost = Lost(prepared.OwnStates, CardStates(ownDeck.Cards));
            // The templates the opponent mulliganed away in an open mulligan
            // are theirs to know.
            foreach (ARequestAction request in copy.RequestManager.Requests)
            {
                if (request is RequestMulliganAction mulligan && request.PlayerId == opponent)
                {
                    ((HashSet<int>)s_Blacklist.GetValue(mulligan)).Clear();
                }
            }
            SyncDeckState(copy, observer);
            SyncDeckState(copy, opponent);
            BattleDeck[] initial = new BattleDeck[2];
            initial[observer.ToIndex()] = copy.GameInstance.Settings.GetPlayerSettings(observer).Deck;
            initial[opponent.ToIndex()] = ToBattleDeck(deck, copy.PlayerManager.GetPlayer(opponent).FactionId,
                                                       OpponentLeader(copy, observer), result.Deck);
            SearchPatches.OverrideInitialDecks(copy, initial);
            copy.RandomGenerator.Copy(new MersenneTwisterRandom(random.Next()));
            return result;
        }

        // The player's current deck list, which some abilities read, made to
        // match the deck's cards after transforms.
        public static void SyncDeckState(GameController copy, EPlayerId id)
        {
            BattleDeck state = copy.PlayerManager.GetPlayer(id).CurrentDeckState;
            if (state == null)
            {
                return;
            }
            state.Cards.Clear();
            foreach (Card card in copy.CardManager.BoardManager.GetCardsInLocation(id, ELocation.Deck))
            {
                state.Cards.Add(card.Definition);
            }
        }

        private static BattleDeck ToBattleDeck(Dictionary<int, int> counts, EFactionId faction, int leader, string name)
        {
            List<CardDefinition> cards = Expand(counts).Select(id => new CardDefinition(id, isPremium: false)).ToList();
            return new BattleDeck(faction, new CardDefinition(leader, isPremium: false), cards, name);
        }

        // Gives each card its planned template, in two passes. The engine
        // keeps passive triggers in registration order, and a transform moves
        // the card's triggers to the end, but a transform to the template a
        // card already has does nothing. Done in one pass, the trigger order
        // (and so the order passive abilities fire in) would depend on which
        // hidden cards already held their sampled template: on the real
        // cards. Every planned card first becomes a template without passive
        // triggers, then its sample, so the order depends on the plan alone.
        //
        // A transform is bookkeeping here, not a game event, but the engine
        // reacts to it: a card in hand or deck whose power drops to 0 (a unit
        // turned into a special) is queued for banishing. Every action the
        // transforms queue is dropped.
        //
        // A transform resets every token, and the engine adds a template's
        // Ambush token only when the card enters the board. armFaceDown
        // (ArmedFaceDown): a card that held the Ambush token (an armed
        // face-down card) gets the tokens the engine gives an ambush on the
        // board back from its new template, so the sample's ambush can flip,
        // and a face-down card its Lock, so a locked one cannot act.
        public static void ApplyWorldTemplates(GameController copy, List<KeyValuePair<Card, int>> plan)
        {
            Transform(copy, plan, armFaceDown: true, countChanges: false);
        }

        private static int Transform(GameController copy, List<KeyValuePair<Card, int>> plan, bool armFaceDown, bool countChanges = true)
        {
            List<AAction> queued = copy.ActionManager.Actions;
            HashSet<AAction> before = new HashSet<AAction>(queued);
            int instances = copy.AbilityManager.ActiveInstances.Count;
            int changed = 0;
            List<KeyValuePair<Card, int>> armed = armFaceDown
                ? plan.Where(entry => countChanges || entry.Key.Position.IsActive)
                    .Select(entry => new KeyValuePair<Card, int>(entry.Key, (int)entry.Key.Data.Tokens.Tokens)).ToList()
                : null;
            int placeholderId = Placeholder();
            CardDefinition placeholder = new CardDefinition(placeholderId, isPremium: false);
            if (!countChanges && s_AlternatePlaceholder == 0)
            {
                throw new InvalidOperationException("strict determinization requires a second trigger-free template");
            }
            CardDefinition alternate = countChanges ? default(CardDefinition) : new CardDefinition(s_AlternatePlaceholder, isPremium: false);
            foreach (KeyValuePair<Card, int> entry in plan)
            {
                if (countChanges && entry.Key.Definition.TemplateId != entry.Value)
                {
                    changed++;
                }
                // A strict sampled card must reset even if its real template
                // and sampled template both match the default placeholder.
                entry.Key.Transform(!countChanges && entry.Value == placeholderId ? alternate : placeholder, EResetMode.All);
            }
            foreach (KeyValuePair<Card, int> entry in plan)
            {
                entry.Key.Transform(new CardDefinition(entry.Value, isPremium: false), EResetMode.All);
            }
            if (armed != null)
            {
                foreach (KeyValuePair<Card, int> card in armed)
                {
                    // A face-down card's Lock (FaceDownGuess.Relock), then CardData.OnCardMoved's tokens for a card
                    // entering the board (FaceDownGuess.Rearm). The Lock goes first: adding a Lock strips Ambush
                    // (CardTokens.HandleLockAdded).
                    card.Key.Data.Tokens.Add((ECardToken)FaceDownGuess.Relock(card.Value, card.Key.Position.IsActive));
                    card.Key.Data.Tokens.Add((ECardToken)FaceDownGuess.Rearm(card.Value, (int)card.Key.Template.Tokens));
                }
            }
            queued.RemoveAll(action => !before.Contains(action));
            if (copy.AbilityManager.ActiveInstances.Count != instances)
            {
                throw new InvalidOperationException("Determinization started an ability");
            }
            return changed;
        }

        private static int s_Placeholder;
        private static int s_AlternatePlaceholder;

        // Two collectible bronzes without passive triggers. The original
        // belief still uses the lowest one as its placeholder.
        private static int Placeholder()
        {
            if (s_Placeholder == 0)
            {
                int[] placeholders = GameSharedData.Instance.SharedRuntimeTemplates.Values
                    .Where(runtime => runtime.Template.Availability == EAvailability.BaseSet && runtime.Template.Tier == ECardTier.Bronze &&
                                      (runtime.Ability == null || runtime.Ability.PassiveTriggers.Count == 0))
                    .Select(runtime => runtime.Template.Id).Distinct().OrderBy(id => id).Take(2).ToArray();
                s_AlternatePlaceholder = placeholders.Skip(1).FirstOrDefault();
                s_Placeholder = placeholders[0];
            }
            return s_Placeholder;
        }

        // The deck's contents are known, its order is not: the templates are
        // sorted before the shuffle, so the result depends on the seed and
        // the contents alone, never on the real order.
        // Shown: deck cards an open choice shows (see Shown) keep the
        // template shown; the rest are shuffled among the other positions.
        private static List<KeyValuePair<Card, int>> ReshuffleOwnDeck(List<Card> cards, Dictionary<ushort, int> shown, Random random)
        {
            List<int> templates = cards.Select(card => card.Definition.TemplateId).OrderBy(id => id).ToList();
            List<KeyValuePair<Card, int>> plan = new List<KeyValuePair<Card, int>>();
            List<Card> free = new List<Card>();
            foreach (Card card in cards)
            {
                if (shown.TryGetValue(card.Id, out int template) && templates.Remove(template))
                {
                    plan.Add(new KeyValuePair<Card, int>(card, template));
                }
                else
                {
                    free.Add(card);
                }
            }
            DeckOrder.Shuffle(templates, random);
            plan.AddRange(free.Select((card, i) => new KeyValuePair<Card, int>(card, templates[i])));
            return plan;
        }

        // The deck's order is unknown, its cards are not: each card keeps
        // its state and moves (DeckOrder). Cards an open choice shows (see
        // Shown) and cards in motion keep their place; the rest are sorted by
        // template and id, so the result never depends on the real order. A
        // draw takes the deck's first cards.
        public static void ReorderDeck(Location deck, Dictionary<ushort, int> shown, Random random)
        {
            // A card on its way out (in the execution stack, or dying) is
            // tracked by its place: it stays, as the engine's own queries
            // leave it out (Location.GetCards).
            DeckOrder.Reorder(deck.Cards, card => shown.ContainsKey(card.Id) || card.IsInExecutionStack || card.IsWaitingToDie,
                              (a, b) => a.Definition.TemplateId != b.Definition.TemplateId ? a.Definition.TemplateId.CompareTo(b.Definition.TemplateId)
                                  : a.Id.CompareTo(b.Id), random);
            for (int i = 0; i < deck.Cards.Count; i++)
            {
                deck.Cards[i].Position = new CardPosition(deck.PlayerId, ELocation.Deck, i);
            }
        }

        // A card's template, power and armour.
        internal struct CardState : IComparable<CardState>
        {
            public int Template;
            public int Power;
            public int Armor;

            public int CompareTo(CardState other)
            {
                return Template != other.Template ? Template.CompareTo(other.Template)
                    : Power != other.Power ? Power.CompareTo(other.Power) : Armor.CompareTo(other.Armor);
            }
        }

        // The cards' states, sorted.
        private static CardState[] CardStates(List<Card> cards)
        {
            CardState[] states = new CardState[cards.Count];
            for (int i = 0; i < states.Length; i++)
            {
                states[i] = new CardState { Template = cards[i].Definition.TemplateId, Power = cards[i].Power, Armor = cards[i].Armor };
            }
            Array.Sort(states);
            return states;
        }

        // States in before that after no longer holds (as multisets).
        private static int Lost(CardState[] before, CardState[] after)
        {
            int kept = 0;
            for (int i = 0, j = 0; i < before.Length && j < after.Length;)
            {
                int order = before[i].CompareTo(after[j]);
                kept += order == 0 ? 1 : 0;
                i += order <= 0 ? 1 : 0;
                j += order >= 0 ? 1 : 0;
            }
            return before.Length - kept;
        }

        // A hidden hand card's guess: a gold HandBias squared times, a silver
        // HandBias times as likely as a bronze (with OpponentStyle, the
        // fitted weights of the round); a gold or silver answer AnswerBias
        // times more.
        // Uniform: a draw in [0, 1).
        private int Weighted(List<int> templates, double uniform, int round)
        {
            double[] weights = templates.Select(id => TierWeight(Template(id).Tier, round) * AnswerWeight(id)).ToArray();
            double pick = uniform * weights.Sum();
            for (int i = 0; i < weights.Length; i++)
            {
                pick -= weights[i];
                if (pick < 0)
                {
                    return i;
                }
            }
            return templates.Count - 1;
        }

        private double AnswerWeight(int id)
        {
            if (AnswerBias == 1)
            {
                return 1;
            }
            ECardTier tier = Template(id).Tier;
            bool premium = tier == ECardTier.Gold || tier == ECardTier.Silver;
            return premium && (CardRoles.Has(id, "removal") || CardRoles.Has(id, "weather")) ? AnswerBias : 1;
        }

        private double TierWeight(ECardTier tier, int round)
        {
            return tier == ECardTier.Gold ? HandBias * HandBias : tier == ECardTier.Silver ? HandBias : 1;
        }

        // A deck with the same faction, leader and size but random collectible
        // contents: what a seat may know of the opponent's list, and nothing
        // more (the fairness test's stand-in for the real list).
        public static BattleDeck Scramble(BattleDeck deck, Random random)
        {
            List<CardTemplate> pool = Pool(deck.FactionId, PoolKind.All);
            List<CardDefinition> cards = deck.Cards.Select(_ => new CardDefinition(pool[random.Next(pool.Count)].Id, isPremium: false)).ToList();
            return new BattleDeck(deck.FactionId, deck.Leader, cards, deck.Name);
        }

        private static List<int> Expand(Dictionary<int, int> counts)
        {
            // Sorted, so the sample depends on the seed alone and not on
            // dictionary order.
            List<int> list = new List<int>();
            foreach (KeyValuePair<int, int> entry in counts.OrderBy(entry => entry.Key))
            {
                for (int i = 0; i < entry.Value; i++)
                {
                    list.Add(entry.Key);
                }
            }
            return list;
        }

        private static CardTemplate Template(int id)
        {
            return GameSharedData.Instance.GetSharedRuntimeTemplate(id).Template;
        }

        private static readonly Predicate<int> s_IsAmbush = id => Template(id).IsAmbush;

        // CreatedFaceDown: the game's history as the created-card rules read
        // it (FaceDownGuess.Trace), as both clients see it: the spawns
        // (CardSpawnedHistoryEntry), the plays and moves that show where a card
        // went, and the targetings (CardTargetingHistoryEntry) that show what a
        // creator copied. The template of a spawner or a target is read when
        // the observer sees it now, or from what it remembers of it (recalled
        // and remembered); a spawned card's template only while the observer
        // sees it.
        private static List<FaceDownGuess.Trace> CreationHistory(GameController game, EPlayerId observer, Dictionary<Card, int> recalled, IDictionary<ushort, int> remembered)
        {
            Dictionary<ushort, int> memory = remembered == null ? new Dictionary<ushort, int>() : new Dictionary<ushort, int>(remembered);
            foreach (KeyValuePair<Card, int> entry in recalled)
            {
                memory[entry.Key.Id] = entry.Value;
            }
            Func<Card, int> seen = card => FaceDownGuess.SeenTemplate(card != null, card != null && card.IsVisibleTo(observer), () => card.Template.Id,
                                                                      card == null ? (ushort)0 : card.Id, memory);
            List<FaceDownGuess.Trace> history = new List<FaceDownGuess.Trace>();
            foreach (AHistoryEntry entry in game.BattleHistory.Entries)
            {
                if (entry is CardSpawnedHistoryEntry spawn && spawn.Spawned != null)
                {
                    history.Add(new FaceDownGuess.Trace
                    {
                        Step = FaceDownGuess.Step.Spawn, Card = spawn.Spawned.Id, Spawner = spawn.Spawner == null ? (ushort)0 : spawn.Spawner.Id,
                        Creator = seen(spawn.Spawner), Template = spawn.Spawned.IsVisibleTo(observer) ? spawn.Spawned.Template.Id : 0,
                        FromHidden = InHandOrDeck(spawn.Position),
                    });
                }
                else if (entry is CardPlayedHistoryEntry played && played.OriginalCard != null)
                {
                    history.Add(new FaceDownGuess.Trace
                    {
                        Step = FaceDownGuess.Step.Play, Card = played.OriginalCard.Id, FromHidden = InHandOrDeck(played.From), ToHidden = InHandOrDeck(played.To),
                    });
                }
                else if (entry is CardMovedHistoryEntry moved && moved.Card != null)
                {
                    history.Add(new FaceDownGuess.Trace
                    {
                        Step = FaceDownGuess.Step.Move, Card = moved.Card.Id, FromHidden = InHandOrDeck(moved.From), ToHidden = InHandOrDeck(moved.To),
                    });
                }
                else if (entry is CardTargetingHistoryEntry targeting && targeting.Source != null)
                {
                    history.Add(new FaceDownGuess.Trace
                    {
                        Step = FaceDownGuess.Step.Target, Card = targeting.Source.Id,
                        Template = targeting.Targets != null && targeting.Targets.Count == 1 ? seen(targeting.Targets[0]) : 0,
                    });
                }
            }
            return history;
        }

        // The opponent's hidden hand, deck and face-down cards the observer
        // does not remember.
        private static List<Card> HiddenOpponentCards(GameController game, EPlayerId observer, ELocation locations, Func<Card, bool> recalled)
        {
            EPlayerId opponent = game.PlayerManager.GetOpponentPlayerId(observer);
            return game.CardManager.BoardManager.GetCardsInLocation(opponent, locations).Where(card => !card.IsVisibleTo(observer) && !recalled(card)).ToList();
        }

        // CreatedFaceDown: the opponent's hidden created cards whose template
        // public information fixes (FaceDownGuess.Named) join recalled, so
        // every determinization keeps them and none takes a card of the
        // guessed list.
        private static void NameCreated(GameController game, EPlayerId observer, List<FaceDownGuess.Trace> history, Dictionary<Card, int> recalled)
        {
            List<Card> hidden = HiddenOpponentCards(game, observer, ELocation.Hand | ELocation.Deck | ELocation.Melee | ELocation.Ranged | ELocation.Siege,
                                                    recalled.ContainsKey);
            Dictionary<ushort, int> named = FaceDownGuess.Named(history, new HashSet<ushort>(hidden.Select(card => card.Id)), SpawnSourceOf);
            foreach (Card card in hidden)
            {
                if (named.TryGetValue(card.Id, out int template))
                {
                    recalled[card] = template;
                }
            }
        }

        // CreatedFaceDown: the opponent's face-down cards that a pool creator
        // made and the observer does not remember or name, with the ambushes
        // their creators can create (FaceDownGuess.Created). The created card's
        // own template is never read. ambushesOf gives a creator's pool
        // (FaceDownGuess.Pool): the card data's ambushes, or with
        // WeightedFaceDown repeated by pick count.
        private static Dictionary<ushort, List<int>> CreatedCards(GameController game, EPlayerId observer, List<FaceDownGuess.Trace> history, Dictionary<ushort, int> recalled,
                                                                  Func<int, List<int>> ambushesOf)
        {
            HashSet<ushort> faceDown = new HashSet<ushort>(HiddenOpponentCards(game, observer, ELocation.Melee | ELocation.Ranged | ELocation.Siege,
                                                                               card => recalled.ContainsKey(card.Id)).Select(card => card.Id));
            return faceDown.Count == 0 ? new Dictionary<ushort, List<int>>() : FaceDownGuess.Created(history, faceDown, ambushesOf);
        }

        private static bool InHandOrDeck(CardPosition position) => (position.Location & (ELocation.Hand | ELocation.Deck)) != 0;

        // The ambushes a card's ability can create from a pool its card data
        // fixes, in id order: every global pool node of its graph
        // (GetCardsDefinitionsNode, as Isengrim: Outlaw's silver elves),
        // filtered as the engine filters it (CardDefinitionHelper), with an
        // input the graph connects to another node read as no filter, so the
        // list holds every ambush the node can give. Empty for a card whose
        // created card is a copy of a deck or board card (Dwarven Agitator,
        // Avallac'h: The Sage): the card data does not fix it. 0, a creator
        // the observer never saw: the ambushes every creator can create. Built
        // once per card, from the shared templates; callers must not change
        // the list.
        private static readonly Dictionary<int, List<int>> s_CreatedAmbushes = new Dictionary<int, List<int>>();

        internal static List<int> CreatedAmbushes(int creator)
        {
            lock (s_CreatedAmbushes)
            {
                if (!s_CreatedAmbushes.TryGetValue(creator, out List<int> ambushes))
                {
                    SortedDictionary<int, bool> found = new SortedDictionary<int, bool>();
                    CardAbility ability = creator == 0 ? null : GameSharedData.Instance.GetSharedRuntimeTemplate(creator)?.Ability;
                    if (creator == 0)
                    {
                        foreach (int template in GameSharedData.Instance.SharedRuntimeTemplates.Keys.Where(id => id != 0).ToList())
                        {
                            foreach (int ambush in CreatedAmbushes(template))
                            {
                                found[ambush] = true;
                            }
                        }
                    }
                    if (ability != null)
                    {
                        foreach (GetCardsDefinitionsNode node in ability.Nodes.OfType<GetCardsDefinitionsNode>())
                        {
                            foreach (CardDefinition definition in PoolOf(node))
                            {
                                if (Template(definition.TemplateId).IsAmbush)
                                {
                                    found[definition.TemplateId] = true;
                                }
                            }
                        }
                    }
                    ambushes = s_CreatedAmbushes[creator] = found.Keys.ToList();
                }
                return ambushes;
            }
        }

        // A pool node's cards with its fixed inputs (a connected input: no
        // filter). Kind, availability and the category comparison take no
        // connection in the engine.
        private static List<CardDefinition> PoolOf(GetCardsDefinitionsNode node)
        {
            List<CardDefinition> pool = new List<CardDefinition>();
            CardDefinitionHelper.FilterDefinitions(GameSharedData.Instance.SharedRuntimeTemplates.Values, pool,
                                                   node.Availability.Value, node.Kind.Value,
                                                   node.Faction.HasSource ? (EFactionId)0 : node.Faction.Value,
                                                   node.Tier.HasSource ? (ECardTier)0 : node.Tier.Value,
                                                   node.Type.HasSource ? (ECardType)0 : node.Type.Value,
                                                   node.Tokens.HasSource ? (ECardToken)0 : node.Tokens.Value,
                                                   node.PlayerSide.HasSource ? ELocation.Invalid : node.PlayerSide.Value,
                                                   node.OpponentSide.HasSource ? ELocation.Invalid : node.OpponentSide.Value,
                                                   node.Category.HasSource ? null : node.Category.Value,
                                                   node.CategoryCompare.Value, premium: false,
                                                   node.Definitions.HasSource ? null : node.Definitions.Value);
            return pool;
        }

        // How a card's ability fixes the template of the cards it spawns
        // (FaceDownGuess.SpawnKind), read from its graph: every spawn node
        // (SpawnCardNode) must read one definition. Fixed: a definition with no
        // source, or a variable the graph never sets (GetVarNode, no
        // SetVarNode). TargetCopy: the definition of the first card a target
        // request selected (GetCardDefinitionNode of CardListGetElementNode of
        // RequestCardTargetsNode.SelectedTargets). Shared: two or more spawn
        // nodes read it. Built once per card; the host self-test face-down
        // checks every card it names against the real card.
        private static readonly Dictionary<int, FaceDownGuess.SpawnSource> s_SpawnSources = new Dictionary<int, FaceDownGuess.SpawnSource>();

        internal static FaceDownGuess.SpawnSource SpawnSourceOf(int creator)
        {
            lock (s_SpawnSources)
            {
                if (!s_SpawnSources.TryGetValue(creator, out FaceDownGuess.SpawnSource source))
                {
                    source = s_SpawnSources[creator] = ReadSpawnSource(GameSharedData.Instance.GetSharedRuntimeTemplate(creator)?.Ability);
                }
                return source;
            }
        }

        private static FaceDownGuess.SpawnSource ReadSpawnSource(CardAbility ability)
        {
            FaceDownGuess.SpawnSource none = new FaceDownGuess.SpawnSource { Kind = FaceDownGuess.SpawnKind.None };
            List<SpawnCardNode> spawns = ability == null ? new List<SpawnCardNode>() : ability.Nodes.OfType<SpawnCardNode>().ToList();
            if (spawns.Count == 0)
            {
                return none;
            }
            object definition = spawns[0].Definition.ValueSource;
            if (spawns.Any(spawn => !ReferenceEquals(spawn.Definition.ValueSource, definition)))
            {
                return none;
            }
            int fixedTemplate = 0;
            if (definition == null)
            {
                List<int> templates = spawns.Select(spawn => spawn.Definition.Value.TemplateId).Distinct().ToList();
                fixedTemplate = templates.Count == 1 ? templates[0] : 0;
            }
            else
            {
                GetVarNode variable = ability.Nodes.OfType<GetVarNode>().FirstOrDefault(node => ReferenceEquals(node.Out, definition));
                if (variable != null && ability.GetVariable(variable.VarId) is CardDefinitionVar value &&
                    !ability.Nodes.OfType<SetVarNode>().Any(node => node.VarId == variable.VarId))
                {
                    fixedTemplate = value.Value.TemplateId;
                }
            }
            if (fixedTemplate != 0)
            {
                return new FaceDownGuess.SpawnSource { Kind = FaceDownGuess.SpawnKind.Fixed, Template = fixedTemplate };
            }
            GetCardDefinitionNode copied = definition == null ? null : ability.Nodes.OfType<GetCardDefinitionNode>().FirstOrDefault(node => ReferenceEquals(node.DV, definition));
            CardListGetElementNode element = copied == null ? null : ability.Nodes.OfType<CardListGetElementNode>().FirstOrDefault(node => ReferenceEquals(node.DV, copied.DS.ValueSource));
            if (element != null && ability.Nodes.OfType<RequestCardTargetsNode>().Any(node => ReferenceEquals(node.SelectedTargets, element.DS.ValueSource)))
            {
                return new FaceDownGuess.SpawnSource { Kind = FaceDownGuess.SpawnKind.TargetCopy };
            }
            return definition != null && spawns.Count > 1 ? new FaceDownGuess.SpawnSource { Kind = FaceDownGuess.SpawnKind.Shared } : none;
        }

        private enum PoolKind
        {
            All,
            Gold,
            Silver,
            Bronze,
            Ambush,
        }

        // The collectible cards of a faction and Neutral of a kind, in id
        // order. Built once per faction and kind (determinizations ask for
        // them often): callers must not change the list.
        private static readonly Dictionary<int, List<CardTemplate>> s_Pools = new Dictionary<int, List<CardTemplate>>();

        private static List<CardTemplate> Pool(EFactionId faction, PoolKind kind)
        {
            int key = (int)faction * 8 + (int)kind;
            lock (s_Pools)
            {
                if (!s_Pools.TryGetValue(key, out List<CardTemplate> pool))
                {
                    pool = s_Pools[key] = GameSharedData.Instance.SharedRuntimeTemplates.Values
                        .Select(runtime => runtime.Template)
                        .Where(template => template.Availability == EAvailability.BaseSet && template.Tier != ECardTier.Leader &&
                                           (template.FactionId == faction || template.FactionId == EFactionId.Neutral) && IsKind(template, kind))
                        .OrderBy(template => template.Id)
                        .ToList();
                }
                return pool;
            }
        }

        private static bool IsKind(CardTemplate template, PoolKind kind)
        {
            switch (kind)
            {
                case PoolKind.Gold:
                    return template.Tier == ECardTier.Gold;
                case PoolKind.Silver:
                    return template.Tier == ECardTier.Silver;
                case PoolKind.Bronze:
                    return template.Tier == ECardTier.Bronze;
                case PoolKind.Ambush:
                    return template.IsAmbush;
                default:
                    return true;
            }
        }

        private static int RandomTemplate(EFactionId faction, Random random, PoolKind kind)
        {
            List<CardTemplate> pool = Pool(faction, kind);
            if (pool.Count == 0)
            {
                pool = Pool(faction, PoolKind.All);
            }
            return pool[random.Next(pool.Count)].Id;
        }

        // A legal deck of the faction and the opponent's (public) size,
        // holding every card seen, filled out at random: 4 golds and 6
        // silvers (the limits, which decks nearly always fill), one copy of
        // each, and bronzes for the rest, up to 3 of each; or exactly
        // `bronzeRule` of each when a seen card pays off only for that shape.
        private static Dictionary<int, int> RandomDeck(EFactionId faction, int size, Dictionary<int, int> known, int bronzeRule, Random random)
        {
            Dictionary<int, int> deck = new Dictionary<int, int>(known);
            Fill(deck, faction, Pool(faction, PoolKind.Gold), DeckGolds, 1, 1, random);
            Fill(deck, faction, Pool(faction, PoolKind.Silver), DeckSilvers, 1, 1, random);
            Fill(deck, faction, Pool(faction, PoolKind.Bronze), Math.Max(size - DeckGolds - DeckSilvers, 0),
                 bronzeRule > 0 ? bronzeRule : 1, bronzeRule > 0 ? bronzeRule : BronzeCopies, random);
            return deck;
        }

        // ArenaDraftModel: one deck of the decision's pool by the
        // determinization stream's draw; without a pool seed, a fresh sample.
        private static Dictionary<int, int> DraftDeck(Preparation prepared, Dictionary<int, int> known, double temperature, Random random)
        {
            ArenaDraftSampler sampler = ArenaDecks.DraftSampler(temperature);
            if (prepared.PoolSeed == null)
            {
                return sampler.Sample(known, random);
            }
            prepared.DraftPool = prepared.DraftPool ?? sampler.Pool(known, prepared.PoolSeed.Value, DraftPoolSize);
            return ArenaDraftSampler.Draw(prepared.DraftPool, random);
        }

        // A drafted deck of the opponent's (public) size, holding every card
        // seen, filled out at random: ArenaGolds golds and ArenaSilvers
        // silvers, bronzes for the rest, one copy each, from every faction
        // and neutral alike.
        private static Dictionary<int, int> ArenaRandomDeck(int size, Dictionary<int, int> known, Random random)
        {
            Dictionary<int, int> deck = new Dictionary<int, int>(known);
            Fill(deck, AnyFaction, ArenaPool(ECardTier.Gold), ArenaGolds, 1, 1, random);
            Fill(deck, AnyFaction, ArenaPool(ECardTier.Silver), ArenaSilvers, 1, 1, random);
            Fill(deck, AnyFaction, ArenaPool(ECardTier.Bronze), Math.Max(size - ArenaGolds - ArenaSilvers, 0), 1, 1, random);
            return deck;
        }

        // No faction is weighted over another (Weight).
        private const EFactionId AnyFaction = (EFactionId)(-1);

        // The collectible cards of every faction of a tier, leaders
        // included, in id order: the arena draft's pools. Kind Normal, as
        // the local server's pool (server/deploy/arena.py load_tier_pool):
        // one base-set bronze template (200234) has no kind.
        private static readonly Dictionary<ECardTier, List<CardTemplate>> s_ArenaPools = new Dictionary<ECardTier, List<CardTemplate>>();

        public static List<CardTemplate> ArenaPool(ECardTier tier)
        {
            lock (s_ArenaPools)
            {
                if (!s_ArenaPools.TryGetValue(tier, out List<CardTemplate> pool))
                {
                    pool = s_ArenaPools[tier] = GameSharedData.Instance.SharedRuntimeTemplates.Values
                        .Select(runtime => runtime.Template)
                        .Where(template => template.Availability == EAvailability.BaseSet && template.Kind == ECardKind.Normal && template.Tier == tier)
                        .OrderBy(template => template.Id)
                        .ToList();
                }
                return pool;
            }
        }

        // The copies per card a seen card's ability wants of its owner's
        // starting deck (a HasNCopiesOfDefinitions check: 1 for Shupe's Day
        // Off, 2 for Ciri: Nova), when the seen cards still allow it; 0 for
        // none. Players who run such a card build for it.
        private static int CopyRule(GameController game, Dictionary<int, int> known)
        {
            foreach (int template in known.Keys.OrderBy(id => id))
            {
                int rule;
                lock (s_CopyRules)
                {
                    if (!s_CopyRules.TryGetValue(template, out rule))
                    {
                        HasNCopiesOfDefinitions check = game.GameInstance.SharedData.SharedRuntimeTemplates.TryGetValue(template, out RuntimeCardTemplate runtime) &&
                                                        runtime.Ability != null
                            ? runtime.Ability.Nodes.OfType<HasNCopiesOfDefinitions>().FirstOrDefault()
                            : null;
                        rule = s_CopyRules[template] = check == null ? 0 : ((IntVar)s_CopiesCount.GetValue(check)).Value;
                    }
                }
                if (rule > 0 && known.All(entry => Template(entry.Key).Tier != ECardTier.Bronze || entry.Value <= rule))
                {
                    return rule;
                }
            }
            return 0;
        }

        // Adds cards from the pool until the tier holds `size`: faction cards
        // weighted over neutral ones, minCopies to maxCopies copies each.
        private static void Fill(Dictionary<int, int> deck, EFactionId faction, List<CardTemplate> pool, int size, int minCopies, int maxCopies, Random random)
        {
            int count = pool.Sum(template => deck.TryGetValue(template.Id, out int held) ? held : 0);
            List<CardTemplate> open = pool.Where(template => !deck.ContainsKey(template.Id)).ToList();
            while (count < size && open.Count > 0)
            {
                int total = open.Sum(template => Weight(template, faction));
                int pick = random.Next(total);
                int index = 0;
                while (pick >= Weight(open[index], faction))
                {
                    pick -= Weight(open[index], faction);
                    index++;
                }
                int add = Math.Min(minCopies + random.Next(maxCopies - minCopies + 1), size - count);
                deck[open[index].Id] = add;
                count += add;
                open.RemoveAt(index);
            }
        }

        private static int Weight(CardTemplate template, EFactionId faction)
        {
            return template.FactionId == faction ? FactionWeight : 1;
        }
    }

    public class Determinization
    {
        // The meta deck guessed for the opponent; null for a random deck.
        public string Deck;
        // Seen opponent cards the guessed deck does not hold.
        public int Mismatches;
        // Cards the observer cannot see, and how many changed template.
        public int Hidden;
        public int Changed;
        // Hidden cards guessed from the faction pool because the deck guess
        // had run out.
        public int Invented;
        // The observer's own deck cards whose state (template, power,
        // armour) the determinization did not keep: 0 with KeepDeckState.
        public int DeckStatesLost;
    }
}

using System;
using System.Collections.Generic;

namespace GwentAI.Search
{
    // The templates a determinization gives the opponent's created cards and
    // face-down (ambush) cards (Belief.Determinize), engine-free so a test can
    // reach it.
    //
    // A face-down card from the opponent's deck is one of the deck's ambushes:
    // the first ambush left in the guessed list's shuffled unseen rest, taken
    // from it. A card an ability created (Belief.CreatedFaceDown, :fdc) did not
    // come from the deck, and the game's history says what the observer may
    // know of it:
    // - Named: a created card whose template public information fixes keeps
    //   that template wherever it is now (hand, deck or face down), as a card
    //   the observer remembers does. Nekker Warrior adds two copies of the ally
    //   it targets to its owner's deck, so the copies are that ally's template.
    //   Operator gives both hands a copy of one card, so the
    //   opponent's copy is the observer's.
    // - Created: a face-down card a pool creator made is one of the ambushes
    //   its creator can create, each as likely (with WeightedFaceDown, :fdw,
    //   each as often as the creator's player takes it: Weighted), and the
    //   unseen rest keeps its ambushes for the hand and the deck. Isengrim:
    //   Outlaw creates a silver elf, so the face-down card it made is Toruviel
    //   or Malena, never a deck's Vrihedd Sappers. A face-down card whose creator the observer
    //   never saw is one of the ambushes any creator can create.
    public static class FaceDownGuess
    {
        // Template's answer when the card must be invented: no ambush is left
        // in the unseen rest (the caller draws one of the faction's).
        public const int Invent = -1;

        // The card's template. created: the ambushes its creator can create
        // (Created), null or empty for a card the belief takes from the deck.
        // Draws from random only for a created card with more than one
        // candidate, so a deck card's guess uses the stream as before.
        public static int Template(List<int> unseen, Predicate<int> isAmbush, List<int> created, Random random)
        {
            if (created != null && created.Count > 0)
            {
                return created.Count == 1 ? created[0] : created[random.Next(created.Count)];
            }
            int index = unseen.FindIndex(isAmbush);
            if (index < 0)
            {
                return Invent;
            }
            int template = unseen[index];
            unseen.RemoveAt(index);
            return template;
        }

        // Isengrim: Outlaw, and the two ambushes of its offer (silver Scoia'tael elves).
        public const int IsengrimOutlaw = 201615, Toruviel = 142204, Malena = 142210;

        // WeightedFaceDown (:fdw) uses smoothed pick frequencies for each creator's
        // ambush pool. Human and AI opponents have separate fitted weights.
        // The observer sees only the card put face down, so each weight describes
        // picks over all offers rather than offers that held both candidates.
        // Creators without pick data retain a uniform pool.
        private static readonly Dictionary<int, Dictionary<int, int>> s_HumanPicks = new Dictionary<int, Dictionary<int, int>>
        {
            { IsengrimOutlaw, new Dictionary<int, int> { { Toruviel, 8 }, { Malena, 2 } } },
        };

        // Pick frequencies for opponents with this AI's style.
        private static readonly Dictionary<int, Dictionary<int, int>> s_AiPicks = new Dictionary<int, Dictionary<int, int>>
        {
            { IsengrimOutlaw, new Dictionary<int, int> { { Toruviel, 196 }, { Malena, 150 } } },
        };

        // The pool Belief.Prepare hands the created-card draw (Created, Template) for a creator whose
        // card data allows `ambushes`: with weighted off (no :fdw) the card data's list itself, as
        // before :fdw; with it, Weighted. likeThisAi is Belief.SelfPlayStyle. Callers must not change
        // the result (CreatedAmbushes caches the list).
        public static List<int> Pool(int creator, List<int> ambushes, bool weighted, bool likeThisAi)
        {
            return weighted ? Weighted(creator, ambushes, likeThisAi) : ambushes;
        }

        // WeightedFaceDown (:fdw): a creator's ambushes with each repeated by its pick count, so the
        // uniform draw of Template takes each as often as the creator's player does (the way the
        // belief expands deck counts into a list). likeThisAi: the opponent is expected to play like
        // this AI (Belief.SelfPlayStyle, as OpponentStyle.Select); else like the recorded players.
        // The list unchanged when the creator has no counts, or none for one of its ambushes: no pick
        // data means no weight, and the draw stays uniform. Every count is 1 or more (the tables add
        // one), so every ambush of the pool stays in the result.
        public static List<int> Weighted(int creator, List<int> ambushes, bool likeThisAi)
        {
            if (!(likeThisAi ? s_AiPicks : s_HumanPicks).TryGetValue(creator, out Dictionary<int, int> counts))
            {
                return ambushes;
            }
            List<int> weighted = new List<int>();
            foreach (int ambush in ambushes)
            {
                if (!counts.TryGetValue(ambush, out int picks))
                {
                    return ambushes;
                }
                for (int i = 0; i < picks; i++)
                {
                    weighted.Add(ambush);
                }
            }
            return weighted;
        }

        // What a history entry is (Trace.Step).
        public enum Step
        {
            // A card spawned (CardSpawnedHistoryEntry).
            Spawn,
            // A card played (CardPlayedHistoryEntry).
            Play,
            // A card moved (CardMovedHistoryEntry).
            Move,
            // A card chose its targets (CardTargetingHistoryEntry).
            Target,
        }

        // One entry of the game's history as the created-card rules read it
        // (Belief.CreationHistory). Both clients see these entries.
        public struct Trace
        {
            public Step Step;
            // Spawn: the spawned card. Play, Move: the card. Target: the card
            // that chose the targets.
            public ushort Card;
            // Spawn: the card that spawned it, 0 for none (the rules spawn the
            // decks' own cards: they were not created).
            public ushort Spawner;
            // Spawn: the spawner's template as the observer knows it
            // (SeenTemplate), 0 when it does not.
            public int Creator;
            // Spawn: the spawned card's template while the observer sees it, 0
            // when it does not. Target: the template of the one target as the
            // observer knows it, 0 when there is not exactly one or it does
            // not know it.
            public int Template;
            // Spawn: the card spawned into a hand or a deck. Play, Move: it
            // left a hand or a deck.
            public bool FromHidden;
            // Play, Move: it went into a hand or a deck.
            public bool ToHidden;
        }

        // How a creator's ability fixes the template of the cards it spawns
        // (Belief.SpawnSourceOf reads it from the ability's graph). Every spawn
        // node of the ability must agree: the history does not say which node
        // spawned a card.
        public enum SpawnKind
        {
            // The card data does not fix it (a pool, a random card, a hidden
            // choice): Named leaves the card alone.
            None,
            // One template (SpawnSource.Template): The Guardian's Lesser
            // Guardian, Vernon Roche's Blue Stripes Commando.
            Fixed,
            // A copy of the card the spawner targeted: Nekker Warrior.
            TargetCopy,
            // The spawn nodes read one definition, so the cards one play of the
            // spawner spawns are one template: Operator, which copies a hand
            // card into both hands.
            Shared,
        }

        public struct SpawnSource
        {
            public SpawnKind Kind;
            // Fixed: the template.
            public int Template;
        }

        // A spawn the Named rule reads: its card, its spawner, how many times
        // the spawner had been played then (the cards one play spawns are one
        // resolution), the template its source fixes (0: none yet) and the
        // template the observer sees.
        private sealed class NamedSpawn
        {
            public ushort Card, Spawner;
            public int Play, Template, Seen;
            public SpawnKind Kind;
        }

        // The created cards whose template public information fixes, by
        // instance id, among cards (the opponent's hidden hand, deck and
        // face-down cards the observer does not remember). history: the game's
        // spawns, plays, moves and targetings in order. sourceOf: how a
        // creator's ability fixes its spawns' template. A spawn whose creator
        // the observer knows names its card when the creator's card data fixes
        // the template (Fixed), when it copies the creator's one target and
        // the observer knows that target (TargetCopy: the creator's last
        // targeting; the engine records a play's targeting, then the play,
        // then its spawns), or when another card of the same play of the
        // creator is one the observer sees (Shared). The template
        // is followed by instance id through hands and decks, as the
        // observer's memory of a revealed card is (Belief.Remember). The
        // created card's own hidden template is never read.
        public static Dictionary<ushort, int> Named(IEnumerable<Trace> history, ICollection<ushort> cards, Func<int, SpawnSource> sourceOf)
        {
            Dictionary<ushort, int> plays = new Dictionary<ushort, int>();
            Dictionary<ushort, int> targets = new Dictionary<ushort, int>();
            List<NamedSpawn> spawns = new List<NamedSpawn>();
            foreach (Trace trace in history)
            {
                switch (trace.Step)
                {
                    case Step.Play:
                        plays.TryGetValue(trace.Card, out int count);
                        plays[trace.Card] = count + 1;
                        break;
                    case Step.Target:
                        targets[trace.Card] = trace.Template;
                        break;
                    case Step.Spawn:
                        if (trace.Spawner == 0 || trace.Creator == 0)
                        {
                            break;
                        }
                        SpawnSource source = sourceOf(trace.Creator);
                        if (source.Kind == SpawnKind.None)
                        {
                            break;
                        }
                        plays.TryGetValue(trace.Spawner, out int play);
                        targets.TryGetValue(trace.Spawner, out int target);
                        spawns.Add(new NamedSpawn
                        {
                            Card = trace.Card, Spawner = trace.Spawner, Play = play, Kind = source.Kind, Seen = trace.Template,
                            Template = source.Kind == SpawnKind.Fixed ? source.Template : source.Kind == SpawnKind.TargetCopy ? target : 0,
                        });
                        break;
                }
            }
            Dictionary<ushort, int> named = new Dictionary<ushort, int>();
            foreach (NamedSpawn spawn in spawns)
            {
                if (!cards.Contains(spawn.Card))
                {
                    continue;
                }
                int template = spawn.Template;
                if (spawn.Kind == SpawnKind.Shared)
                {
                    NamedSpawn seen = spawns.Find(other => other.Spawner == spawn.Spawner && other.Play == spawn.Play && other.Seen != 0);
                    template = seen != null ? seen.Seen : 0;
                }
                if (template != 0)
                {
                    named[spawn.Card] = template;
                }
            }
            return named;
        }

        // The created face-down cards a pool creator made and their
        // candidates, by instance id. history: the game's spawns, plays and
        // moves in order. faceDown: the opponent's face-down cards the observer
        // does not remember or name. ambushesOf: the ambushes a creator's
        // ability can create, empty when the card data does not fix its pool
        // (a copy of a deck card); ambushesOf(0), for a creator the observer
        // never saw, the ambushes every creator can create. A card is listed
        // only when the observer can follow it from its spawn to the board: no
        // time in a hand or a deck on the way.
        // No creator of 0.9.24 with an ambush pool spawns into a hand or a
        // deck, so the rule drops none of them today. Other cards are not
        // listed: the belief guesses them from the deck. The engine never gives
        // a game card's instance id to another card, so a card has one spawn at
        // most and its plays and moves come after it.
        public static Dictionary<ushort, List<int>> Created(IEnumerable<Trace> history, ICollection<ushort> faceDown, Func<int, List<int>> ambushesOf)
        {
            Dictionary<ushort, int> creators = new Dictionary<ushort, int>();
            HashSet<ushort> hidden = new HashSet<ushort>();
            foreach (Trace trace in history)
            {
                if (trace.Step == Step.Target || !faceDown.Contains(trace.Card))
                {
                    continue;
                }
                if (trace.Step == Step.Spawn)
                {
                    if (trace.Spawner == 0)
                    {
                        continue;
                    }
                    creators[trace.Card] = trace.Creator;
                    if (trace.FromHidden)
                    {
                        hidden.Add(trace.Card);
                    }
                }
                else if (creators.ContainsKey(trace.Card) && (trace.FromHidden || trace.ToHidden))
                {
                    hidden.Add(trace.Card);
                }
            }
            Dictionary<ushort, List<int>> created = new Dictionary<ushort, List<int>>();
            foreach (KeyValuePair<ushort, int> spawn in creators)
            {
                List<int> ambushes = !hidden.Contains(spawn.Key) ? ambushesOf(spawn.Value) : null;
                if (ambushes != null && ambushes.Count > 0)
                {
                    created[spawn.Key] = ambushes;
                }
            }
            return created;
        }

        // The template of a card as the observer knows it (a spawn's creator,
        // a targeting's target): its own when the observer sees it (template
        // is read only then), the remembered one when it does not, 0 when
        // there is no card or the observer never saw it.
        public static int SeenTemplate(bool exists, bool visible, Func<int> template, ushort card, IDictionary<ushort, int> remembered)
        {
            if (!exists)
            {
                return 0;
            }
            if (visible)
            {
                return template();
            }
            return remembered != null && remembered.TryGetValue(card, out int seen) ? seen : 0;
        }

        // ECardToken's values (GwentGameplay; the host self-test face-down
        // checks them against the engine).
        public const int ResilienceToken = 1, LockToken = 4, AmbushToken = 8;

        // ArmedFaceDown (:fda): the tokens a planned card gets back after its
        // transform (Belief.Transform). A transform resets a card's tokens
        // (EResetMode.All), and the engine gives an ambush its Ambush token
        // only when the card enters the board (CardData.OnCardMoved). A card
        // that held the Ambush token before the transform (an armed face-down
        // card) gets the tokens OnCardMoved gives a card entering the board
        // from its new template: Resilience and Ambush. A card without it (a
        // Lock took it, or the card is not an ambush) gets none. 0: nothing to
        // add.
        public static int Rearm(int tokensBefore, int newTemplateTokens)
        {
            return (tokensBefore & AmbushToken) != 0 ? newTemplateTokens & (ResilienceToken | AmbushToken) : 0;
        }

        // ArmedFaceDown (:fda): the Lock a planned card gets back after its
        // transform, which resets it too (issue #66). onBoard: the card lies
        // on the board, so it is a face-down card, and its Lock is public. A
        // Lock on the board strips a face-down card's Ambush
        // (CardTokens.HandleLockAdded), and it stops every trigger of the card
        // (APassiveTrigger.CanTrigger), so without it the sample's card can
        // act where the live card cannot. A card locked in the hand loses the
        // Lock when it is played (CardData.OnWillMove), so no 0.9.24 card
        // holds a Lock and the Ambush at once. Cards off the board get none:
        // the seat's own deck cards, whose templates the reshuffle moves
        // between instances, and the hidden hand. The caller adds the Lock
        // before Rearm's tokens, because adding a Lock strips Ambush.
        public static int Relock(int tokensBefore, bool onBoard)
        {
            return onBoard ? tokensBefore & LockToken : 0;
        }
    }
}

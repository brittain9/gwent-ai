using System;
using System.Linq;
using GwentGameplay;

namespace GwentAI.Practice
{
    // The deal modes on a new Practice game (DealModes.cs): the AI seat's deck
    // set before the game deals it.
    public static partial class DealModes
    {
        // Sets the AI seat's deck for a new Practice game and returns the
        // record's name of the deal. roster deals from the population when
        // rosterDecks (a roster is installed and GWENT_PRACTICE_DECKS is not
        // practice), with the draw Practice always made: one Roster.Draw from
        // random, locked; otherwise, or when no deck qualifies, the client's
        // Practice deck stays. mirror and surprise never draw for roster.
        // random is Practice's own generator; player, the local profile's name;
        // taste, a rival's deck family for the roster draw (null: any).
        public static string DealAiDeck(DealMode mode, GameController game, EPlayerId human, Roster roster, bool rosterDecks, System.Random random,
                                        string player, Action<string> log, Func<DeckSpec, bool> taste = null)
        {
            EPlayerId ai = game.PlayerManager.GetOpponentPlayerId(human);
            if (mode == DealMode.Mirror)
            {
                BattleDeck mine = game.GameInstance.Settings.GetPlayerSettings(human).Deck;
                // A new deck object: the human's stays the human's.
                game.GameInstance.Settings.GetPlayerSettings(ai).Deck = new BattleDeck(
                    mine.FactionId, new CardDefinition(mine.Leader.TemplateId, isPremium: false),
                    mine.Cards.Select(card => new CardDefinition(card.TemplateId, isPremium: false)).ToList(), mine.Name);
                log($"Practice AI deck: {mine.Name} (mirror: your own deck)");
                return MirrorDeal;
            }
            if (mode == DealMode.Surprise)
            {
                int index;
                lock (random)
                {
                    index = Surprise(roster.Decks.Select(deck => deck.Faction).ToList(), random);
                }
                if (index < 0)
                {
                    log("Practice AI deck: no roster to surprise you from; the client's Practice deck plays");
                    return ClientDeal;
                }
                DeckSpec chosen = roster.Decks[index];
                game.GameInstance.Settings.GetPlayerSettings(ai).Deck = chosen.ToBattleDeck();
                log($"Practice AI deck: {chosen.Name} ({chosen.Kind}; surprise: any roster deck)");
                return SurpriseDeal;
            }
            if (!rosterDecks)
            {
                return ClientDeal;
            }
            // The AI's opponent deck from the population, in place of
            // the client's Practice deck, before the game deals it.
            // The human deck's faction: a variant made against it (DeckSpec.Versus) may be dealt.
            string humanFaction = game.GameInstance.Settings.GetPlayerSettings(human).Deck?.FactionId.ToString();
            DeckSpec drawn;
            lock (random)
            {
                drawn = roster.Draw(random, player, taste, humanFaction);
            }
            if (drawn == null)
            {
                return ClientDeal;
            }
            game.GameInstance.Settings.GetPlayerSettings(ai).Deck = drawn.ToBattleDeck();
            log($"Practice AI deck: {drawn.Name} ({drawn.Kind})");
            return RosterDeal;
        }
    }
}

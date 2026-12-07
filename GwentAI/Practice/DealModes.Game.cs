using System;
using System.Collections.Generic;
using System.Linq;
using GwentGameplay;

namespace GwentAI.Practice
{
    // The deal modes on a new Practice game (DealModes.cs): the AI seat's deck
    // set before the game deals it.
    public static partial class DealModes
    {
        public static string DealRankedDeck(GameController game, EPlayerId human, Roster roster, Random random,
                                            string player, RankedOpponent opponent, HashSet<string> developmentDecks, Action<string> log)
        {
            DeckSpec drawn;
            lock (random)
            {
                drawn = roster.DrawRanked(random, player, opponent, developmentDecks);
            }
            if (drawn == null)
            {
                log($"Ranked AI deck: no eligible {opponent.Name} roster decks; the client's Practice deck plays");
                return ClientDeal;
            }
            EPlayerId ai = game.PlayerManager.GetOpponentPlayerId(human);
            game.GameInstance.Settings.GetPlayerSettings(ai).Deck = drawn.ToBattleDeck();
            log($"Ranked AI deck: {drawn.Name} ({drawn.Tier ?? drawn.Kind})");
            return RankedDeal;
        }

        // Sets the AI seat's deck for a new Practice/Casual game and returns the
        // record's name of the deal. Mirror copies the human's deck card for card;
        // every other mode draws from the installed roster via Roster.DrawForMode
        // (faction-balanced, never repeating the previous deck when >1 is eligible,
        // strictly excluding low/tutorial decks in competitive tiers). Falls back to
        // the client's Practice deck when no roster is installed or eligible.
        public static string DealAiDeck(DealMode mode, GameController game, EPlayerId human, Roster roster, bool rosterDecks, System.Random random,
                                        string player, Action<string> log)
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
            if (!rosterDecks && mode != DealMode.All)
            {
                return ClientDeal;
            }
            string humanFaction = game.GameInstance.Settings.GetPlayerSettings(human).Deck?.FactionId.ToString();
            DeckSpec drawn;
            lock (random)
            {
                drawn = roster.DrawForMode(mode, random, player, humanFaction);
            }
            if (drawn == null)
            {
                log($"Practice AI deck: no eligible roster decks for deal {Name(mode)}; the client's Practice deck plays");
                return ClientDeal;
            }
            game.GameInstance.Settings.GetPlayerSettings(ai).Deck = drawn.ToBattleDeck();
            log($"Practice AI deck: {drawn.Name} ({drawn.Tier ?? drawn.Kind}; deal {Name(mode)})");
            return Name(mode);
        }
    }
}

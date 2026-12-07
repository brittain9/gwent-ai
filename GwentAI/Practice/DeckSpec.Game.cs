using System.Collections.Generic;
using GwentGameplay;

namespace GwentAI.Practice
{
    public partial class DeckSpec
    {
        public BattleDeck ToBattleDeck()
        {
            List<CardDefinition> cards = new List<CardDefinition>();
            foreach (CardRef card in Cards)
            {
                for (int i = 0; i < card.Count; i++)
                {
                    cards.Add(new CardDefinition(card.Id, isPremium: false));
                }
            }
            EFactionId faction = (EFactionId)System.Enum.Parse(typeof(EFactionId), Faction);
            return new BattleDeck(faction, new CardDefinition(Leader.Id, isPremium: false), cards, Name);
        }
    }
}

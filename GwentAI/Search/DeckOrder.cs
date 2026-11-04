using System;
using System.Collections.Generic;

namespace GwentAI.Search
{
    // A new order for a deck whose order the observer does not know.
    public static class DeckOrder
    {
        // The cards that stay keep their place; the rest are sorted
        // (canonical), so the result depends on the seed and the cards alone,
        // never on the real order, and shuffled into the other places.
        public static void Reorder<T>(IList<T> deck, Predicate<T> stays, Comparison<T> canonical, Random random)
        {
            List<int> places = new List<int>();
            List<T> free = new List<T>();
            for (int i = 0; i < deck.Count; i++)
            {
                if (!stays(deck[i]))
                {
                    places.Add(i);
                    free.Add(deck[i]);
                }
            }
            free.Sort(canonical);
            Shuffle(free, random);
            for (int k = 0; k < places.Count; k++)
            {
                deck[places[k]] = free[k];
            }
        }

        public static void Shuffle<T>(List<T> list, Random random)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                T swap = list[i];
                list[i] = list[j];
                list[j] = swap;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // A deck whose order the observer does not know gets a new order in each
    // determinization: a card the observer remembers (Ciri: Dash returned to
    // the opponent's deck at a random place) may sit anywhere, and the new
    // order never depends on the real one.
    public class DeckOrderTests
    {
        private sealed class Card
        {
            public int Template;
            public int Id;
            public bool Stays;
        }

        private static List<Card> Deck(int size)
        {
            return Enumerable.Range(0, size).Select(i => new Card { Template = 100 + i % 4, Id = 50 + i }).ToList();
        }

        private static void Reorder(List<Card> deck, int seed)
        {
            DeckOrder.Reorder(deck, card => card.Stays,
                              (a, b) => a.Template != b.Template ? a.Template.CompareTo(b.Template) : a.Id.CompareTo(b.Id), new Random(seed));
        }

        [Fact]
        public void ARememberedCardMayLandAtEveryPlace()
        {
            HashSet<int> places = new HashSet<int>();
            for (int seed = 0; seed < 200; seed++)
            {
                List<Card> deck = Deck(10);
                Card remembered = deck[3];
                Reorder(deck, seed);
                places.Add(deck.IndexOf(remembered));
            }
            Assert.Equal(Enumerable.Range(0, 10), places.OrderBy(place => place));
        }

        [Fact]
        public void CardsThatStayKeepTheirPlace()
        {
            for (int seed = 0; seed < 50; seed++)
            {
                List<Card> deck = Deck(10);
                deck[0].Stays = true;
                deck[6].Stays = true;
                Card first = deck[0], seventh = deck[6];
                Reorder(deck, seed);
                Assert.Same(first, deck[0]);
                Assert.Same(seventh, deck[6]);
                Assert.Equal(10, deck.Distinct().Count());
            }
        }

        [Fact]
        public void TheNewOrderIgnoresTheRealOrder()
        {
            List<Card> real = Deck(12);
            real[5].Stays = true;
            List<Card> moved = real.ToList();
            // The same cards with the free ones in another real order.
            Card swap = moved[1];
            moved[1] = moved[9];
            moved[9] = swap;
            swap = moved[0];
            moved[0] = moved[11];
            moved[11] = swap;
            for (int seed = 0; seed < 20; seed++)
            {
                List<Card> a = real.ToList(), b = moved.ToList();
                Reorder(a, seed);
                Reorder(b, seed);
                Assert.Equal(a.Select(card => card.Id), b.Select(card => card.Id));
            }
        }
    }
}

using System.Collections.Generic;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // RowSlots.Keep: which open slots of a row the search offers a card that does not read its
    // neighbours. Slot k of a row of n units sits between unit k-1 and unit k; the row's open
    // slots are 0 to n. Flag off (the default), only the row ends are offered, as they always
    // were; flag on (SearchSettings.NeighbourSlots), the slots beside a unit that reads its
    // neighbours too (a Skellige Longship, Toruviel).
    public class RowSlotsTests
    {
        private struct Row : IRowUnits
        {
            public bool[] Units;
            public int Count { get { return Units.Length; } }
            public bool IsPositional(int index) { return Units[index]; }
        }

        // The row as a string of C (a unit that does not read its neighbours) and L (one that does).
        private static Row Units(string text)
        {
            bool[] units = new bool[text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                units[i] = text[i] == 'L';
            }
            return new Row { Units = units };
        }

        private static Row Units(int count, int mask)
        {
            bool[] units = new bool[count];
            for (int i = 0; i < count; i++)
            {
                units[i] = (mask >> i & 1) == 1;
            }
            return new Row { Units = units };
        }

        private static List<int> Offered(Row row, bool neighbourSlots)
        {
            List<int> slots = new List<int>();
            for (int slot = 0; slot <= row.Count; slot++)
            {
                if (RowSlots.Keep(slot, 0, row.Count, row, neighbourSlots))
                {
                    slots.Add(slot);
                }
            }
            return slots;
        }

        [Fact]
        public void ALongshipMidRowOffersTheSlotsOnBothSidesOfIt()
        {
            // C L C C: the slots are 0 to 4; the ends are 0 and 4; the Longship is unit 1, so its
            // left is slot 1 and its right (where a Greatsword wants to go) is slot 2.
            Assert.Equal(new[] { 0, 4 }, Offered(Units("CLCC"), neighbourSlots: false));
            Assert.Equal(new[] { 0, 1, 2, 4 }, Offered(Units("CLCC"), neighbourSlots: true));
        }

        [Fact]
        public void ALongshipAtAnEndOffersNoSlotTwice()
        {
            Assert.Equal(new[] { 0, 1, 2 }, Offered(Units("LC"), neighbourSlots: true));
            Assert.Equal(new[] { 0, 1, 2 }, Offered(Units("CL"), neighbourSlots: true));
            Assert.Equal(new[] { 0, 1 }, Offered(Units("L"), neighbourSlots: true));
        }

        [Fact]
        public void ARowWithoutAUnitThatReadsItsNeighboursOffersTheEndsEitherWay()
        {
            Assert.Equal(new[] { 0, 4 }, Offered(Units("CCCC"), neighbourSlots: true));
            Assert.Equal(new[] { 0 }, Offered(Units(""), neighbourSlots: true));
        }

        [Fact]
        public void FlagOffEveryRowOffersOnlyItsEndsWhatEverItHolds()
        {
            for (int count = 0; count <= 8; count++)
            {
                for (int mask = 0; mask < 1 << count; mask++)
                {
                    Assert.Equal(count == 0 ? new[] { 0 } : new[] { 0, count }, Offered(Units(count, mask), neighbourSlots: false));
                }
            }
        }

        [Fact]
        public void FlagOnOffersTheEndsAndAtMostTwoSlotsForEachUnitThatReadsItsNeighbours()
        {
            for (int count = 0; count <= 8; count++)
            {
                for (int mask = 0; mask < 1 << count; mask++)
                {
                    Row row = Units(count, mask);
                    int positional = 0;
                    foreach (bool unit in row.Units)
                    {
                        positional += unit ? 1 : 0;
                    }
                    List<int> off = Offered(row, neighbourSlots: false);
                    List<int> on = Offered(row, neighbourSlots: true);
                    // The ends stay; every added slot touches a positional unit.
                    Assert.All(off, slot => Assert.Contains(slot, on));
                    Assert.True(on.Count - off.Count <= 2 * positional);
                    foreach (int slot in on)
                    {
                        if (!off.Contains(slot))
                        {
                            Assert.True((slot > 0 && row.Units[slot - 1]) || (slot < count && row.Units[slot]));
                        }
                    }
                }
            }
        }
    }
}

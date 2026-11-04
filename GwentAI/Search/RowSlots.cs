namespace GwentAI.Search
{
    // The units of one row, in row order, as RowSlots reads them.
    public interface IRowUnits
    {
        int Count { get; }
        // Whether the unit at the index reads its neighbours (Actions.Positional).
        bool IsPositional(int index);
    }

    // Which open slots of a row the search offers a card that does not read its neighbours
    // (Actions.Positions). Placement inside a row matters only to adjacency effects, and each
    // extra slot multiplies the branching factor by the hand size, so the search offers the
    // row ends. With neighbourSlots (SearchSettings.NeighbourSlots, :nb) it offers the slots
    // beside a unit that reads its neighbours too: a card put right of a Skellige Longship is
    // the one that unit damages, and the row ends hide that slot.
    //
    // Slot k of a row of n units sits between unit k-1 and unit k (Location.GetPositionOnLeft
    // and GetPositionOnRight: the left of unit i is slot i, its right slot i+1), and the open
    // slots run from 0 to n.
    public static class RowSlots
    {
        // Whether the search offers an open slot of a row. lowest and highest are the row's
        // first and last open slots.
        public static bool Keep<TRow>(int slot, int lowest, int highest, TRow row, bool neighbourSlots) where TRow : IRowUnits
        {
            if (slot == lowest || slot == highest)
            {
                return true;
            }
            return neighbourSlots && ((slot > 0 && slot - 1 < row.Count && row.IsPositional(slot - 1)) ||
                                      (slot < row.Count && row.IsPositional(slot)));
        }
    }
}

using System;

namespace GwentAI.Search
{
    // How the host drives the native tree in slices (Ismcts.NativeSearch.cs): the managed
    // search tests its stopping rule before every iteration, and the engine's tree is read only
    // between slices, so a slice must end wherever the rule or the Monitor could act. Pure, so a
    // test can reach it.
    public static class NativeSearchPlan
    {
        public const int MonitorEvery = 20;

        // The levels of the tree the engine reports (tree_roots): the root's children and their
        // children. The check mode compares no deeper, where the host's tree goes on.
        public const int CompareLevels = 2;

        // The iterations to run before the rule looks again, `done` having run. A fixed budget
        // (Extend <= 1, no clock): all that remain, as the rule cannot stop it early. A clock:
        // one, as the time can run out at any iteration. Extend > 1: up to the half budget
        // (before it the rule only tests the budget), then one at a time. A Monitor adds its
        // points, every MonitorEvery iterations.
        public static int Slice(int done, int iterationBudget, double extend, int budgetMs, bool monitor)
        {
            int slice;
            if (budgetMs > 0)
            {
                slice = 1;
            }
            else if (extend > 1)
            {
                int half = (int)Math.Ceiling(0.5 * iterationBudget);
                slice = done < half ? half - done : 1;
            }
            else
            {
                slice = iterationBudget - done;
            }
            if (monitor)
            {
                slice = Math.Min(slice, MonitorEvery - done % MonitorEvery);
            }
            return Math.Max(1, slice);
        }

        // The most iterations the engine may run: the budget, or with the extension the most the
        // rule can reach (twice the budget, or Extend times it when larger), plus one.
        public static int Cap(double extend, int iterationBudget)
        {
            if (extend <= 1)
            {
                return iterationBudget;
            }
            return (int)Math.Min(int.MaxValue, (long)Math.Ceiling(Math.Max(extend, 2) * iterationBudget) + 1);
        }
    }
}

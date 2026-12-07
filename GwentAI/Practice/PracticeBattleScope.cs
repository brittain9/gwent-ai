using System;
using System.Collections.Generic;

namespace GwentAI.Practice
{
    // CreateVsAI calls SetupHumanVsAI before the BattleInstance exists. Carry
    // the definition's eligibility through that call, then remember excluded
    // controllers for later AI requests. Direct setups stay eligible.
    internal static class PracticeBattleScope
    {
        [ThreadStatic] private static bool? s_Allowed;
        private static readonly List<WeakReference> s_Excluded = new List<WeakReference>();

        public static bool IsPracticeAsset(object definition, IEnumerable<object> assets, bool scripted = false)
        {
            if (scripted || definition == null || assets == null) return false;
            foreach (object asset in assets)
                if (ReferenceEquals(definition, asset)) return true;
            return false;
        }

        public static bool IsLocalProgressionBattle(object definition, IEnumerable<object> assets,
            bool scripted, bool arenaRun) => !arenaRun && IsPracticeAsset(definition, assets, scripted);

        public static bool CurrentAllowed => s_Allowed ?? true;

        public static bool? Enter(bool allowed)
        {
            bool? previous = s_Allowed;
            s_Allowed = allowed;
            return previous;
        }

        public static void Leave(bool? previous) => s_Allowed = previous;

        public static void Remember(object controller)
        {
            lock (s_Excluded)
            {
                s_Excluded.RemoveAll(entry => !entry.IsAlive || ReferenceEquals(entry.Target, controller));
                if (!CurrentAllowed) s_Excluded.Add(new WeakReference(controller));
            }
        }

        public static bool Allows(object controller)
        {
            lock (s_Excluded)
            {
                s_Excluded.RemoveAll(entry => !entry.IsAlive);
                return !s_Excluded.Exists(entry => ReferenceEquals(entry.Target, controller));
            }
        }
    }
}

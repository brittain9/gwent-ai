using System;
using System.Threading;
using GwentGameplay;
using HarmonyLib;

namespace GwentAI.Sim
{
    // Scoped correction for the existing exact-copy contract. The original
    // client's Copy calls source.Targets.MapReferences(destination.Targets),
    // clearing the source. Ordinary copies still run the original method.
    public static class HistoryCopyExact
    {
        private static readonly object s_InstallLock = new object();
        private static bool s_Installed;
        [ThreadStatic]
        private static int s_Depth;

        public static IDisposable Begin()
        {
            lock (s_InstallLock)
            {
                if (!s_Installed)
                {
                    HarmonyLib.Harmony harmony = new HarmonyLib.Harmony("gwent-ai-exact-history-copy");
                    harmony.Patch(AccessTools.Method(typeof(CardTargetingHistoryEntry), nameof(CardTargetingHistoryEntry.Copy),
                                      new[] { typeof(AHistoryEntry), typeof(GameController) }),
                                  prefix: new HarmonyMethod(typeof(HistoryCopyExact), nameof(CopyPrefix)));
                    s_Installed = true;
                }
            }
            s_Depth++;
            return new Scope(Thread.CurrentThread.ManagedThreadId);
        }

        private static bool CopyPrefix(CardTargetingHistoryEntry __instance, AHistoryEntry __0, GameController __1)
        {
            if (s_Depth == 0) return true;
            CardTargetingHistoryEntry source = __0 as CardTargetingHistoryEntry;
            __instance.PlayerID = source.PlayerID;
            __instance.Source = __1.CardManager.GetCard(source.Source.Id);
            __instance.Targets.MapReferences(source.Targets, __1);
            return false;
        }

        private sealed class Scope : IDisposable
        {
            private readonly int m_Thread;
            private bool m_Disposed;
            public Scope(int thread) { m_Thread = thread; }
            public void Dispose()
            {
                if (m_Disposed) return;
                if (Thread.CurrentThread.ManagedThreadId != m_Thread)
                {
                    throw new InvalidOperationException("Exact history-copy scope must end on its owning thread");
                }
                s_Depth--;
                m_Disposed = true;
            }
        }
    }
}

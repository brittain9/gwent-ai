using System;
using System.IO;
using System.Reflection;
using System.Threading;
using GwentGameplay;
using HarmonyLib;

namespace GwentAI
{
    internal static class FileLogBuffering
    {
        private static int s_InnerBufferSize;
        private static volatile bool s_Enabled;

        internal static void Install(HarmonyLib.Harmony harmony)
        {
            Type logger = typeof(FileLogger);
            MethodInfo flush = AccessTools.DeclaredMethod(logger, "Flush", new[] { typeof(bool) });
            MethodInfo snapshot = AccessTools.DeclaredMethod(logger, nameof(FileLogger.GetLogFilePath), Type.EmptyTypes);
            MethodInfo dispose = AccessTools.DeclaredMethod(logger, nameof(FileLogger.Dispose), Type.EmptyTypes);
            FieldInfo capacity = AccessTools.DeclaredField(logger, "INNER_BUFFER_SIZE");
            if (flush == null || snapshot == null || dispose == null || capacity == null)
                throw new InvalidOperationException("FileLogger's buffering methods or threshold have changed.");
            s_InnerBufferSize = (int)capacity.GetRawConstantValue();

            Type patch = typeof(FileLogBuffering);
            var enter = new HarmonyMethod(patch, nameof(EnterWriterLock));
            var exit = new HarmonyMethod(patch, nameof(ExitWriterLock));
            var flushPrefix = new HarmonyMethod(patch, nameof(PrepareFlush));
            // Keep close/copy/reopen and disposal atomic with respect to flushes.
            harmony.Patch(snapshot, prefix: enter, finalizer: exit);
            harmony.Patch(dispose, prefix: enter, finalizer: exit);
            harmony.Patch(flush, prefix: flushPrefix, finalizer: exit);
            // A partial install leaves all prefixes operating in stock mode.
            s_Enabled = true;
        }

        private static void EnterWriterLock(object ____syncLock, out object __state)
        {
            __state = null;
            if (!s_Enabled)
                return;

            Monitor.Enter(____syncLock);
            __state = ____syncLock;
        }

        private static bool PrepareFlush(bool force, object ____syncLock, ref int ___m_BufferedDataSize,
            ref StreamWriter ___m_LogWriter, out object __state)
        {
            EnterWriterLock(____syncLock, out __state);
            if (__state == null)
                return true;

            if (!force && ___m_BufferedDataSize < s_InnerBufferSize)
                return false;

            // Keep the stock drain, line formatting and final flush. Buffer the
            // lines within that drain, including on the writer a report reopens.
            StreamWriter writer = ___m_LogWriter;
            if (writer != null && writer.AutoFlush)
                writer.AutoFlush = false;
            return true;
        }

        private static void ExitWriterLock(object __state)
        {
            if (__state != null)
                Monitor.Exit(__state);
        }
    }
}

using System;
using GwentAI.Native;

namespace GwentAI.Practice
{
    // GWENT_NATIVE_WORKER=1 (stage D, the search design): the
    // search worker rebuilds the live game in the native engine (NativeReplica) and searches it
    // with st_search. A worker-process flag: the process that plays the game (the client, the
    // bench host) never sees it. Off by default; off, the worker is the managed worker.
    public static class NativeWorker
    {
        public const string Variable = "GWENT_NATIVE_WORKER";

        public static bool On => Environment.GetEnvironmentVariable(Variable) == "1";

        // The settings the flag needs and the worker lacks, or null: the native search runs under
        // GWENT_NATIVE=1 and GWENT_NATIVE_SEARCH=1.
        public static string Problem()
        {
            return On && !(NativeEngine.On && NativeEngine.SearchOn)
                ? $"{Variable}=1 needs {NativeEngine.Variable}=1 and {NativeEngine.SearchVariable}=1 in the worker's environment"
                : null;
        }
    }
}

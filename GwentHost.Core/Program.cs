using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using GwentAI.Sim;
using GwentGameplay;
using RedTools;

namespace GwentHost
{
    // The headless .NET 10 host: runs the client's own rules engine without
    // Unity, Wine or rendering.
    //
    //   dotnet dist/host-core/GwentHost.Core.dll --client DIR --worker [--model DIR] [--port P] [--worlds W] [--iters I] [--memory-limit MB]
    //
    // serves neural ONNX searches for local games. Port 0 picks a free port,
    // logged as "listening PORT". Over the memory limit the worker exits with code 3.
    //
    //   dotnet dist/host-core/GwentHost.Core.dll --client DIR --validate-decks DECK.json...
    //
    // checks deck files (DeckSpec JSON) with the engine's own deck validator
    // and exits 1 if any is not legal.
    public static class Program
    {
        public static int Main(string[] args)
        {
            string client = null, modelDir = null;
            List<string> decks = null;
            bool worker = false;
            int worlds = V2.V2SearchWorker.DefaultWorlds;
            int iterations = V2.V2SearchWorker.DefaultIterations;
            int port = 0;
            long memoryLimitMB = 0;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--client": client = args[++i]; break;
                    case "--loader": i++; break; // accepted for compatibility; HarmonyX ships with the host
                    case "--validate-decks": decks = new List<string>(); break;
                    case "--worker":
                    case "--v2-worker": worker = true; break;
                    case "--model":
                    case "--v2-model": modelDir = args[++i]; break;
                    case "--worlds": worlds = int.Parse(args[++i]); break;
                    case "--iters": iterations = int.Parse(args[++i]); break;
                    case "--port": port = int.Parse(args[++i]); break;
                    case "--memory-limit": memoryLimitMB = long.Parse(args[++i]); break;
                    default:
                        if (decks == null)
                        {
                            Console.Error.WriteLine($"GwentHost.Core: unknown argument {args[i]}");
                            return 2;
                        }
                        decks.Add(args[i]);
                        break;
                }
            }
            if (worker && decks != null)
            {
                Console.Error.WriteLine("GwentHost.Core: --worker cannot be combined with --validate-decks");
                return 2;
            }
            if (client == null || (decks == null && !worker))
            {
                Console.Error.WriteLine("usage: dotnet GwentHost.Core.dll --client DIR (--worker [--model DIR] [--port P] [--worlds W] [--iters I] [--memory-limit MB] | --validate-decks DECK.json...)");
                return 2;
            }
            int prepared = Host.Prepare(client);
            if (prepared != 0)
            {
                return prepared;
            }
            if (worker)
            {
                return V2.V2SearchWorker.Run(client, modelDir, port, worlds, iterations, memoryLimitMB);
            }
            return DeckCheck.Run(client, decks);
        }
    }

    // The host's startup and engine loader.
    public static class Host
    {
        public static int Prepare(string client)
        {
            // Tiered PGO makes the JIT bypass Harmony patches (see GwentHost.Core.csproj);
            // the host's runtimeconfig turns it off.
            if (Environment.GetEnvironmentVariable("DOTNET_TieredPGO") == "1" || Environment.GetEnvironmentVariable("COMPlus_TieredPGO") == "1")
            {
                Console.Error.WriteLine("GwentHost.Core: unset DOTNET_TieredPGO; tiered PGO lets the JIT bypass the host's patches");
                return 2;
            }
            EngineLoader.Install(Path.Combine(client, "Gwent_Data/Managed"));
            // SharpZipLib reads entry names in code page 437.
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            return 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static GameSharedData Engine(string client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger)
        {
            GwentAI.Search.CardRoles.Initialize(client);
            harmony = new HarmonyLib.Harmony("gwent-host");
            GwentAI.Sim.UshortSafeIndexOf.Install(harmony);
            UnitySort.Install(harmony);
            StockAiPatches.Apply(harmony);
            MoveLog.Install(harmony);
            AnswerLog.Install(harmony);
            VirtualClock.Install(harmony);
            GwentAI.Search.SearchPatches.Install(harmony);
            HostPatches.Install(harmony);
            if (EnginePatches.Enabled)
            {
                EnginePatches.Install(harmony);
            }
            logger = new RedLogger.ConsoleLogger();
            if (Environment.GetEnvironmentVariable("GWENT_HOST_DEBUG_LOG") != "1")
            {
                logger = new QuietLogger(logger);
            }
            ClientAssets assets = new ClientAssets(client);
            GwentSettings.Initialize(assets);
            return GameSharedData.Create(assets, logger);
        }
    }
}

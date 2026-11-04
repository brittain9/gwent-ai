using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using GwentAI.Practice;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using Newtonsoft.Json.Linq;
using static GwentHost.BeliefDumps;

namespace GwentHost
{
    // `--self-test placement-dump`: the row a play went into, as the engine had it. It replays recorded games to their end
    // (Replica) and, as each play to a row is applied, writes the row's units before the card goes in, left to right, by the
    // client's DebugName (the name the move text carries). the placement diagnostics reads the file in place of the rows it
    // would rebuild from the plays, which cannot follow a unit that died, moved or was summoned. One JSON line per play:
    //
    //   {"game":"example.json","i":12,"units":["Gamma","Delta"]}
    //
    // `i` is the play's index in the game's moves. A game that replayed to its end is followed by its own line,
    // {"game":"...","moves":103}; a game that did not has no line and no plays in the file. Environment:
    //   PLACEMENT_GAMES  game records: data/human-games[:...] (directories of Practice or recorded games)
    //   PLACEMENT_BENCH  bench directories: a/slots-noloss-x1[:...] (spec.json for the decks, results.jsonl for the moves)
    //   PLACEMENT_OUT    the output file
    internal static class PlacementDump
    {
        public static int Run(string client)
        {
            GameSharedData shared = Host.Engine(client, out HarmonyLib.Harmony harmony, out RedLogger.IRedLogger logger);
            string output = Env("PLACEMENT_OUT");
            List<PositionSpec> games = new List<PositionSpec>();
            string records = Environment.GetEnvironmentVariable("PLACEMENT_GAMES");
            if (!string.IsNullOrEmpty(records))
            {
                // Plays gives a position per play, all of one game sharing its moves: one spec per game.
                games.AddRange(Plays(records, null).GroupBy(spec => spec.Folder + "/" + spec.File).Select(group => group.First()));
            }
            string benches = Environment.GetEnvironmentVariable("PLACEMENT_BENCH");
            if (!string.IsNullOrEmpty(benches))
            {
                foreach (string bench in benches.Split(':'))
                {
                    games.AddRange(BenchGames(bench));
                }
            }
            List<string> lines = new List<string>();
            int played = 0, unplayed = 0;
            foreach (PositionSpec spec in games)
            {
                int applied = 0;
                List<string> rows = new List<string>();
                using (Replica replica = new Replica(shared, logger, spec.Seed, spec.Starting, spec.P1, spec.P2, spec.Moves))
                {
                    Action<Move> record = move =>
                    {
                        if (move.Kind == EMoveKind.Play && IsRow(move.Position.Location))
                        {
                            Location row = replica.Game.CardManager.BoardManager.GetLocation(move.Position.PlayerId, move.Position.Location);
                            List<string> units = new List<string>();
                            for (int i = 0; i < row.NumCards; i++)
                            {
                                units.Add(row.GetCard(i).Template.DebugName);
                            }
                            rows.Add("{\"game\":" + Str(spec.File) + ",\"i\":" + I(applied) + ",\"units\":" + Arr(units.Select(Str)) + "}");
                        }
                        applied++;
                    };
                    MoveLog.Applied += record;
                    // No mulligan request is open once the last move is applied: this runs the game to its end.
                    replica.Reach(EPlayerId.P1, ERequestType.Mulligan, out string error);
                    MoveLog.Applied -= record;
                    if (applied != spec.Moves.Count)
                    {
                        unplayed++;
                        Console.WriteLine($"placement-dump {spec.File}: {applied} of {spec.Moves.Count} moves replayed ({error})");
                        continue;
                    }
                }
                lines.AddRange(rows);
                lines.Add("{\"game\":" + Str(spec.File) + ",\"moves\":" + I(applied) + "}");
                played++;
            }
            File.WriteAllText(output, string.Join("\n", lines.ToArray()) + "\n");
            Console.WriteLine($"placement-dump: {played} of {games.Count} games replayed ({unplayed} not), {lines.Count - played} plays to a row to {output}");
            return played > 0 && unplayed == 0 ? 0 : 1;
        }

        private static bool IsRow(ELocation location)
        {
            return location == ELocation.Melee || location == ELocation.Ranged || location == ELocation.Siege;
        }

        // The finished games of a bench directory, from its spec (seed, starting player and decks) and its results (moves).
        private static IEnumerable<PositionSpec> BenchGames(string directory)
        {
            JObject spec = JObject.Parse(File.ReadAllText(Path.Combine(directory, "spec.json")));
            Dictionary<string, JToken> matches = spec["matches"].ToDictionary(match => (string)match["id"]);
            foreach (string line in File.ReadAllLines(Path.Combine(directory, "results.jsonl")))
            {
                JObject row = JObject.Parse(line);
                if ((string)row["status"] != "ok" || row["moves"] == null)
                {
                    continue;
                }
                JToken match = matches[(string)row["id"]];
                yield return new PositionSpec
                {
                    File = (string)row["id"],
                    Folder = directory,
                    Seed = (int)match["seed"],
                    Starting = (string)match["starting"],
                    P1 = match["p1"]["deck"].ToObject<DeckSpec>(),
                    P2 = match["p2"]["deck"].ToObject<DeckSpec>(),
                    Moves = row["moves"].Select(move => (string)move["move"]).ToList(),
                };
            }
        }
    }
}

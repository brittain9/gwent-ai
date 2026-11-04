using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace GwentAI.Practice
{
    // The local ladder against the rivals (Rivals; the client integration):
    // the human's rating, the record against each rival, streaks, the
    // achievements earned and one entry per finished game, kept in one JSON
    // file (GWENT_AI_RIVALS_LEDGER, .runtime/playtest/rivals.json; not
    // committed: the game records carry `rival` and `rating`, so the ladder
    // can be rebuilt from them).
    //
    // The rating is Elo with K = 24 from 1500, against each rival's fixed
    // rating (its tier's, Rivals.TierRatings), rounded to whole points per
    // game. A draw scores half and ends both streaks. A game left without a
    // result changes nothing.
    //
    // This class decides only: PracticeRivals reads the finished game into
    // Facts and shows what Apply returns, so the rules are tested without
    // the client (GwentAI.Tests/RivalsTests).
    public sealed class RivalLedger
    {
        public const int Schema = 1;
        public const int StartRating = 1500;
        public const int K = 24;

        public enum Result
        {
            Win,
            Loss,
            Draw,
        }

        // A finished rival game, from the human's seat.
        public sealed class Facts
        {
            public int Seed;
            public DateTime Time;
            public Result Result;
            public string HumanFaction;
            public string AiFaction;
            public string AiDeck;
            // The finished rounds in order.
            public List<Round> Rounds = new List<Round>();
            // The human played a gold card (the leader is not one).
            public bool Gold;
        }

        public sealed class Round
        {
            public Result Result;
            public int Human;
            public int Ai;
            // The cards the human played from hand in the round (the leader is not one).
            public int Plays;
        }

        // Games, results and streaks: +n is n wins in a row, -n n losses.
        public sealed class Tally
        {
            [JsonProperty("games")] public int Games;
            [JsonProperty("wins")] public int Wins;
            [JsonProperty("losses")] public int Losses;
            [JsonProperty("draws")] public int Draws;
            [JsonProperty("streak")] public int Streak;
            [JsonProperty("best_streak")] public int BestStreak;

            public void Add(Result result)
            {
                Games++;
                switch (result)
                {
                    case Result.Win:
                        Wins++;
                        Streak = Streak > 0 ? Streak + 1 : 1;
                        break;
                    case Result.Loss:
                        Losses++;
                        Streak = Streak < 0 ? Streak - 1 : -1;
                        break;
                    default:
                        Draws++;
                        Streak = 0;
                        break;
                }
                BestStreak = Math.Max(BestStreak, Streak);
            }
        }

        public sealed class SeasonInfo
        {
            [JsonProperty("number")] public int Number = 1;
            // The UTC date of the season's first game.
            [JsonProperty("started")] public string Started;
        }

        // A rival as the roster describes it (refreshed from Rivals.Roster at
        // every load), and the human's record against it.
        public sealed class RivalRecord
        {
            [JsonProperty("id")] public string Id;
            [JsonProperty("name")] public string Name;
            [JsonProperty("who")] public string Who;
            [JsonProperty("faction")] public string Faction;
            [JsonProperty("archetypes")] public string[] Archetypes;
            [JsonProperty("personality")] public string Personality;
            [JsonProperty("level")] public int Level;
            [JsonProperty("tier")] public string Tier;
            [JsonProperty("rating")] public int Rating;
            [JsonProperty("record")] public Tally Record = new Tally();
            [JsonProperty("last_result")] public string LastResult;
            [JsonProperty("last_played")] public string LastPlayed;
        }

        public sealed class AchievementRecord
        {
            [JsonProperty("id")] public string Id;
            [JsonProperty("name")] public string Name;
            [JsonProperty("description")] public string Description;
            // When it was earned (UTC), in which game and against whom; null until then.
            [JsonProperty("earned")] public string Earned;
            [JsonProperty("seed")] public int? Seed;
            [JsonProperty("rival")] public string Rival;
        }

        public sealed class RoundEntry
        {
            [JsonProperty("result")] public string Result;
            [JsonProperty("human")] public int Human;
            [JsonProperty("ai")] public int Ai;
            [JsonProperty("plays")] public int Plays;
        }

        public sealed class GameEntry
        {
            [JsonProperty("time")] public string Time;
            // The game's seed: its record is <started>-<seed>.json.
            [JsonProperty("seed")] public int Seed;
            [JsonProperty("rival")] public string Rival;
            [JsonProperty("rival_rating")] public int RivalRating;
            [JsonProperty("result")] public string Result;
            [JsonProperty("before")] public int Before;
            [JsonProperty("after")] public int After;
            [JsonProperty("delta")] public int Delta;
            [JsonProperty("human_faction")] public string HumanFaction;
            [JsonProperty("ai_faction")] public string AiFaction;
            [JsonProperty("ai_deck")] public string AiDeck;
            [JsonProperty("rounds")] public List<RoundEntry> Rounds = new List<RoundEntry>();
            [JsonProperty("gold")] public bool Gold;
            [JsonProperty("achievements")] public List<string> Achievements = new List<string>();
        }

        // ---- The file ----

        [JsonProperty("schema")] public int Version = Schema;
        [JsonProperty("season")] public SeasonInfo Season = new SeasonInfo();
        [JsonProperty("rating")] public int Rating = StartRating;
        [JsonProperty("peak")] public int Peak = StartRating;
        [JsonProperty("start_rating")] public int Start = StartRating;
        // The K this build counts with (Sync sets it), for the trophy page.
        [JsonProperty("k")] public int Factor = K;
        [JsonProperty("totals")] public Tally Totals = new Tally();
        [JsonProperty("rivals")] public List<RivalRecord> Standings = new List<RivalRecord>();
        [JsonProperty("achievements")] public List<AchievementRecord> Achievements = new List<AchievementRecord>();
        [JsonProperty("games")] public List<GameEntry> Games = new List<GameEntry>();

        private static readonly JsonSerializerSettings Json = new JsonSerializerSettings
        {
            // Times stay text, as written.
            DateParseHandling = DateParseHandling.None,
            ObjectCreationHandling = ObjectCreationHandling.Replace,
        };

        // A new season starting on `now`'s date, with every rival and achievement listed.
        public static RivalLedger Fresh(DateTime now, IList<Rivals.Rival> roster)
        {
            RivalLedger ledger = new RivalLedger();
            ledger.Season.Started = now.ToUniversalTime().ToString("yyyy-MM-dd");
            ledger.Sync(roster);
            return ledger;
        }

        public static RivalLedger Parse(string json, IList<Rivals.Rival> roster)
        {
            RivalLedger ledger = JsonConvert.DeserializeObject<RivalLedger>(json, Json);
            if (ledger == null)
            {
                throw new InvalidDataException("the ledger is empty");
            }
            if (ledger.Version != Schema)
            {
                throw new InvalidDataException($"ledger schema {ledger.Version}, this build reads {Schema}");
            }
            ledger.Sync(roster);
            return ledger;
        }

        public string ToJson()
        {
            return JsonConvert.SerializeObject(this, Formatting.Indented, Json);
        }

        // The ledger at `path`: a new season when there is none. One that
        // cannot be read is kept beside it (never overwritten), and the
        // ladder comes back from Save's copies: <path>.tmp (a save cut off
        // after it was written), else <path>.bak (the file before the last
        // save); a new season starts only when neither reads.
        public static RivalLedger Load(string path, DateTime now, IList<Rivals.Rival> roster, Action<string> log)
        {
            if (!File.Exists(path))
            {
                return Fresh(now, roster);
            }
            try
            {
                return Parse(File.ReadAllText(path), roster);
            }
            catch (Exception ex) when (Unreadable(ex))
            {
                string aside = path + ".unreadable-" + now.ToUniversalTime().ToString("yyyyMMdd-HHmmss");
                File.Move(path, aside);
                foreach (string copy in new[] { path + ".tmp", path + ".bak" })
                {
                    RivalLedger restored = TryRead(copy, roster);
                    if (restored != null)
                    {
                        log($"Rivals: the ledger {path} could not be read ({ex.Message}); it is kept as {aside}, and the ladder restored from {copy}");
                        return restored;
                    }
                }
                log($"Rivals: the ledger {path} could not be read ({ex.Message}); it is kept as {aside} and a new season starts");
                return Fresh(now, roster);
            }
        }

        private static bool Unreadable(Exception ex)
        {
            return ex is JsonException || ex is InvalidDataException;
        }

        // The ledger in `path`, or null when there is none or it does not read.
        private static RivalLedger TryRead(string path, IList<Rivals.Rival> roster)
        {
            if (!File.Exists(path))
            {
                return null;
            }
            try
            {
                return Parse(File.ReadAllText(path), roster);
            }
            catch (Exception ex) when (Unreadable(ex))
            {
                return null;
            }
        }

        // Written whole beside the file first, then copied over it; the
        // previous file stays as <path>.bak. Plain copies, which the client's
        // runtime under Wine does as any other.
        public void Save(string path)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            string temp = path + ".tmp";
            File.WriteAllText(temp, ToJson());
            if (File.Exists(path))
            {
                File.Copy(path, path + ".bak", true);
            }
            File.Copy(temp, path, true);
            File.Delete(temp);
        }

        // Every roster rival and achievement has its entry, with the roster's
        // description; entries the roster no longer has stay as they were.
        private void Sync(IList<Rivals.Rival> roster)
        {
            Factor = K;
            foreach (Rivals.Rival rival in roster)
            {
                RivalRecord entry = Entry(rival.Id);
                entry.Name = rival.Name;
                entry.Who = rival.Who;
                entry.Faction = rival.Faction;
                entry.Archetypes = rival.Archetypes;
                entry.Personality = rival.Personality;
                entry.Level = rival.Level;
                entry.Tier = rival.Tier;
                entry.Rating = rival.Rating;
            }
            foreach (Achievement achievement in AchievementList)
            {
                AchievementRecord entry = Achievements.FirstOrDefault(earned => earned.Id == achievement.Id);
                if (entry == null)
                {
                    entry = new AchievementRecord { Id = achievement.Id };
                    Achievements.Add(entry);
                }
                entry.Name = achievement.Name;
                entry.Description = achievement.Description;
            }
        }

        private RivalRecord Entry(string id)
        {
            RivalRecord entry = Standings.FirstOrDefault(rival => rival.Id == id);
            if (entry == null)
            {
                entry = new RivalRecord { Id = id };
                Standings.Add(entry);
            }
            return entry;
        }

        // The human's standing against a rival, or null for an id never listed.
        public RivalRecord Standing(string id)
        {
            return Standings.FirstOrDefault(rival => rival.Id == id);
        }

        // The previous game's rival, or null.
        public string LastRival => Games.Count == 0 ? null : Games[Games.Count - 1].Rival;

        // The rivals the human has played.
        public HashSet<string> Met => new HashSet<string>(Standings.Where(rival => rival.Record.Games > 0).Select(rival => rival.Id));

        // ---- Elo ----

        public static double Expected(int rating, int opponent)
        {
            return 1 / (1 + Math.Pow(10, (opponent - rating) / 400.0));
        }

        public static int Change(int rating, int opponent, double score)
        {
            return (int)Math.Round(K * (score - Expected(rating, opponent)), MidpointRounding.AwayFromZero);
        }

        public static double Score(Result result)
        {
            return result == Result.Win ? 1 : result == Result.Loss ? 0 : 0.5;
        }

        // ---- A finished game ----

        // What one game changed, for the toasts and the game record.
        public sealed class Report
        {
            public string Rival;
            public string RivalName;
            public int RivalRating;
            public int Before;
            public int After;
            public int Delta;
            public Tally Against;
            public List<AchievementRecord> Earned = new List<AchievementRecord>();

            // "Rating 1532 (+12). OxenfurtBard: you lead 3-2, streak 2"
            public string Headline()
            {
                string score = $"{Against.Wins}-{Against.Losses}" + (Against.Draws == 0 ? "" : Against.Draws == 1 ? " (1 draw)" : $" ({Against.Draws} draws)");
                string standing = Against.Wins > Against.Losses ? "you lead " + score : Against.Wins < Against.Losses ? "you trail " + score : "level " + score;
                string streak = Against.Streak >= 2 ? $", streak {Against.Streak}" : Against.Streak <= -2 ? $", lost {-Against.Streak} in a row" : "";
                return $"Rating {After} ({(Delta >= 0 ? "+" : "")}{Delta}). {RivalName}: {standing}{streak}";
            }

            // The headline, then the achievements earned in one line: the
            // client shows one notification at a time, so two at most.
            public List<string> Toasts()
            {
                List<string> toasts = new List<string> { Headline() };
                if (Earned.Count == 1)
                {
                    toasts.Add($"Achievement: {Earned[0].Name}. {Earned[0].Description}");
                }
                else if (Earned.Count > 1)
                {
                    string[] names = Earned.Select(earned => earned.Name).ToArray();
                    toasts.Add($"Achievements: {string.Join(", ", names, 0, names.Length - 1)} and {names[names.Length - 1]}");
                }
                return toasts;
            }
        }

        // Counts a finished game against `rival` and returns what changed.
        // open: the rivals the AI's decks can seat (a faction the installed
        // decks lack has no rival to beat), for "Undisputed".
        public Report Apply(Rivals.Rival rival, Facts game, IList<Rivals.Rival> open)
        {
            RivalRecord against = Entry(rival.Id);
            Result? previous = Parse(against.LastResult);
            int before = Rating;
            int delta = Change(before, rival.Rating, Score(game.Result));
            Rating = before + delta;
            Peak = Math.Max(Peak, Rating);
            string time = game.Time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
            if (Season.Started == null)
            {
                Season.Started = time.Substring(0, 10);
            }
            Totals.Add(game.Result);
            against.Record.Add(game.Result);
            against.LastResult = Name(game.Result);
            against.LastPlayed = time;
            Context context = new Context
            {
                Game = game,
                Totals = Totals,
                Against = against.Record,
                Previous = previous,
                EveryRivalBeaten = open.All(member => (Standing(member.Id)?.Record.Wins ?? 0) > 0),
            };
            Report report = new Report
            {
                Rival = rival.Id,
                RivalName = rival.Name,
                RivalRating = rival.Rating,
                Before = before,
                After = Rating,
                Delta = delta,
                Against = against.Record,
            };
            foreach (Achievement achievement in AchievementList)
            {
                AchievementRecord entry = Achievements.First(earned => earned.Id == achievement.Id);
                if (entry.Earned == null && achievement.Rule(context))
                {
                    entry.Earned = time;
                    entry.Seed = game.Seed;
                    entry.Rival = rival.Id;
                    report.Earned.Add(entry);
                }
            }
            Games.Add(new GameEntry
            {
                Time = time,
                Seed = game.Seed,
                Rival = rival.Id,
                RivalRating = rival.Rating,
                Result = Name(game.Result),
                Before = before,
                After = Rating,
                Delta = delta,
                HumanFaction = game.HumanFaction,
                AiFaction = game.AiFaction,
                AiDeck = game.AiDeck,
                Rounds = game.Rounds.Select(round => new RoundEntry { Result = Name(round.Result), Human = round.Human, Ai = round.Ai, Plays = round.Plays }).ToList(),
                Gold = game.Gold,
                Achievements = report.Earned.Select(earned => earned.Id).ToList(),
            });
            return report;
        }

        public static string Name(Result result)
        {
            return result == Result.Win ? "win" : result == Result.Loss ? "loss" : "draw";
        }

        private static Result? Parse(string result)
        {
            return result == "win" ? Result.Win : result == "loss" ? Result.Loss : result == "draw" ? Result.Draw : (Result?)null;
        }

        // ---- Achievements ----

        // The state an achievement's rule reads, after the game is counted.
        public sealed class Context
        {
            public Facts Game;
            public Tally Totals;
            public Tally Against;
            // The result of the previous game against this rival; null at the first meeting.
            public Result? Previous;
            public bool EveryRivalBeaten;

            public bool Won => Game.Result == Result.Win;
        }

        public sealed class Achievement
        {
            public string Id;
            public string Name;
            public string Description;
            public Func<Context, bool> Rule;
        }

        // The names are provisional (named by hand before a release).
        private static readonly string[][] FactionWins =
        {
            new[] { "NorthernRealms", "Northern Steel", "Northern Realms" },
            new[] { "Nilfgaard", "Imperial Order", "Nilfgaard" },
            new[] { "Monsters", "Monster Mash", "Monsters" },
            new[] { "Scoiatael", "Forest Ambush", "Scoia'tael" },
            new[] { "Skellige", "Island Fury", "Skellige" },
        };

        public static readonly Achievement[] AchievementList = new[]
        {
            new Achievement
            {
                Id = "first_win", Name = "Toss a Coin", Description = "Win your first game against a rival.",
                Rule = c => c.Won && c.Totals.Wins == 1,
            },
        }.Concat(FactionWins.Select(faction => new Achievement
        {
            Id = "win_" + faction[0].ToLowerInvariant(), Name = faction[1], Description = $"Win a rival game with {faction[2]}.",
            Rule = c => c.Won && c.Game.HumanFaction == faction[0],
        })).Concat(new[]
        {
            new Achievement
            {
                Id = "one_point", Name = "By a Whisker", Description = "Win the deciding round by exactly one point.",
                Rule = c => c.Won && c.Game.Rounds.Count > 0 && c.Game.Rounds[c.Game.Rounds.Count - 1].Human - c.Game.Rounds[c.Game.Rounds.Count - 1].Ai == 1,
            },
            new Achievement
            {
                Id = "comeback", Name = "Back from the Brink", Description = "Win after losing round 1.",
                Rule = c => c.Won && c.Game.Rounds.Count > 0 && c.Game.Rounds[0].Result == Result.Loss,
            },
            new Achievement
            {
                Id = "single_card_round", Name = "One Is Enough", Description = "Win a round in which you played a single card.",
                Rule = c => c.Game.Rounds.Any(round => round.Result == Result.Win && round.Plays == 1),
            },
            new Achievement
            {
                Id = "no_gold", Name = "Bronze Heart", Description = "Win without playing a gold card (your leader does not count).",
                Rule = c => c.Won && !c.Game.Gold,
            },
            new Achievement
            {
                Id = "three_in_a_row", Name = "Hat Trick", Description = "Win three rival games in a row.",
                Rule = c => c.Totals.Streak >= 3,
            },
            new Achievement
            {
                Id = "five_in_a_row", Name = "Unstoppable", Description = "Win five rival games in a row.",
                Rule = c => c.Totals.Streak >= 5,
            },
            new Achievement
            {
                Id = "revenge", Name = "Sweet Revenge", Description = "Beat a rival who beat you the last time you met.",
                Rule = c => c.Won && c.Previous == Result.Loss,
            },
            new Achievement
            {
                Id = "beat_every_rival", Name = "Undisputed", Description = "Beat every rival you can meet at least once.",
                Rule = c => c.EveryRivalBeaten,
            },
            new Achievement
            {
                Id = "old_rivals", Name = "Old Rivals", Description = "Play ten games against the same rival.",
                Rule = c => c.Against.Games >= 10,
            },
        }).ToArray();
    }
}

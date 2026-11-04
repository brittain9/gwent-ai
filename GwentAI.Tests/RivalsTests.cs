using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GwentAI.Practice;
using Newtonsoft.Json.Linq;
using Xunit;
using Result = GwentAI.Practice.RivalLedger.Result;

namespace GwentAI.Tests
{
    // Rivals (the client integration): the roster, the choice of a game's
    // rival, its fixed look, and the ladder (RivalLedger): Elo, streaks,
    // achievements and the ledger file. The look's ids are synthetic: the
    // real catalogue is read from the client at runtime.
    public class RivalsTests
    {
        private static readonly string[] Factions = { "NorthernRealms", "Nilfgaard", "Monsters", "Scoiatael", "Skellige" };
        private static readonly DateTime Noon = new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc);

        private static Rivals.Rival Bard => Rivals.Find("oxenfurt-bard");
        private static Rivals.Rival Mason => Rivals.Find("mahakam-mason");

        // ---- The roster ----

        [Fact]
        public void EveryRivalHasAUniqueIdAndAHandleTheClientShows()
        {
            Assert.Equal(Rivals.Roster.Length, Rivals.Roster.Select(rival => rival.Id).Distinct().Count());
            Assert.Equal(Rivals.Roster.Length, Rivals.Roster.Select(rival => rival.Name.ToLowerInvariant()).Distinct().Count());
            // Profiles' handle rules: ASCII, 4 to 16 characters, nothing that reads as staff.
            string[] forbidden = { "gog", "cdpr", "projekt", "gwent", "official", "admin", "mod", "staff", "support" };
            foreach (Rivals.Rival rival in Rivals.Roster)
            {
                Assert.Matches(new Regex("^[A-Za-z0-9_-]{4,16}$"), rival.Name);
                Assert.DoesNotContain(forbidden, token => rival.Name.ToLowerInvariant().Contains(token));
                Assert.False(string.IsNullOrEmpty(rival.Who), rival.Id);
                Assert.InRange(rival.Level, 1, 100);
                Assert.True(Rivals.TierRatings.ContainsKey(rival.Tier), rival.Id);
                Assert.NotEmpty(rival.Archetypes);
            }
        }

        // A rival holds one of the personality system's profiles, the same in
        // every game; it sets no persona or pause of its own. Pins the roster
        // to Personality's table: a renamed profile fails here, not in a game.
        [Fact]
        public void EveryRivalHoldsAPersonalityAndEveryPersonalityHasRivals()
        {
            Assert.Equal(Personality.Names, Rivals.Personalities);
            Assert.All(Rivals.Roster, rival => Assert.Contains(rival.Personality, Rivals.Personalities));
            Assert.All(Rivals.Personalities, id => Assert.Contains(Rivals.Roster, rival => rival.Personality == id));
            // The id PracticeEmotes.Begin receives finds its profile for any seed.
            foreach (Rivals.Rival rival in Rivals.Roster)
            {
                foreach (int seed in new[] { 0, 1, 2026, int.MaxValue })
                {
                    Assert.Equal(rival.Personality, Personality.Choose(rival.Personality, seed)?.Name);
                }
            }
        }

        // A rival's look is drawn in its personality's look style, whatever
        // the seed or the emote rate (the persona fallback never applies).
        [Fact]
        public void ARivalsLookStyleIsItsPersonalitysStyle()
        {
            foreach (Rivals.Rival rival in Rivals.Roster)
            {
                Personality.Profile profile = Personality.Profiles.Single(entry => entry.Name == rival.Personality);
                Assert.Equal(profile.Look.Style, Rivals.LookStyle(rival));
                Assert.Equal(profile.Look.Style, Personality.StyleFor(rival.Personality, 7, Emotes.ChattyRate));
                Assert.Equal(profile.Look.Style, Personality.StyleFor(rival.Personality, 8, Emotes.QuietRate));
            }
        }

        [Fact]
        public void EveryFactionHasTwoRivals()
        {
            foreach (string faction in Factions)
            {
                Assert.Equal(2, Rivals.Roster.Count(rival => rival.Faction == faction));
            }
            Assert.All(Rivals.Roster, rival => Assert.Contains(rival.Faction, Factions));
        }

        // (faction, name, kind, tier) of every deck file in data/decks/roster.
        private static List<(string Faction, string Name, string Kind, string Tier)> RosterDecks()
        {
            return Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "deck-fixtures"), "*.json")
                .Select(path => JObject.Parse(File.ReadAllText(path)))
                .Select(deck => ((string)deck["faction"], (string)deck["name"], (string)deck["kind"], (string)deck["tier"]))
                .ToList();
        }

        // bench.py's tier12: the meta lists rated Tier 1, High or Low Tier 2, or Tournament.
        private static bool Tier12((string Faction, string Name, string Kind, string Tier) deck)
        {
            return deck.Kind == "meta" && new[] { "Tier 1", "High Tier 2", "Low Tier 2", "Tournament" }.Contains(deck.Tier);
        }

        [Fact]
        public void EveryRivalLikesADeckOfTheTier12SetAndPlaysOnlyItsFaction()
        {
            var decks = RosterDecks();
            Assert.True(decks.Count > 100, $"{decks.Count} deck fixtures");
            foreach (Rivals.Rival rival in Rivals.Roster)
            {
                Assert.Contains(decks.Where(Tier12), deck => rival.Prefers(deck.Faction, deck.Name));
                Assert.All(decks.Where(deck => rival.Prefers(deck.Faction, deck.Name)), deck => Assert.Equal(rival.Faction, deck.Faction));
            }
        }

        [Fact]
        public void TasteMatchesArchetypeWordsInTheDeckNameIgnoringCase()
        {
            Assert.True(Bard.Prefers("NorthernRealms", "Snapshot: Temerian Foltest"));
            Assert.True(Bard.Prefers("NorthernRealms", "variant: temerian foltest (ladder variant)"));
            Assert.False(Bard.Prefers("NorthernRealms", "Snapshot: Armor"));
            Assert.False(Bard.Prefers("Nilfgaard", "Snapshot: Temerian Foltest"));
            Assert.False(Bard.Prefers("NorthernRealms", null));
            Assert.True(Bard.Plays("NorthernRealms"));
            Assert.False(Bard.Plays("Skellige"));
        }

        // ---- The choice ----

        private static readonly HashSet<string> Nobody = new HashSet<string>();
        private static HashSet<string> Everyone => new HashSet<string>(Rivals.Roster.Select(rival => rival.Id));

        [Fact]
        public void TheSameSeedAndLadderGiveTheSameRival()
        {
            for (int seed = 0; seed < 500; seed++)
            {
                Assert.Same(Rivals.Choose(seed, Rivals.Roster, "mahakam-mason", Everyone), Rivals.Choose(seed, Rivals.Roster, "mahakam-mason", Everyone));
            }
        }

        [Fact]
        public void EveryRivalComesUpAndTheLastOneNotAgain()
        {
            Dictionary<string, int> counts = Rivals.Roster.ToDictionary(rival => rival.Id, rival => 0);
            for (int seed = 0; seed < 5000; seed++)
            {
                counts[Rivals.Choose(seed, Rivals.Roster, "oxenfurt-bard", Everyone).Id]++;
            }
            Assert.Equal(0, counts["oxenfurt-bard"]);
            // Nine rivals, uniform once all are met: about 556 each.
            Assert.All(counts.Where(entry => entry.Key != "oxenfurt-bard"), entry => Assert.InRange(entry.Value, 430, 690));
        }

        [Fact]
        public void TheLastRivalPlaysAgainWhenNoOtherCan()
        {
            Assert.Same(Bard, Rivals.Choose(3, new[] { Bard }, Bard.Id, Everyone));
            Assert.Null(Rivals.Choose(3, new Rivals.Rival[0], Bard.Id, Everyone));
        }

        [Fact]
        public void ARivalNotMetYetComesUpMoreOften()
        {
            HashSet<string> allButMason = Everyone;
            allButMason.Remove(Mason.Id);
            int mason = Enumerable.Range(0, 10000).Count(seed => Rivals.Choose(seed, Rivals.Roster, null, allButMason) == Mason);
            // Weight 3 against nine of weight 1: a quarter of the games, not a tenth.
            Assert.InRange(mason, 2200, 2800);
        }

        // ---- The look ----

        private static Profiles.Catalog Catalog(int shuffle = 0)
        {
            Random random = new Random(shuffle);
            Func<IEnumerable<ulong>, IEnumerable<ulong>> order = ids => shuffle == 0 ? ids : ids.OrderBy(_ => random.Next()).ToArray();
            return new Profiles.Catalog(order(Enumerable.Range(400, 30).Select(id => (ulong)id)), order(Enumerable.Range(300, 40).Select(id => (ulong)id).Concat(new ulong[] { 399 })),
                                        order(Enumerable.Range(200, 40).Select(id => (ulong)id).Concat(new ulong[] { 299 })), new ulong[] { 300, 301, 302, 303, 304 }, 399, 299);
        }

        [Fact]
        public void ARivalLooksTheSameInEveryGame()
        {
            foreach (Rivals.Rival rival in Rivals.Roster)
            {
                Profiles.Look look = Rivals.Look(rival, Catalog(), 30, 5, 10);
                Assert.Equal(rival.Name, look.Name);
                Assert.Equal(rival.Level, look.Level);
                Assert.Equal(look.Record(), Rivals.Look(rival, Catalog(), 30, 5, 10).Record());
                // The client's catalogue order does not move it.
                Assert.Equal(look.Record(), Rivals.Look(rival, Catalog(shuffle: 9), 30, 5, 10).Record());
            }
            // No two rivals share an avatar, in any catalogue order.
            Assert.Equal(Rivals.Roster.Length, Rivals.Looks(Catalog(), 30, 5, 10).Values.Select(look => look.AvatarId).Distinct().Count());
            Assert.Equal(Rivals.Roster.Length, Rivals.Looks(Catalog(shuffle: 4), 30, 5, 10).Values.Select(look => look.AvatarId).Distinct().Count());
        }

        // ---- Elo ----

        [Fact]
        public void EloWithK24AgainstAFixedRating()
        {
            Assert.Equal(0.5, RivalLedger.Expected(1500, 1500), 12);
            Assert.Equal(12, RivalLedger.Change(1500, 1500, 1));
            Assert.Equal(-12, RivalLedger.Change(1500, 1500, 0));
            Assert.Equal(0, RivalLedger.Change(1500, 1500, 0.5));
            // Against the practice tier's 1600: expected 0.36.
            Assert.Equal(15, RivalLedger.Change(1500, 1600, 1));
            Assert.Equal(-9, RivalLedger.Change(1500, 1600, 0));
            Assert.Equal(3, RivalLedger.Change(1500, 1600, 0.5));
            Assert.Equal(1600, Bard.Rating);
        }

        // ---- The ladder ----

        private static RivalLedger.Facts Game(Result result, int seed = 1, string faction = "Skellige", bool gold = true, params (Result Result, int Human, int Ai, int Plays)[] rounds)
        {
            if (rounds.Length == 0)
            {
                rounds = result == Result.Win
                    ? new[] { (Result.Win, 60, 50, 6), (Result.Win, 70, 40, 5) }
                    : result == Result.Loss ? new[] { (Result.Loss, 50, 60, 6), (Result.Loss, 40, 70, 5) } : new[] { (Result.Draw, 50, 50, 6) };
            }
            return new RivalLedger.Facts
            {
                Seed = seed,
                Time = Noon.AddMinutes(seed),
                Result = result,
                HumanFaction = faction,
                AiFaction = "NorthernRealms",
                AiDeck = "Snapshot: Temerian Foltest",
                Gold = gold,
                Rounds = rounds.Select(round => new RivalLedger.Round { Result = round.Result, Human = round.Human, Ai = round.Ai, Plays = round.Plays }).ToList(),
            };
        }

        private static RivalLedger Fresh() => RivalLedger.Fresh(Noon, Rivals.Roster);

        [Fact]
        public void AFreshLedgerListsEveryRivalAndAchievementAtTheStartRating()
        {
            RivalLedger ledger = Fresh();
            Assert.Equal(1500, ledger.Rating);
            Assert.Equal("2026-10-31", ledger.Season.Started);
            Assert.Equal(Rivals.Roster.Select(rival => rival.Id), ledger.Standings.Select(rival => rival.Id));
            Assert.Equal(RivalLedger.AchievementList.Select(a => a.Id), ledger.Achievements.Select(a => a.Id));
            Assert.All(ledger.Achievements, achievement => Assert.Null(achievement.Earned));
            Assert.Null(ledger.LastRival);
            Assert.Empty(ledger.Met);
        }

        [Fact]
        public void TenToFifteenAchievementsWithUniqueIds()
        {
            Assert.InRange(RivalLedger.AchievementList.Length, 10, 15);
            Assert.Equal(RivalLedger.AchievementList.Length, RivalLedger.AchievementList.Select(a => a.Id).Distinct().Count());
            Assert.All(RivalLedger.AchievementList, a => Assert.False(string.IsNullOrEmpty(a.Name) || string.IsNullOrEmpty(a.Description)));
        }

        [Fact]
        public void TheHeadlineGivesTheRatingTheHeadToHeadAndTheStreak()
        {
            RivalLedger ledger = Fresh();
            Assert.Equal("Rating 1515 (+15). OxenfurtBard: you lead 1-0", ledger.Apply(Bard, Game(Result.Win, 1), Rivals.Roster).Headline());
            Assert.Equal("Rating 1506 (-9). OxenfurtBard: level 1-1", ledger.Apply(Bard, Game(Result.Loss, 2), Rivals.Roster).Headline());
            Assert.Equal("Rating 1497 (-9). OxenfurtBard: you trail 1-2, lost 2 in a row", ledger.Apply(Bard, Game(Result.Loss, 3), Rivals.Roster).Headline());
            ledger.Apply(Bard, Game(Result.Win, 4), Rivals.Roster);
            RivalLedger.Report report = ledger.Apply(Bard, Game(Result.Win, 5), Rivals.Roster);
            Assert.Equal("Rating 1527 (+15). OxenfurtBard: you lead 3-2, streak 2", report.Headline());
            Assert.Equal(report.Before + report.Delta, report.After);
            Assert.Equal(ledger.Rating, report.After);
            RivalLedger.Report draw = ledger.Apply(Bard, Game(Result.Draw, 6), Rivals.Roster);
            Assert.Equal("Rating 1529 (+2). OxenfurtBard: you lead 3-2 (1 draw)", draw.Headline());
        }

        [Fact]
        public void StreaksCountWinsAsPlusAndLossesAsMinusAndADrawEndsThem()
        {
            RivalLedger.Tally tally = new RivalLedger.Tally();
            int[] streaks = new[] { Result.Win, Result.Win, Result.Win, Result.Loss, Result.Loss, Result.Draw, Result.Win }.Select(result =>
            {
                tally.Add(result);
                return tally.Streak;
            }).ToArray();
            Assert.Equal(new[] { 1, 2, 3, -1, -2, 0, 1 }, streaks);
            Assert.Equal(3, tally.BestStreak);
            Assert.Equal((7, 4, 2, 1), (tally.Games, tally.Wins, tally.Losses, tally.Draws));
        }

        [Fact]
        public void TheLadderRemembersTheLastRivalAndWhoWasMet()
        {
            RivalLedger ledger = Fresh();
            ledger.Apply(Bard, Game(Result.Win, 1), Rivals.Roster);
            ledger.Apply(Mason, Game(Result.Loss, 2), Rivals.Roster);
            Assert.Equal(Mason.Id, ledger.LastRival);
            Assert.Equal(new HashSet<string> { Bard.Id, Mason.Id }, ledger.Met);
            Assert.Equal(2, ledger.Totals.Games);
            Assert.Equal(1, ledger.Standing(Bard.Id).Record.Wins);
            Assert.Equal("loss", ledger.Standing(Mason.Id).LastResult);
            Assert.Equal(1515, ledger.Peak);
            RivalLedger.GameEntry last = ledger.Games.Last();
            Assert.Equal((2, "mahakam-mason", 1600, "loss", 1515, 1515 - 9), (last.Seed, last.Rival, last.RivalRating, last.Result, last.Before, last.After));
        }

        private static List<string> Earned(RivalLedger ledger, Rivals.Rival rival, RivalLedger.Facts game)
        {
            return ledger.Apply(rival, game, Rivals.Roster).Earned.Select(earned => earned.Id).ToList();
        }

        [Fact]
        public void TheFirstWinEarnsTossACoinAndItsFactionOnce()
        {
            RivalLedger ledger = Fresh();
            Assert.Empty(Earned(ledger, Mason, Game(Result.Loss, 1)));
            Assert.Equal(new[] { "first_win", "win_skellige" }, Earned(ledger, Bard, Game(Result.Win, 2, faction: "Skellige")));
            List<string> again = Earned(ledger, Mason, Game(Result.Win, 3, faction: "Skellige"));
            Assert.DoesNotContain("first_win", again);
            Assert.DoesNotContain("win_skellige", again);
            Assert.Contains("win_scoiatael", Earned(ledger, Mason, Game(Result.Win, 4, faction: "Scoiatael")));
            RivalLedger.AchievementRecord first = ledger.Achievements.First(a => a.Id == "first_win");
            Assert.Equal(("2026-10-31T12:02:00Z", 2, "oxenfurt-bard"), (first.Earned, first.Seed.Value, first.Rival));
        }

        [Fact]
        public void ACloseDecidingRoundAComebackAndALoneCard()
        {
            Assert.Contains("one_point", Earned(Fresh(), Bard, Game(Result.Win, 1, rounds: new[] { (Result.Win, 40, 30, 7), (Result.Win, 51, 50, 4) })));
            Assert.DoesNotContain("one_point", Earned(Fresh(), Bard, Game(Result.Win, 1, rounds: new[] { (Result.Win, 41, 40, 7), (Result.Win, 52, 50, 4) })));
            Assert.Contains("comeback", Earned(Fresh(), Bard, Game(Result.Win, 1, rounds: new[] { (Result.Loss, 40, 50, 7), (Result.Win, 50, 40, 4), (Result.Win, 30, 20, 3) })));
            Assert.DoesNotContain("comeback", Earned(Fresh(), Bard, Game(Result.Loss, 1, rounds: new[] { (Result.Loss, 40, 50, 7), (Result.Win, 50, 40, 4), (Result.Loss, 20, 30, 3) })));
            // A round won with one card counts even in a game lost.
            Assert.Contains("single_card_round", Earned(Fresh(), Bard, Game(Result.Loss, 1, rounds: new[] { (Result.Loss, 40, 50, 7), (Result.Win, 8, 0, 1), (Result.Loss, 20, 30, 3) })));
            Assert.DoesNotContain("single_card_round", Earned(Fresh(), Bard, Game(Result.Win, 1, rounds: new[] { (Result.Win, 40, 30, 7), (Result.Win, 50, 40, 2) })));
        }

        [Fact]
        public void AWinWithoutAGold()
        {
            Assert.Contains("no_gold", Earned(Fresh(), Bard, Game(Result.Win, 1, gold: false)));
            Assert.DoesNotContain("no_gold", Earned(Fresh(), Bard, Game(Result.Win, 1, gold: true)));
            Assert.DoesNotContain("no_gold", Earned(Fresh(), Bard, Game(Result.Loss, 1, gold: false)));
        }

        [Fact]
        public void ThreeAndFiveInARowAcrossRivals()
        {
            RivalLedger ledger = Fresh();
            Rivals.Rival[] order = Rivals.Roster.Take(5).ToArray();
            List<List<string>> earned = order.Select((rival, i) => Earned(ledger, rival, Game(Result.Win, i + 1))).ToList();
            Assert.Contains("three_in_a_row", earned[2]);
            Assert.Contains("five_in_a_row", earned[4]);
            Assert.DoesNotContain("three_in_a_row", earned[1]);
        }

        [Fact]
        public void RevengeIsAWinAgainstTheRivalWhoWonYourLastMeeting()
        {
            RivalLedger ledger = Fresh();
            Earned(ledger, Bard, Game(Result.Loss, 1));
            Assert.DoesNotContain("revenge", Earned(ledger, Mason, Game(Result.Win, 2)));
            Assert.Contains("revenge", Earned(ledger, Bard, Game(Result.Win, 3)));
        }

        // Only the rivals the AI's decks can seat count: without Skellige
        // decks, beating the other eight is enough.
        [Fact]
        public void UndisputedCountsTheRivalsTheDecksCanSeat()
        {
            RivalLedger ledger = Fresh();
            List<Rivals.Rival> open = Rivals.Roster.Where(rival => rival.Faction != "Skellige").ToList();
            for (int i = 0; i < open.Count - 1; i++)
            {
                Assert.DoesNotContain("beat_every_rival", ledger.Apply(open[i], Game(Result.Win, i + 1), open).Earned.Select(earned => earned.Id));
            }
            Assert.Contains("beat_every_rival", ledger.Apply(open[open.Count - 1], Game(Result.Win, 20), open).Earned.Select(earned => earned.Id));
        }

        [Fact]
        public void UndisputedNeedsAWinAgainstEveryRival()
        {
            RivalLedger ledger = Fresh();
            for (int i = 0; i < Rivals.Roster.Length - 1; i++)
            {
                Assert.DoesNotContain("beat_every_rival", Earned(ledger, Rivals.Roster[i], Game(Result.Win, i + 1)));
            }
            Rivals.Rival last = Rivals.Roster[Rivals.Roster.Length - 1];
            Assert.DoesNotContain("beat_every_rival", Earned(ledger, last, Game(Result.Loss, 20)));
            Assert.Contains("beat_every_rival", Earned(ledger, last, Game(Result.Win, 21)));
        }

        [Fact]
        public void OldRivalsAtTheTenthGameAgainstOne()
        {
            RivalLedger ledger = Fresh();
            for (int i = 1; i < 10; i++)
            {
                Assert.DoesNotContain("old_rivals", Earned(ledger, Mason, Game(i % 2 == 0 ? Result.Win : Result.Loss, i)));
            }
            Assert.Contains("old_rivals", Earned(ledger, Mason, Game(Result.Draw, 10)));
        }

        // The client shows one notification at a time: the headline, then
        // every achievement of the game in one.
        [Fact]
        public void TheToastsAreTheHeadlineThenTheAchievementsInOne()
        {
            RivalLedger ledger = Fresh();
            RivalLedger.Report three = ledger.Apply(Bard, Game(Result.Win, 1, faction: "Monsters", gold: false), Rivals.Roster);
            Assert.Equal(new[] { three.Headline(), "Achievements: Toss a Coin, Monster Mash and Bronze Heart" }, three.Toasts());
            RivalLedger.Report one = ledger.Apply(Mason, Game(Result.Win, 2, faction: "Skellige"), Rivals.Roster);
            Assert.Equal(new[] { one.Headline(), "Achievement: Island Fury. Win a rival game with Skellige." }, one.Toasts());
            RivalLedger.Report none = ledger.Apply(Mason, Game(Result.Loss, 3), Rivals.Roster);
            Assert.Equal(new[] { none.Headline() }, none.Toasts());
        }

        // ---- The file ----

        private static RivalLedger Played()
        {
            RivalLedger ledger = Fresh();
            ledger.Apply(Bard, Game(Result.Win, 1, rounds: new[] { (Result.Loss, 40, 50, 7), (Result.Win, 50, 49, 4), (Result.Win, 30, 20, 1) }), Rivals.Roster);
            ledger.Apply(Mason, Game(Result.Loss, 2), Rivals.Roster);
            ledger.Apply(Bard, Game(Result.Draw, 3), Rivals.Roster);
            return ledger;
        }

        [Fact]
        public void TheLedgerRoundTripsAndKeepsTimesAsText()
        {
            RivalLedger ledger = Played();
            string json = ledger.ToJson();
            RivalLedger back = RivalLedger.Parse(json, Rivals.Roster);
            Assert.Equal(json, back.ToJson());
            Assert.Equal("2026-10-31T12:01:00Z", back.Games[0].Time);
            Assert.Equal("2026-10-31T12:03:00Z", back.Standing(Bard.Id).LastPlayed);
            JObject file = JObject.Parse(json);
            Assert.Equal(1, (int)file["schema"]);
            Assert.Equal(ledger.Rating, (int)file["rating"]);
            Assert.Equal(new[] { "loss", "win", "win" }, file["games"][0]["rounds"].Select(round => (string)round["result"]));
        }

        [Fact]
        public void ALedgerFromAnOlderRosterGainsTheNewRivalsAndAchievements()
        {
            JObject file = JObject.Parse(Played().ToJson());
            ((JArray)file["rivals"]).Last.Remove();
            ((JArray)file["achievements"]).Last.Remove();
            file["rivals"][0]["name"] = "OldName";
            RivalLedger ledger = RivalLedger.Parse(file.ToString(), Rivals.Roster);
            Assert.Equal(Rivals.Roster.Length, ledger.Standings.Count);
            Assert.Equal(RivalLedger.AchievementList.Length, ledger.Achievements.Count);
            // The roster's description wins; the record stays.
            Assert.Equal(Bard.Name, ledger.Standing(Bard.Id).Name);
            Assert.Equal(2, ledger.Standing(Bard.Id).Record.Games);
        }

        [Fact]
        public void ALedgerOfAnotherSchemaIsRefused()
        {
            JObject file = JObject.Parse(Played().ToJson());
            file["schema"] = 2;
            Assert.Throws<InvalidDataException>(() => RivalLedger.Parse(file.ToString(), Rivals.Roster));
        }

        // A short season against several rivals: the ledger the trophy page's
        // test reads (the settings tests), so the page and the
        // mod agree on the file. GWENT_RIVALS_GOLDEN=<path> writes it there.
        private static RivalLedger Season()
        {
            RivalLedger ledger = Fresh();
            (string Rival, Result Result, string Faction, bool Gold, (Result, int, int, int)[] Rounds)[] games =
            {
                ("oxenfurt-bard", Result.Loss, "Skellige", true, new[] { (Result.Loss, 61, 70, 7), (Result.Loss, 40, 52, 6) }),
                ("mahakam-mason", Result.Win, "Skellige", true, new[] { (Result.Win, 70, 64, 7), (Result.Win, 55, 54, 5) }),
                ("oxenfurt-bard", Result.Win, "Skellige", true, new[] { (Result.Loss, 48, 66, 6), (Result.Win, 12, 0, 1), (Result.Win, 60, 41, 5) }),
                ("kaer-morhen-old", Result.Win, "Nilfgaard", false, new[] { (Result.Win, 77, 70, 8), (Result.Win, 66, 50, 5) }),
                ("mettina-lancer", Result.Loss, "Nilfgaard", true, new[] { (Result.Win, 70, 69, 7), (Result.Loss, 30, 58, 4), (Result.Loss, 44, 61, 4) }),
                ("undvik-shieldmaid", Result.Draw, "Monsters", true, new[] { (Result.Win, 66, 60, 7), (Result.Loss, 50, 64, 5), (Result.Draw, 38, 38, 3) }),
                ("brokilon-archer", Result.Win, "Scoiatael", true, new[] { (Result.Win, 72, 60, 8), (Result.Win, 58, 47, 5) }),
            };
            for (int i = 0; i < games.Length; i++)
            {
                ledger.Apply(Rivals.Find(games[i].Rival), Game(games[i].Result, 1000 + i, games[i].Faction, games[i].Gold, games[i].Rounds), Rivals.Roster);
            }
            return ledger;
        }

        [Fact]
        public void TheLedgerFileMatchesTheGoldenTheTrophyPageReads()
        {
            string json = Season().ToJson().Replace("\r\n", "\n");
            string write = Environment.GetEnvironmentVariable("GWENT_RIVALS_GOLDEN");
            if (!string.IsNullOrEmpty(write))
            {
                File.WriteAllText(write, json + "\n");
            }
            string golden = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "card-fixtures", "rivals-ledger-golden.json")).Replace("\r\n", "\n");
            Assert.Equal(golden.TrimEnd('\n'), json);
        }

        private static string TempDir()
        {
            string directory = Path.Combine(Path.GetTempPath(), "rivals-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }

        [Fact]
        public void SaveAndLoadKeepTheLadderAndABackup()
        {
            string directory = TempDir();
            try
            {
                string path = Path.Combine(directory, "playtest", "rivals.json");
                List<string> log = new List<string>();
                Assert.Equal(Fresh().ToJson(), RivalLedger.Load(path, Noon, Rivals.Roster, log.Add).ToJson());
                RivalLedger ledger = Played();
                ledger.Save(path);
                Assert.False(File.Exists(path + ".bak"));
                ledger.Apply(Mason, Game(Result.Win, 4), Rivals.Roster);
                ledger.Save(path);
                Assert.True(File.Exists(path + ".bak"));
                Assert.False(File.Exists(path + ".tmp"));
                Assert.Equal(ledger.ToJson(), RivalLedger.Load(path, Noon, Rivals.Roster, log.Add).ToJson());
                Assert.Equal(3, RivalLedger.Parse(File.ReadAllText(path + ".bak"), Rivals.Roster).Games.Count);
                Assert.Empty(log);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        // A cut-off save leaves the ladder in Save's copies: .tmp first,
        // then .bak; one that does not read either is passed over.
        [Fact]
        public void AnUnreadableLedgerComesBackFromTheBackup()
        {
            string directory = TempDir();
            try
            {
                string path = Path.Combine(directory, "rivals.json");
                File.WriteAllText(path, "{ not json");
                File.WriteAllText(path + ".tmp", "{ cut");
                File.WriteAllText(path + ".bak", Played().ToJson());
                List<string> log = new List<string>();
                RivalLedger ledger = RivalLedger.Load(path, Noon, Rivals.Roster, log.Add);
                Assert.Equal(Played().ToJson(), ledger.ToJson());
                Assert.True(File.Exists(Path.Combine(directory, "rivals.json.unreadable-20261031-120000")));
                Assert.Contains(log, line => line.Contains("ladder restored from " + path + ".bak"));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void AnUnreadableLedgerIsKeptAsideAndANewSeasonStarts()
        {
            string directory = TempDir();
            try
            {
                string path = Path.Combine(directory, "rivals.json");
                File.WriteAllText(path, "{ not json");
                List<string> log = new List<string>();
                RivalLedger ledger = RivalLedger.Load(path, Noon, Rivals.Roster, log.Add);
                Assert.Equal(0, ledger.Totals.Games);
                Assert.False(File.Exists(path));
                string aside = Path.Combine(directory, "rivals.json.unreadable-20261031-120000");
                Assert.Equal("{ not json", File.ReadAllText(aside));
                Assert.Contains(log, line => line.Contains(aside));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }
    }
}

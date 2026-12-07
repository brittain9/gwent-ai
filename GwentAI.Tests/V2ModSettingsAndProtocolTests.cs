using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GwentAI.Practice;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GwentAI.Tests
{
    public sealed class V2ModSettingsAndProtocolTests
    {
        private static readonly DateTime Stamp = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void V2SearchTiers_defines_six_calibrated_tiers_with_2048_default()
        {
            Assert.Equal("GWENT_V2_BUDGET", V2SearchTiers.Variable);
            Assert.Equal("2048", V2SearchTiers.DefaultName);
            Assert.Same(V2SearchTiers.Master, V2SearchTiers.Default);
            Assert.Equal(new[] { "512", "1024", "2048", "3072", "4096", "6144" }, V2SearchTiers.Names);
            Assert.Equal(
                new[] { "512 sims (Fast)", "1,024 sims (Strong)", "2,048 sims (Master)", "3,072 sims (Ultra)", "4,096 sims (Grandmaster)", "6,144 sims (Max)" },
                V2SearchTiers.Labels);

            Assert.Equal((16, 512, 16, 8, 1.0), (V2SearchTiers.Fast.Worlds, V2SearchTiers.Fast.Iterations, V2SearchTiers.Fast.MulliganWorlds, V2SearchTiers.Fast.MulliganIters, V2SearchTiers.Fast.CScale));
            Assert.Equal((16, 1024, 16, 8, 1.0), (V2SearchTiers.Strong.Worlds, V2SearchTiers.Strong.Iterations, V2SearchTiers.Strong.MulliganWorlds, V2SearchTiers.Strong.MulliganIters, V2SearchTiers.Strong.CScale));
            Assert.Equal((32, 2048, 24, 8, 1.0), (V2SearchTiers.Master.Worlds, V2SearchTiers.Master.Iterations, V2SearchTiers.Master.MulliganWorlds, V2SearchTiers.Master.MulliganIters, V2SearchTiers.Master.CScale));
            Assert.Equal((48, 3072, 24, 8, 1.0), (V2SearchTiers.Ultra.Worlds, V2SearchTiers.Ultra.Iterations, V2SearchTiers.Ultra.MulliganWorlds, V2SearchTiers.Ultra.MulliganIters, V2SearchTiers.Ultra.CScale));
            Assert.Equal((64, 4096, 24, 8, 1.0), (V2SearchTiers.Grandmaster.Worlds, V2SearchTiers.Grandmaster.Iterations, V2SearchTiers.Grandmaster.MulliganWorlds, V2SearchTiers.Grandmaster.MulliganIters, V2SearchTiers.Grandmaster.CScale));
            Assert.Equal((64, 6144, 24, 8, 1.0), (V2SearchTiers.Max.Worlds, V2SearchTiers.Max.Iterations, V2SearchTiers.Max.MulliganWorlds, V2SearchTiers.Max.MulliganIters, V2SearchTiers.Max.CScale));
        }

        [Fact]
        public void V2SearchTiers_parse_and_resolve_handle_defaults_and_validation()
        {
            Assert.Same(V2SearchTiers.Master, V2SearchTiers.Parse(null));
            Assert.Same(V2SearchTiers.Master, V2SearchTiers.Parse(""));
            Assert.Same(V2SearchTiers.Master, V2SearchTiers.Parse("   "));
            Assert.Same(V2SearchTiers.Fast, V2SearchTiers.Parse(" 512 "));
            Assert.Same(V2SearchTiers.Strong, V2SearchTiers.Parse("1024"));
            Assert.Same(V2SearchTiers.Master, V2SearchTiers.Parse("2048"));
            Assert.Same(V2SearchTiers.Ultra, V2SearchTiers.Parse("3072"));
            Assert.Same(V2SearchTiers.Grandmaster, V2SearchTiers.Parse("4096"));
            Assert.Same(V2SearchTiers.Max, V2SearchTiers.Parse("6144"));

            ArgumentException refused = Assert.Throws<ArgumentException>(() => V2SearchTiers.Parse("8192"));
            Assert.Contains("512, 1024, 2048, 3072, 4096, 6144", refused.Message);

            // Safe Resolve never throws and falls back to Master (2048).
            Assert.Same(V2SearchTiers.Master, V2SearchTiers.Resolve(null));
            Assert.Same(V2SearchTiers.Master, V2SearchTiers.Resolve("bogus"));
            Assert.Same(V2SearchTiers.Ultra, V2SearchTiers.Resolve(" 3072 "));
            Assert.Same(V2SearchTiers.Grandmaster, V2SearchTiers.Resolve("4096"));
            Assert.Same(V2SearchTiers.Max, V2SearchTiers.Resolve(" 6144 "));

            Assert.True(V2SearchTiers.IsStandardName("512"));
            Assert.True(V2SearchTiers.IsStandardName(" 2048 "));
            Assert.True(V2SearchTiers.IsStandardName("3072"));
            Assert.True(V2SearchTiers.IsStandardName("4096"));
            Assert.True(V2SearchTiers.IsStandardName("6144"));
            Assert.False(V2SearchTiers.IsStandardName(null));
            Assert.False(V2SearchTiers.IsStandardName(""));
            Assert.False(V2SearchTiers.IsStandardName("easy"));
            Assert.False(V2SearchTiers.IsStandardName("elite"));
        }

        [Theory]
        // Practice / Casual Hard & Arena tiers (PlayCard)
        [InlineData("512", null, 512, 0, false, false, 16, 512, "512")]
        [InlineData("1024", null, 1024, 0, false, false, 16, 1024, "1024")]
        [InlineData("2048", null, 2048, 0, false, false, 32, 2048, "2048")]
        [InlineData("3072", null, 3072, 0, false, false, 48, 3072, "3072")]
        [InlineData("4096", null, 4096, 0, false, false, 64, 4096, "4096")]
        [InlineData("6144", null, 6144, 0, false, false, 64, 6144, "6144")]
        // Practice / Casual Hard & Arena tiers (Mulligan)
        [InlineData("512", null, 512, 0, true, false, 16, 128, "512")]
        [InlineData("1024", null, 1024, 0, true, false, 16, 128, "1024")]
        [InlineData("2048", null, 2048, 0, true, false, 24, 192, "2048")]
        [InlineData("3072", null, 3072, 0, true, false, 24, 192, "3072")]
        [InlineData("4096", null, 4096, 0, true, false, 24, 192, "4096")]
        [InlineData("6144", null, 6144, 0, true, false, 24, 192, "6144")]
        // Practice Easy (128) & Medium (512) under Master (2048) budget
        [InlineData("2048", "easy", 128, 0, false, false, 16, 128, "easy")]
        [InlineData("2048", "easy", 128, 0, true, false, 16, 64, "easy")]
        [InlineData("2048", "medium", 512, 0, false, false, 16, 512, "medium")]
        [InlineData("2048", "medium", 512, 0, true, false, 16, 128, "medium")]
        // Ranked bands (rookie=32, club=128, veteran=256, elite=1024)
        [InlineData("2048", "rookie", 32, 0, false, true, 8, 32, "rookie")]
        [InlineData("2048", "rookie", 32, 0, true, true, 4, 8, "rookie")]
        [InlineData("2048", "club", 128, 0, false, true, 16, 128, "club")]
        [InlineData("2048", "club", 128, 0, true, true, 8, 32, "club")]
        [InlineData("2048", "veteran", 256, 0, false, true, 16, 256, "veteran")]
        [InlineData("2048", "veteran", 256, 0, true, true, 16, 64, "veteran")]
        [InlineData("2048", "elite", 1024, 0, false, true, 16, 1024, "elite")]
        [InlineData("2048", "elite", 1024, 0, true, true, 16, 128, "elite")]
        // Explicit override (e.g. self-test iterations: 16)
        [InlineData("2048", null, 2048, 16, false, false, 8, 16, "2048")]
        public void V2SearchTiers_resolves_wire_parameters_for_all_modes(
            string tierName, string tierLabel, int settingIterations, int explicitIterations,
            bool isMulligan, bool isRanked, int expectedWorlds, int expectedIters, string expectedLabel)
        {
            V2SearchTier tier = V2SearchTiers.Parse(tierName);
            V2SearchTiers.ResolveRequest(tier, tierLabel, settingIterations, explicitIterations,
                isMulligan, isRanked, RankedOpponent.MulliganScale,
                out int worlds, out int iterations, out double cScale, out string searchTier);

            Assert.Equal(expectedWorlds, worlds);
            Assert.Equal(expectedIters, iterations);
            Assert.Equal(1.0, cScale);
            Assert.Equal(expectedLabel, searchTier);
            Assert.True(iterations % worlds == 0, $"Expected {iterations} divisible by {worlds} worlds");
        }

        [Fact]
        public void WorkerMessage_omits_v2_fields_when_null_and_round_trips_when_set()
        {
            // V1-compatible message: Worlds, CScale, SearchTier are all null and must not appear on the wire.
            WorkerMessage v1 = new WorkerMessage
            {
                Type = WorkerMessage.Search,
                Id = 7,
                Context = "g1/P2",
                Iterations = 50000,
                TimeBudgetMs = 20000,
            };
            string v1Json = v1.Serialize();
            JObject v1Obj = JObject.Parse(v1Json);
            Assert.Null(v1Obj["Worlds"]);
            Assert.Null(v1Obj["CScale"]);
            Assert.Null(v1Obj["SearchTier"]);

            WorkerMessage parsedV1 = WorkerMessage.Parse(v1Json);
            Assert.Null(parsedV1.Worlds);
            Assert.Null(parsedV1.CScale);
            Assert.Null(parsedV1.SearchTier);

            // V2 message: Worlds, CScale (plain JSON number for Python + C# interop), SearchTier.
            WorkerMessage v2 = new WorkerMessage
            {
                Type = WorkerMessage.Search,
                Id = 8,
                Context = "g2/P2",
                Iterations = 2048,
                TimeBudgetMs = 120000,
                Worlds = 32,
                CScale = 1.0,
                SearchTier = "2048",
            };
            string v2Json = v2.Serialize();
            JObject v2Obj = JObject.Parse(v2Json);
            Assert.Equal(32, (int)v2Obj["Worlds"]);
            Assert.Equal(JTokenType.Float, v2Obj["CScale"].Type);
            Assert.Equal(1.0, (double)v2Obj["CScale"]);
            Assert.Equal("2048", (string)v2Obj["SearchTier"]);

            WorkerMessage parsedV2 = WorkerMessage.Parse(v2Json);
            Assert.Equal(32, parsedV2.Worlds);
            Assert.Equal(1.0, parsedV2.CScale);
            Assert.Equal("2048", parsedV2.SearchTier);

            // CScale parser also accepts ExactDouble hex encoding if ever emitted.
            string hexJson = "{\"Type\":\"search\",\"Id\":9,\"CScale\":\"" + ExactDoubleConverter.Encode(1.0) + "\"}";
            Assert.Equal(1.0, WorkerMessage.Parse(hexJson).CScale);

            // Non-nullable RootReport doubles still round-trip via ExactDoubleConverter bit-for-bit.
            WorkerMessage done = new WorkerMessage
            {
                Type = WorkerMessage.Done,
                Id = 8,
                Iterations = 2048,
                Roots = new List<RootReport>
                {
                    new RootReport { Key = "card 112101:5", Visits = 612, Reward = 612 * 0.583123456789, Squares = 208.1 },
                },
            };
            string doneJson = done.Serialize();
            Assert.Contains("\"Reward\":\"x", doneJson);
            WorkerMessage parsedDone = WorkerMessage.Parse(doneJson);
            Assert.Equal(done.Roots[0].Reward, parsedDone.Roots[0].Reward);
        }

        [Fact]
        public void Packaged_search_budget_restores_fast_when_no_preference_was_registered()
        {
            Setting budget = ModSettings.SearchBudget;
            SettingsModel model = new SettingsModel(new Dictionary<string, string>
            {
                [V2SearchTiers.DefaultVariable] = "512",
                [budget.Variable] = "4096",
            }, PlaytestFile.Parse("export GWENT_V2_BUDGET=4096\n"));

            Assert.Equal("4096", model.Current(budget));
            Assert.Equal("4096", model.Saved(budget));
            model.Reset(PlaytestFile.Parse(null));
            Assert.Equal("512", model.Current(budget));
            Assert.Equal("512", model.Saved(budget));

            model.Reset(PlaytestFile.Parse("export GWENT_V2_BUDGET=3072\n"));
            Assert.Equal("3072", model.Current(budget));
            Assert.Equal("3072", model.Saved(budget));
        }

        [Fact]
        public void ModSettings_exposes_SearchBudget_DevOverlay_and_six_mode_OpponentDeck()
        {
            // SearchBudget
            Assert.Equal("GWENT_V2_BUDGET", ModSettings.SearchBudget.Variable);
            Assert.Equal(SettingTiming.NextGame, ModSettings.SearchBudget.Timing);
            Assert.Equal("2048", ModSettings.SearchBudget.Default);
            Assert.Equal(new[] { "512", "1024", "2048", "3072", "4096", "6144" }, ModSettings.SearchBudget.Choices);
            Assert.Equal(V2SearchTiers.Labels, ModSettings.SearchBudget.ChoiceLabels);
            Assert.Equal("2048", ModSettings.SearchBudget.Reads(null));
            Assert.Equal("2048", ModSettings.SearchBudget.Reads("invalid"));
            Assert.Equal("3072", ModSettings.SearchBudget.Reads("3072"));
            Assert.NotNull(ModSettings.SearchBudget.Refusal("9999"));
            Assert.Null(ModSettings.SearchBudget.Refusal("1024"));

            // DevOverlay
            Assert.Equal("GWENT_DEV_OVERLAY", ModSettings.DevOverlay.Variable);
            Assert.Equal(SettingTiming.NextGame, ModSettings.DevOverlay.Timing);
            Assert.Equal("0", ModSettings.DevOverlay.Default);
            Assert.Equal("0", ModSettings.DevOverlay.Reads(null));
            Assert.Equal("1", ModSettings.DevOverlay.Reads("1"));
            Assert.Equal("0", ModSettings.DevOverlay.Reads("true"));

            // OpponentDeck (6 modes, Meta default, legacy aliases)
            Assert.Equal("meta", ModSettings.OpponentDeck.Default);
            Assert.Equal(new[] { "ultra-meta", "meta", "meta-variants", "off-meta", "all", "mirror" }, ModSettings.OpponentDeck.Choices);
            Assert.Equal(new[] { "Ultra Meta", "Meta", "Meta + Variants", "Off-meta", "All decks", "Copy my deck" }, ModSettings.OpponentDeck.ChoiceLabels);
            Assert.Equal("meta", ModSettings.OpponentDeck.Reads(null));
            Assert.Equal("meta", ModSettings.OpponentDeck.Reads("roster"));
            Assert.Equal("all", ModSettings.OpponentDeck.Reads("surprise"));
            Assert.Equal("ultra-meta", ModSettings.OpponentDeck.Reads("ultra-meta"));

            // SettingsModel persistence with zero restart
            SettingsModel model = new SettingsModel(new Dictionary<string, string>(), PlaytestFile.Parse(null));
            Assert.True(model.Set(ModSettings.SearchBudget, "3072").Live);
            Assert.True(model.Set(ModSettings.DevOverlay, "1").Live);
            Assert.True(model.Set(ModSettings.OpponentDeck, DealModes.UltraMetaDeal).Live);
            Assert.Empty(model.PendingRestart);

            string rendered = model.Playtest.Render(Stamp);
            Assert.Contains("export GWENT_V2_BUDGET=3072\n", rendered);
            Assert.Contains("export GWENT_DEV_OVERLAY=1\n", rendered);
            Assert.Contains("export GWENT_AI_DEAL=ultra-meta\n", rendered);

            SettingsModel reloaded = new SettingsModel(new Dictionary<string, string>(), PlaytestFile.Parse(rendered));
            Assert.Equal("3072", reloaded.Saved(ModSettings.SearchBudget));
            Assert.Equal("1", reloaded.Saved(ModSettings.DevOverlay));
            Assert.Equal("ultra-meta", reloaded.Saved(ModSettings.OpponentDeck));
        }

        [Fact]
        public void Roster_DrawForMode_filters_all_tiers_excludes_low_and_tutorials_and_balances_factions()
        {
            string directory = Path.Combine(Path.GetTempPath(), "roster-modes-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string layers = Path.Combine(directory, "layers.json");
                File.WriteAllText(layers, "{\"shares\":{\"meta\":1},\"prior\":[\"meta\"]}");

                // Competitive meta decks across factions
                WriteDeck(directory, "sk-t1", "Skellige", "meta", tier: "Tier 1");
                WriteDeck(directory, "ng-ht2", "Nilfgaard", "meta", tier: "High Tier 2");
                WriteDeck(directory, "st-tourn", "Scoiatael", "meta", tier: "Tournament");
                WriteDeck(directory, "nr-lt2", "NorthernRealms", "meta", tier: "Low Tier 2");
                WriteDeck(directory, "mo-t3", "Monsters", "meta", tier: "Tier 3");

                // Netdeck, meme, variants
                WriteDeck(directory, "mo-netdeck", "Monsters", "netdeck");
                WriteDeck(directory, "sk-meme", "Skellige", "meme");
                WriteDeck(directory, "ng-var-meta", "Nilfgaard", "variant-meta", versus: "Monsters");
                WriteDeck(directory, "ng-var-other", "Nilfgaard", "variant-meta", versus: "Skellige");
                WriteDeck(directory, "st-var-low", "Scoiatael", "variant-low");
                WriteDeck(directory, "sk-prior-var", "Skellige", "prior-variant");

                // Tutorial / low / profile-owned decks that must NEVER appear in competitive tiers
                WriteDeck(directory, "cdpr-tutorial", "Monsters", "low", source: "client asset challenge_1");
                WriteDeck(directory, "cdpr-meta-asset", "Monsters", "meta", tier: "Tier 1", source: "client asset starter");
                WriteDeck(directory, "budget-low", "NorthernRealms", "low");
                WriteDeck(directory, "player1-owned", "Monsters", "meta", tier: "Tier 1", owner: "player1");

                Roster roster = Roster.Load(directory, layers);

                // Strict eligibility checks for every competitive mode
                string[] ultra = roster.EligibleForMode(DealMode.UltraMeta, "player1", "Monsters").Select(d => d.Name).OrderBy(n => n).ToArray();
                Assert.Equal(new[] { "ng-ht2", "sk-t1", "st-tourn" }, ultra);

                string[] meta = roster.EligibleForMode(DealMode.Meta, "player1", "Monsters").Select(d => d.Name).OrderBy(n => n).ToArray();
                Assert.Equal(new[] { "mo-t3", "ng-ht2", "nr-lt2", "sk-t1", "st-tourn" }, meta);

                string[] metaVariants = roster.EligibleForMode(DealMode.MetaVariants, "player1", "Monsters").Select(d => d.Name).OrderBy(n => n).ToArray();
                Assert.Equal(new[] { "mo-netdeck", "mo-t3", "ng-ht2", "ng-var-meta", "nr-lt2", "sk-t1", "st-tourn" }, metaVariants);

                string[] offMeta = roster.EligibleForMode(DealMode.OffMeta, "player1", "Monsters").Select(d => d.Name).OrderBy(n => n).ToArray();
                Assert.Equal(new[] { "mo-netdeck", "sk-meme" }, offMeta);

                string[] all = roster.EligibleForMode(DealMode.All, "player1", "Monsters").Select(d => d.Name).OrderBy(n => n).ToArray();
                Assert.Contains("cdpr-tutorial", all);
                Assert.Contains("budget-low", all);
                Assert.Contains("sk-meme", all);
                Assert.DoesNotContain("player1-owned", all);
                Assert.DoesNotContain("ng-var-other", all);
                Assert.DoesNotContain("sk-prior-var", all);

                // Repeated draws across all 4 competitive modes: ZERO low/tutorial/owned decks and NEVER repeats m_Last back-to-back!
                Random rng = new Random(42);
                foreach (DealMode mode in new[] { DealMode.UltraMeta, DealMode.Meta, DealMode.MetaVariants, DealMode.OffMeta })
                {
                    string prev = null;
                    for (int i = 0; i < 60; i++)
                    {
                        DeckSpec drawn = roster.DrawForMode(mode, rng, "player1", "Monsters");
                        Assert.NotNull(drawn);
                        Assert.NotEqual("low", drawn.Kind);
                        Assert.NotEqual("variant-low", drawn.Kind);
                        Assert.NotEqual("prior-variant", drawn.Kind);
                        Assert.False(drawn.Source != null && drawn.Source.StartsWith("client asset", StringComparison.OrdinalIgnoreCase));
                        Assert.NotEqual("player1-owned", drawn.Name);
                        Assert.NotEqual("ng-var-other", drawn.Name);
                        if (prev != null)
                        {
                            Assert.NotEqual(prev, drawn.Name);
                        }
                        prev = drawn.Name;
                    }
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void Roster_DrawForMode_falls_back_cleanly_when_pool_is_empty_and_handles_single_deck()
        {
            string directory = Path.Combine(Path.GetTempPath(), "roster-fallback-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string layers = Path.Combine(directory, "layers.json");
                File.WriteAllText(layers, "{\"shares\":{\"meta\":1},\"prior\":[\"meta\"]}");

                // Only a single Tier 3 meta deck + a low tutorial deck: UltraMeta must fall back to Tier 3 meta, NOT low!
                WriteDeck(directory, "only-t3", "Skellige", "meta", tier: "Tier 3");
                WriteDeck(directory, "tutorial", "Monsters", "low", source: "client asset tutorial");

                Roster roster = Roster.Load(directory, layers);
                Random rng = new Random(7);
                for (int i = 0; i < 5; i++)
                {
                    DeckSpec drawn = roster.DrawForMode(DealMode.UltraMeta, rng, "player");
                    Assert.NotNull(drawn);
                    Assert.Equal("only-t3", drawn.Name);
                }

                // Empty roster returns null cleanly.
                Roster empty = Roster.Load(Path.Combine(directory, "missing"), layers);
                Assert.Null(empty.DrawForMode(DealMode.Meta, rng, "player"));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void Roster_DrawForMode_never_falls_back_to_low_or_tutorial_and_respects_AiDecks()
        {
            string directory = Path.Combine(Path.GetTempPath(), "roster-strict-" + Guid.NewGuid().ToString("N"));
            string decksDir = Path.Combine(directory, "decks");
            Directory.CreateDirectory(decksDir);
            try
            {
                string lowOnlyLayers = Path.Combine(directory, "layers-low.json");
                File.WriteAllText(lowOnlyLayers, "{\"shares\":{\"low\":1},\"prior\":[\"low\"]}");
                WriteDeck(decksDir, "tutorial-1", "Monsters", "low", source: "client asset tutorial");
                WriteDeck(decksDir, "budget-low", "NorthernRealms", "low");

                Roster lowOnly = Roster.Load(decksDir, lowOnlyLayers);
                Random rng = new Random(11);
                foreach (DealMode mode in new[] { DealMode.UltraMeta, DealMode.Meta, DealMode.MetaVariants, DealMode.OffMeta })
                {
                    Assert.Empty(lowOnly.EligibleForMode(mode, "player"));
                    Assert.Null(lowOnly.DrawForMode(mode, rng, "player"));
                }
                Assert.NotNull(lowOnly.DrawForMode(DealMode.All, rng, "player"));

                // AiDecks subsetting in layers.json must filter EligibleForMode & DrawForMode
                // while leaving Prior intact.
                WriteDeck(decksDir, "sk-t1", "Skellige", "meta", tier: "Tier 1");
                WriteDeck(decksDir, "ng-t1", "Nilfgaard", "meta", tier: "Tier 1");
                string subsetLayers = Path.Combine(directory, "layers-subset.json");
                File.WriteAllText(subsetLayers, "{\"shares\":{\"meta\":1},\"prior\":[\"meta\"],\"AiDecks\":[\"sk-t1\"]}");

                Roster subset = Roster.Load(decksDir, subsetLayers);
                Assert.Equal(new[] { "ng-t1", "sk-t1" }, subset.Prior("player").Select(d => d.Name).OrderBy(n => n).ToArray());
                Assert.Equal(new[] { "sk-t1" }, subset.EligibleForMode(DealMode.Meta, "player").Select(d => d.Name).ToArray());
                Assert.Equal(new[] { "sk-t1" }, subset.EligibleForMode(DealMode.All, "player").Select(d => d.Name).ToArray());
                for (int i = 0; i < 10; i++)
                {
                    DeckSpec drawn = subset.DrawForMode(DealMode.UltraMeta, rng, "player");
                    Assert.NotNull(drawn);
                    Assert.Equal("sk-t1", drawn.Name);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void Personality_nonStacking_pacing_uses_max_of_elapsed_and_target_instead_of_adding_pause()
        {
            Personality.Profile quiet = Personality.Profiles.Single(p => p.Name == "quiet");
            Personality v2 = new Personality(quiet, seed: 1, uniform: () => 0.5);
            // Quiet InstantPause is [1.0, 2.4] -> midpoint 1.7s; SettledPause is [0.2, 0.7] -> midpoint 0.45s.
            // Fast V2 search (0.3s): paces up to 1.7s.
            double fastShown = v2.Pause(Personality.Pace.Play, elapsed: 0.3, floor: 5.0, max: 15.0, fallback: 1.5, now: 10.0, nonStacking: true);
            Assert.Equal(1.7, fastShown, precision: 6);

            // Slow V2 search (2.6s): plays immediately at 2.6s, NEVER stacks +0.45s SettledPause on top!
            double slowShown = v2.Pause(Personality.Pace.Play, elapsed: 2.6, floor: 5.0, max: 15.0, fallback: 1.5, now: 20.0, nonStacking: true);
            Assert.Equal(2.6, slowShown, precision: 6);

            // V1 default (nonStacking: false) preserves existing SettledPause addition.
            Personality v1 = new Personality(quiet, seed: 1, uniform: () => 0.5);
            double v1Shown = v1.Pause(Personality.Pace.Play, elapsed: 2.6, floor: 5.0, max: 15.0, fallback: 1.5, now: 20.0, nonStacking: false);
            Assert.Equal(3.05, v1Shown, precision: 6);
        }

        private static void WriteDeck(string directory, string name, string faction, string kind,
                                      string tier = null, string source = null, string owner = null, string versus = null)
        {
            string json = JsonConvert.SerializeObject(new { name, faction, kind, tier, source, owner, versus });
            File.WriteAllText(Path.Combine(directory, name + ".json"), json);
        }
    }
}

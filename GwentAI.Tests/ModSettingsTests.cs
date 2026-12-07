using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // The settings page's model (ModSettings): the playtest file read and written in the settings file writer's
    // format, the allowed values, the next-game and restart changes, and the registered form kept and put back.
    public class ModSettingsTests
    {
        private const string AgentLine = "export GWENT_AI_AGENT='Z:\\Games\\Example\\it'\"'\"'s here\\.runtime\\playtest\\custom\\agent.json'";

        // A registered settings file with an extra variable the page does not own.
        private const string Registered =
            "# GwentAI settings (2026-10-19T16:55:24Z); source it or run scripts/run-local.sh\n" +
            "# challenger: custom\n" +
            AgentLine + "\n" +
            "export GWENT_AI_EMOTES=1\n" +
            "export GWENT_AI_EMOTE_RATE=chatty\n" +
            "export GWENT_AI_ARENA=1\n" +
            "export GWENT_AI_ARENA_DRAFT=scored\n" +
            "export GWENT_AI_PROFILES=1\n" +
            "export GWENT_CUSTOM_FLAG=1\n";

        private static readonly DateTime Stamp = new DateTime(2026, 10, 31, 23, 0, 0, DateTimeKind.Utc);

        private static Dictionary<string, string> Started()
        {
            return new Dictionary<string, string>
            {
                ["GWENT_V2_DEFAULT_BUDGET"] = "512",
                ["GWENT_V2_BUDGET"] = "512",
                ["GWENT_AI_EMOTES"] = "1",
                ["GWENT_AI_EMOTE_RATE"] = "chatty",
                ["GWENT_AI_ARENA"] = "1",
                ["GWENT_AI_ARENA_DRAFT"] = "scored",
                ["GWENT_AI_PROFILES"] = "1",
            };
        }

        private static SettingsModel Model(string text = Registered)
        {
            return new SettingsModel(Started(), PlaytestFile.Parse(text));
        }

        [Fact]
        public void Deck_and_difficulty_apply_to_the_next_game_and_persist()
        {
            SettingsModel model = Model();
            Assert.True(model.Set(ModSettings.OpponentDeck, DealModes.MirrorDeal).Live);
            Assert.True(model.Set(ModSettings.Difficulty, Tiers.Easy.Name).Live);
            Assert.Equal(DealMode.Mirror, DealModes.Parse(model.Current(ModSettings.OpponentDeck)));
            Assert.Same(Tiers.Easy, Tiers.Parse(model.Current(ModSettings.Difficulty)));

            SettingsModel restarted = Model(model.Playtest.Render(Stamp));
            Assert.Equal(DealModes.MirrorDeal, restarted.Saved(ModSettings.OpponentDeck));
            Assert.Equal("easy", restarted.Saved(ModSettings.Difficulty));
            Assert.True(restarted.Set(ModSettings.Difficulty, Tiers.Hard.Name).Live);
            Assert.Same(Tiers.Hard, Tiers.Parse(restarted.Current(ModSettings.Difficulty)));
        }

        [Theory]
        [InlineData("")]
        [InlineData("export GWENT_AI_TIER=''\n")]
        public void Difficulty_lists_three_choices_and_shows_hard_without_a_saved_tier(string text)
        {
            SettingsModel model = Model(Registered + text);
            Setting difficulty = ModSettings.Difficulty;
            string saved = model.Saved(difficulty);

            Assert.Equal(new[] { "Easy", "Medium", "Hard" }, difficulty.SwitcherChoices(saved).Select(choice => choice.Value));
            Assert.Equal("hard", difficulty.SwitcherValue(saved));
            Assert.NotNull(model.Set(difficulty, "").Refusal);
        }

        [Fact]
        public void A_settings_file_reads_as_its_values()
        {
            PlaytestFile file = PlaytestFile.Parse(Registered);

            Assert.False(file.WrittenByPage);
            Assert.Equal("custom", file.Challenger);
            Assert.Equal("chatty", file.Get("GWENT_AI_EMOTE_RATE"));
            Assert.Contains("\n" + AgentLine + "\n", file.Render(Stamp));
            Assert.Null(file.Get("GWENT_V2_BUDGET"));
            Assert.Equal("1", file.Get("GWENT_CUSTOM_FLAG"));
        }

        [Fact]
        public void The_page_writes_the_golden_file()
        {
            SettingsModel model = Model();

            foreach ((Setting setting, string value) in new[]
            {
                (ModSettings.SearchBudget, "1024"), (ModSettings.EmotesOn, "0"), (ModSettings.ArenaOn, "0"),
            })
            {
                Assert.Null(model.Set(setting, value).Refusal);
            }

            string golden = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "card-fixtures", "settings-page-env.txt"));
            Assert.Equal(golden, model.Playtest.Render(Stamp));
        }

        [Fact]
        public void A_page_file_reads_back_as_written()
        {
            SettingsModel model = Model();
            model.Set(ModSettings.SearchBudget, "2048");
            string text = model.Playtest.Render(Stamp);

            PlaytestFile again = PlaytestFile.Parse(text);

            Assert.True(again.WrittenByPage);
            Assert.Equal("custom", again.Challenger);
            Assert.Contains("\n" + AgentLine + "\n", text);
            Assert.Equal("2048", again.Get("GWENT_V2_BUDGET"));
            Assert.Equal(text, again.Render(Stamp));
            Assert.DoesNotContain("\r", text);
            Assert.Contains("export GWENT_CUSTOM_FLAG=1\n", text);
        }

        [Theory]
        [InlineData("", "''")]
        [InlineData("20000", "20000")]
        [InlineData("ismcts:1000:rh7,a@b%c+d=e/f.g-h_i", "ismcts:1000:rh7,a@b%c+d=e/f.g-h_i")]
        [InlineData("Z:\\a\\b", "'Z:\\a\\b'")]
        [InlineData("a b", "'a b'")]
        [InlineData("it's", "'it'\"'\"'s'")]
        [InlineData("caf\u00e9", "'caf\u00e9'")]
        public void Values_are_quoted_as_shlex_quote_quotes_them(string value, string quoted)
        {
            Assert.Equal(quoted, PlaytestFile.Quote(value));
            Assert.Equal(new List<string> { "export", "X=" + value }, PlaytestFile.Words("export X=" + quoted));
        }

        [Theory]
        [InlineData("export A='x y'", "export|A=x y")]
        [InlineData("export A=\"x \\\"y\\\" \\z\"", "export|A=x \"y\" \\z")]
        [InlineData("export A=x\\ y", "export|A=x y")]
        [InlineData("export A=1 # a note", "export|A=1")]
        [InlineData("export A=1#2", "export|A=1")]
        [InlineData("  # only a comment", "")]
        public void Lines_split_as_shlex_split_splits_them(string line, string words)
        {
            Assert.Equal(words.Length == 0 ? new List<string>() : words.Split('|').ToList(), PlaytestFile.Words(line));
        }

        // What the page shows as selected is what the mod's reader makes of the value.
        [Theory]
        [InlineData("GWENT_AI_EMOTE_RATE", "CHATTY", "chatty")]
        [InlineData("GWENT_AI_EMOTE_RATE", "loud", "normal")]
        [InlineData("GWENT_AI_EMOTE_RATE", null, "normal")]
        [InlineData("GWENT_AI_ARENA_DRAFT", "Scored", "random")]
        [InlineData("GWENT_AI_ARENA_DRAFT", "scored", "scored")]
        [InlineData("GWENT_AI_ARENA_DRAFT", "learned", "learned")]
        [InlineData("GWENT_AI_ARENA_DRAFT", "scored-t0.5", "scored-t0.5")]
        [InlineData("GWENT_AI_ARENA_DRAFT", "scored-tx", "random")]
        [InlineData("GWENT_AI_EMOTES", "true", "0")]
        [InlineData("GWENT_AI_EMOTES", null, "1")]
        [InlineData("GWENT_AI_PROFILES", null, "0")]
        [InlineData("GWENT_AI_COACH", null, "0")]
        [InlineData("GWENT_AI_COACH", "1", "1")]
        [InlineData("GWENT_AI_COACH", "true", "0")]
        [InlineData("GWENT_AI_COACH_HINT_S", null, "25")]
        [InlineData("GWENT_AI_COACH_HINT_S", "0", "0")]
        [InlineData("GWENT_AI_COACH_HINT_S", "25.0", "25")]
        [InlineData("GWENT_AI_COACH_HINT_S", "12.5", "12.5")]
        [InlineData("GWENT_AI_COACH_HINT_S", "soon", "25")]
        public void A_value_reads_as_the_mod_reads_it(string variable, string value, string reads)
        {
            Assert.Equal(reads, ModSettings.All.Single(setting => setting.Variable == variable).Reads(value));
        }

        // The coach turns on at the next start (its patches and workers are set up then); its hint delay works
        // from the next game, and every choice is a delay the coach reads as that many seconds.
        [Fact]
        public void The_coach_waits_for_a_restart_and_its_hint_delay_for_the_next_game()
        {
            SettingsModel model = Model();

            Assert.False(model.Set(ModSettings.CoachOn, "1").Live);
            Assert.Equal(new[] { ModSettings.CoachOn }, model.PendingRestart);
            Assert.True(model.Set(ModSettings.CoachHint, "10").Live);
            Assert.Equal("10", model.Current(ModSettings.CoachHint));
            Assert.Equal(Coach.DefaultHintSeconds.ToString(), ModSettings.CoachHint.Default);
            foreach (string seconds in ModSettings.CoachHint.Choices)
            {
                Coach.Options read = Coach.Read(name => name == Coach.HintVariable ? seconds : null);
                Assert.Empty(read.Problems);
                Assert.Equal(int.Parse(seconds) * 1000, read.HintAfterMs);
            }
            Assert.Equal(-1, ModSettings.CoachHint.ChoiceIndex("12.5"));
            Assert.NotNull(model.Set(ModSettings.CoachHint, "12.5").Refusal);
        }

        // The page offers every drafter the mod knows by name, and nothing else.
        [Fact]
        public void The_arena_draft_choices_are_the_mods_drafters()
        {
            Assert.Equal(new[] { "random", "scored", "learned" }, ModSettings.ArenaDraftPicker.Choices);
            Assert.Equal(new[] { "Random", "Scored", "Learned" }, ModSettings.ArenaDraftPicker.ChoiceLabels);
            Assert.Equal(-1, ModSettings.ArenaDraftPicker.ChoiceIndex("scored-t0.5"));
            Assert.NotNull(ModSettings.ArenaDraftPicker.Refusal("scored-t0.5"));
        }

        [Fact]
        public void A_next_game_change_is_in_force_and_saved_at_once()
        {
            SettingsModel model = Model();

            SettingChange change = model.Set(ModSettings.EmotesOn, "0");

            Assert.True(change.Live);
            Assert.Equal("0", model.Current(ModSettings.EmotesOn));
            Assert.Equal("0", model.Playtest.Get("GWENT_AI_EMOTES"));
            Assert.Empty(model.PendingRestart);
        }

        [Fact]
        public void A_restart_change_is_saved_and_waits_for_the_next_start()
        {
            SettingsModel model = Model();

            SettingChange change = model.Set(ModSettings.ArenaOn, "0");

            Assert.False(change.Live);
            Assert.Null(change.Refusal);
            Assert.Equal("1", model.Current(ModSettings.ArenaOn));
            Assert.Equal("0", model.Saved(ModSettings.ArenaOn));
            Assert.Equal(new[] { ModSettings.ArenaOn }, model.PendingRestart);

            model.Set(ModSettings.ArenaOn, "1");
            Assert.Empty(model.PendingRestart);
        }

        [Fact]
        public void A_refused_change_changes_nothing()
        {
            SettingsModel model = Model();
            string before = model.Playtest.Render(Stamp);

            Assert.NotNull(model.Set(ModSettings.SearchBudget, "9999").Refusal);
            Assert.NotNull(model.Set(ModSettings.EmoteRate, "loud").Refusal);
            Assert.NotNull(model.Set(ModSettings.ArenaOn, "yes").Refusal);

            Assert.Equal(before, model.Playtest.Render(Stamp));
            Assert.Equal("512", model.Current(ModSettings.SearchBudget));
            Assert.Empty(model.PendingRestart);
        }

        [Fact]
        public void The_page_writes_only_its_own_variables()
        {
            Assert.Throws<ArgumentException>(() => PlaytestFile.Parse(Registered).Set("GWENT_CUSTOM_FLAG", "0"));
            Assert.Throws<ArgumentException>(() => PlaytestFile.Parse(Registered).Set("GWENT_AI_AGENT", "x"));
        }

        [Theory]
        [InlineData("# challenger: s\n" + AgentLine + "\n", "GWENT_AI_AGENT GWENT_V2_BUDGET GWENT_AI_EMOTE_RATE GWENT_AI_ARENA")]
        [InlineData(null, "GWENT_V2_BUDGET GWENT_AI_EMOTE_RATE GWENT_AI_ARENA")]
        [InlineData("export GWENT_AI_EMOTES=1\nexport GWENT_CUSTOM_FLAG=9\n", "GWENT_V2_BUDGET GWENT_AI_EMOTES GWENT_AI_EMOTE_RATE GWENT_AI_ARENA GWENT_CUSTOM_FLAG")]
        [InlineData("# my note\nexport GWENT_AI_PROFILES=1\n", "GWENT_V2_BUDGET GWENT_AI_EMOTE_RATE GWENT_AI_ARENA GWENT_AI_PROFILES")]
        public void A_new_value_goes_where_write_env_puts_it(string text, string order)
        {
            PlaytestFile file = PlaytestFile.Parse(text);
            file.Set(ModSettings.ArenaOn.Variable, "0");
            file.Set(ModSettings.EmoteRate.Variable, "quiet");
            file.Set(ModSettings.SearchBudget.Variable, "1024");

            string rendered = file.Render(Stamp);

            string[] names = rendered.Split('\n').Where(line => line.StartsWith("export ")).Select(line => line.Substring(7).Split('=')[0]).ToArray();
            Assert.Equal(order.Split(' '), names);
            if (text != null && text.StartsWith("# my note"))
            {
                Assert.Contains("\n# my note\n", rendered);
            }
        }

        [Fact]
        public void Reset_puts_the_registered_next_game_values_in_force_and_clears_the_restart_queue()
        {
            SettingsModel model = Model();
            model.Set(ModSettings.SearchBudget, "4096");
            model.Set(ModSettings.EmoteRate, "quiet");
            model.Set(ModSettings.ProfilesOn, "1");
            model.Set(ModSettings.ArenaOn, "0");

            List<SettingChange> live = model.Reset(PlaytestFile.Parse(Registered));

            Assert.Equal(new[] { ("GWENT_V2_BUDGET", "512"), ("GWENT_AI_EMOTE_RATE", "chatty") },
                         live.Select(change => (change.Setting.Variable, change.Value)).ToArray());
            Assert.All(live, change => Assert.True(change.Live));
            Assert.Equal("512", model.Current(ModSettings.SearchBudget));
            Assert.Empty(model.PendingRestart);
        }

        [Fact]
        public void Paths_open_through_wines_z_drive_and_name_the_project_root()
        {
            Assert.Equal("Z:\\tmp\\player\\gwent-ai\\.runtime\\playtest\\env", ModSettings.ClientPath("/tmp/player/gwent-ai/.runtime/playtest/env"));
            Assert.Equal("C:\\gwent\\.runtime\\playtest\\env", ModSettings.ClientPath("C:\\gwent\\.runtime\\playtest\\env"));
            Assert.Equal("/tmp/player/gwent-ai", ModSettings.ProjectRoot("/tmp/player/gwent-ai/.runtime/playtest/env"));
        }

        // The store on disk: a temporary playtest directory.
        public class Store : IDisposable
        {
            private readonly string m_Directory = Path.Combine(Path.GetTempPath(), "settings-page-" + Guid.NewGuid().ToString("N"));
            private readonly PlaytestStore m_Store;

            public Store()
            {
                m_Store = new PlaytestStore(Path.Combine(m_Directory, "playtest", "env"));
            }

            public void Dispose()
            {
                if (Directory.Exists(m_Directory))
                {
                    Directory.Delete(m_Directory, true);
                }
            }

            private void Write(string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(m_Store.Path));
                File.WriteAllText(m_Store.Path, text);
            }

            private PlaytestFile Changed(Setting setting, string value)
            {
                PlaytestFile file = m_Store.Load();
                file.Set(setting.Variable, value);
                return file;
            }

            [Fact]
            public void The_first_save_keeps_the_registered_form_and_reset_puts_it_back_byte_for_byte()
            {
                Write(Registered);

                m_Store.Save(Changed(ModSettings.EmotesOn, "0"), Stamp);
                m_Store.Save(Changed(ModSettings.ArenaOn, "0"), Stamp);

                Assert.Equal(Registered, File.ReadAllText(m_Store.RegisteredPath));
                Assert.Equal("0", m_Store.Load().Get("GWENT_AI_EMOTES"));
                Assert.Equal("0", m_Store.Load().Get("GWENT_AI_ARENA"));
                Assert.Equal("1", m_Store.Registered().Get("GWENT_AI_ARENA"));

                PlaytestFile back = m_Store.Reset();

                Assert.Equal(Registered, File.ReadAllText(m_Store.Path));
                Assert.False(File.Exists(m_Store.RegisteredPath));
                Assert.Equal("1", back.Get("GWENT_AI_EMOTES"));
            }

            [Fact]
            public void The_page_writes_utf8_without_a_byte_order_mark_and_unix_line_ends()
            {
                Write(Registered);

                m_Store.Save(Changed(ModSettings.SearchBudget, "1024"), Stamp);

                byte[] bytes = File.ReadAllBytes(m_Store.Path);
                Assert.NotEqual(0xEF, bytes[0]);
                Assert.DoesNotContain((byte)'\r', bytes);
                Assert.Contains("it's here", Encoding.UTF8.GetString(bytes).Replace("'\"'\"'", "'"));
            }

            [Fact]
            public void Without_a_file_the_registered_form_is_the_defaults_and_reset_removes_the_page_file()
            {
                m_Store.Save(Changed(ModSettings.ProfilesOn, "1"), Stamp);

                Assert.Equal("", File.ReadAllText(m_Store.RegisteredPath));
                Assert.True(m_Store.Registered().IsEmpty);

                PlaytestFile back = m_Store.Reset();

                Assert.True(back.IsEmpty);
                Assert.False(File.Exists(m_Store.Path));
                Assert.False(File.Exists(m_Store.RegisteredPath));
            }

            [Fact]
            public void A_page_file_without_its_copy_has_no_registered_form_and_reset_changes_nothing()
            {
                Write(Registered);
                m_Store.Save(Changed(ModSettings.EmotesOn, "0"), Stamp);
                File.Delete(m_Store.RegisteredPath);
                string written = File.ReadAllText(m_Store.Path);

                m_Store.Save(Changed(ModSettings.EmotesOn, "1"), Stamp);

                Assert.False(File.Exists(m_Store.RegisteredPath));
                Assert.Null(m_Store.Registered());
                string now = File.ReadAllText(m_Store.Path);
                Assert.Null(m_Store.Reset());
                Assert.Equal(now, File.ReadAllText(m_Store.Path));
                Assert.NotEqual(written, now);
            }

            // the settings file writer on while the page is open: the next click keeps what it wrote (and its file becomes the
            // registered form, since on deleted the page's copy).
            [Fact]
            public void A_click_after_settings_file_on_keeps_what_on_wrote()
            {
                Write(Registered);
                SettingsModel model = new SettingsModel(Started(), m_Store.Load());
                string unsaved;
                model.Click(m_Store, ModSettings.EmotesOn, "0", Stamp, out unsaved);
                string on = Registered.Replace("chatty", "quiet").Replace("custom", "next-custom");
                Write(on);
                File.Delete(m_Store.RegisteredPath);

                SettingChange change = model.Click(m_Store, ModSettings.ProfilesOn, "0", Stamp, out unsaved);

                Assert.Null(unsaved);
                Assert.True(change.Live);
                PlaytestFile saved = m_Store.Load();
                Assert.Equal("quiet", saved.Get("GWENT_AI_EMOTE_RATE"));
                Assert.Equal("next-custom", saved.Challenger);
                Assert.Equal("1", saved.Get("GWENT_AI_EMOTES"));
                Assert.Equal("0", saved.Get("GWENT_AI_PROFILES"));
                Assert.Equal(on, File.ReadAllText(m_Store.RegisteredPath));
            }

            [Fact]
            public void A_refused_click_writes_nothing()
            {
                Write(Registered);
                SettingsModel model = new SettingsModel(Started(), m_Store.Load());
                string unsaved;

                Assert.NotNull(model.Click(m_Store, ModSettings.SearchBudget, "9999", Stamp, out unsaved).Refusal);

                Assert.Equal(Registered, File.ReadAllText(m_Store.Path));
                Assert.False(File.Exists(m_Store.RegisteredPath));
            }

            // The file is written beside its place and moved over it, so a reader never sees half of it; a
            // temporary file left by a crash is no obstacle.
            [Fact]
            public void Saves_and_resets_replace_whole_files_and_leave_no_temporary_file()
            {
                Write(Registered);
                File.WriteAllText(m_Store.Path + ".tmp", "half a file");

                m_Store.Save(Changed(ModSettings.EmotesOn, "0"), Stamp);
                m_Store.Save(Changed(ModSettings.ArenaOn, "0"), Stamp);
                m_Store.Reset();

                Assert.Equal(new[] { "env" }, Directory.GetFiles(Path.GetDirectoryName(m_Store.Path)).Select(Path.GetFileName).ToArray());
                Assert.Equal(Registered, File.ReadAllText(m_Store.Path));
            }

            [Fact]
            public void A_file_the_page_did_not_write_is_its_own_registered_form()
            {
                Write(Registered);

                Assert.Equal("chatty", m_Store.Registered().Get("GWENT_AI_EMOTE_RATE"));
                Assert.Equal("chatty", m_Store.Reset().Get("GWENT_AI_EMOTE_RATE"));
                Assert.Equal(Registered, File.ReadAllText(m_Store.Path));
            }
        }
    }
}

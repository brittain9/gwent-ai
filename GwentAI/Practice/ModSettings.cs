using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace GwentAI.Practice
{
    // The settings page's model : the values of the playtest
    // file that the page may change, the file itself, and which changes wait for a restart. It reads no client
    // type, so the unit tests reach it (GwentAI.Tests/ModSettingsTests); SettingsPage draws it in the client.

    // When a changed value takes effect.
    public enum SettingTiming
    {
        // From the next game (the next arena draft for the draft): no restart.
        NextGame,
        // At the client's next start.
        Restart,
    }

    // One value of the playtest file: its variable, its allowed values and when a change takes effect.
    public sealed class Setting
    {
        public readonly string Variable;
        public readonly string Label;
        public readonly SettingTiming Timing;
        // The value when neither the file nor the session sets it: the defaults run-local.sh and
        // windows_session.py fill, else the mod's reader's.
        public readonly string Default;
        // The allowed values and their labels; null for the clock, a whole number of ms in [Min, Max].
        public readonly string[] Choices;
        public readonly string[] ChoiceLabels;
        public readonly int Min;
        public readonly int Max;
        public readonly int Step;
        // The value as the mod's reader takes it.
        private readonly Func<string, string> m_Reads;

        private Setting(string variable, string label, SettingTiming timing, string defaultValue, string[] choices, string[] labels,
                        int min, int max, int step, Func<string, string> reads)
        {
            Variable = variable;
            Label = label;
            Timing = timing;
            Default = defaultValue;
            Choices = choices;
            ChoiceLabels = labels;
            Min = min;
            Max = max;
            Step = step;
            m_Reads = reads;
        }

        // A variable the mod reads as on only when it is exactly "1".
        public static Setting Toggle(string variable, string label, SettingTiming timing, string defaultValue)
        {
            return new Setting(variable, label, timing, defaultValue, new[] { "1", "0" }, new[] { "On", "Off" }, 0, 0, 0,
                               value => value == "1" ? "1" : "0");
        }

        public static Setting Choice(string variable, string label, SettingTiming timing, string defaultValue, string[] choices,
                                     string[] labels, Func<string, string> reads)
        {
            return new Setting(variable, label, timing, defaultValue, choices, labels, 0, 0, 0, reads);
        }

        public static Setting Clock(string variable, string label, string defaultValue, int min, int max, int step)
        {
            return new Setting(variable, label, SettingTiming.NextGame, defaultValue, null, null, min, max, step, value => value);
        }

        public bool IsClock => Choices == null;

        // What the mod does with this value (null: the default).
        public string Reads(string value)
        {
            return m_Reads(value ?? Default);
        }

        // Null when the page may write value, else why not.
        public string Refusal(string value)
        {
            if (IsClock)
            {
                int ms;
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ms) || ms.ToString(CultureInfo.InvariantCulture) != value)
                {
                    return $"{Label}: {value} is not a whole number of milliseconds";
                }
                return ms < Min || ms > Max ? $"{Label}: {ms} ms is outside {Min} to {Max} ms" : null;
            }
            return Array.IndexOf(Choices, value) < 0 ? $"{Label}: {value} is not one of {string.Join(", ", Choices)}" : null;
        }

        // The index of the value in Choices as the mod reads it; -1 for the clock.
        public int ChoiceIndex(string value)
        {
            return IsClock ? -1 : Array.IndexOf(Choices, Reads(value));
        }

        public string SwitcherValue(string saved)
        {
            if (!IsClock)
            {
                return Reads(saved);
            }
            int ms;
            return int.TryParse(saved, NumberStyles.None, CultureInfo.InvariantCulture, out ms) && ms > 0
                ? ms.ToString(CultureInfo.InvariantCulture) : Default;
        }

        // Ordered choices for the client's left/right switcher. Keep the exact saved value visible even
        // when a launcher supplied an off-grid clock, a custom drafter, or a custom coach delay.
        public List<KeyValuePair<string, string>> SwitcherChoices(string saved)
        {
            List<KeyValuePair<string, string>> choices = new List<KeyValuePair<string, string>>();
            if (IsClock)
            {
                int current = int.Parse(SwitcherValue(saved), CultureInfo.InvariantCulture);
                for (int ms = Min; ms <= Max; ms += Step)
                {
                    choices.Add(ClockChoice(ms));
                }
                if (current < Min || current > Max || (current - Min) % Step != 0)
                {
                    int index = current < Min ? 0 : current > Max ? choices.Count : (current - Min) / Step + 1;
                    choices.Insert(index, ClockChoice(current));
                }
                return choices;
            }

            for (int i = 0; i < Choices.Length; i++)
            {
                choices.Add(new KeyValuePair<string, string>(Choices[i], ChoiceLabels[i]));
            }
            string currentChoice = SwitcherValue(saved);
            if (!Choices.Contains(currentChoice))
            {
                string label = this == ModSettings.CoachHint ? currentChoice + " s" : currentChoice;
                choices.Add(new KeyValuePair<string, string>(currentChoice, label));
            }
            return choices;
        }

        private static KeyValuePair<string, string> ClockChoice(int ms)
        {
            return new KeyValuePair<string, string>(ms.ToString(CultureInfo.InvariantCulture),
                (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " s");
        }

        // The clock one step up (+1) or down (-1) from ms, on the step's grid and inside [Min, Max].
        public int StepFrom(int ms, int direction)
        {
            int next = direction > 0 ? (ms / Step + 1) * Step : ((ms + Step - 1) / Step - 1) * Step;
            return Math.Max(Min, Math.Min(Max, next));
        }
    }

    // The values the page lists, the variables the sessions give the client, and the file's paths.
    public static class ModSettings
    {
        // The playtest file, as the session names it to the client: run-local.sh for the plain Practice session
        // (a Unix path, opened through Wine's Z: drive), windows_session.py on Windows. Without it, no page.
        public const string FileVariable = "GWENT_PLAYTEST_FILE";
        // Preserve the old "off" opt-out. The native tab has no dedicated key binding.
        public const string KeyVariable = "GWENT_AI_SETTINGS_KEY";

        public static string EnabledPlaytestFile => Environment.GetEnvironmentVariable(KeyVariable) == "off"
            ? null : Environment.GetEnvironmentVariable(FileVariable);

        public static readonly Setting Difficulty = Setting.Choice(Tiers.Variable, "Difficulty", SettingTiming.NextGame, Tiers.Hard.Name,
            Tiers.All.Select(tier => tier.Name).ToArray(),
            new[] { "Easy", "Medium", "Hard" },
            value => (Tiers.Parse(value) ?? Tiers.Hard).Name);
        public static readonly Setting OpponentDeck = Setting.Choice(DealModes.Variable, "AI deck", SettingTiming.NextGame, DealModes.MetaDeal,
            DealModes.Choices, DealModes.ChoiceLabels,
            value => DealModes.Name(DealModes.Resolve(value)));
        public static readonly Setting SearchBudget = Setting.Choice(V2SearchTiers.Variable, "AI search budget", SettingTiming.NextGame, V2SearchTiers.DefaultName,
            V2SearchTiers.Names, V2SearchTiers.Labels,
            value => V2SearchTiers.Resolve(value).Name);

        public static readonly Setting EmotesOn = Setting.Toggle(Emotes.Variable, "Emotes", SettingTiming.NextGame, "1");
        public static readonly Setting EmoteRate = Setting.Choice(Emotes.RateVariable, "Emote rate", SettingTiming.NextGame, "normal",
            new[] { "quiet", "normal", "chatty" }, new[] { "Quiet", "Normal", "Chatty" }, RateName);
        public static readonly Setting ArenaOn = Setting.Toggle("GWENT_AI_ARENA", "Arena", SettingTiming.Restart, "1");
        // The drafters by name (ArenaDraft.Drafters); a tempered "scored-tT"  reads as itself and the page
        // shows it with no choice picked; anything else is random, as ArenaDecks.Picker takes it.
        public static readonly Setting ArenaDraftPicker = Setting.Choice(ArenaDraft.PickerVariable, "Arena draft", SettingTiming.NextGame, "random",
            ArenaDraft.Drafters, ArenaDraft.Drafters.Select(name => char.ToUpperInvariant(name[0]) + name.Substring(1)).ToArray(),
            value => ArenaDraft.KnownDrafter(value) ? value : "random");
        public static readonly Setting ProfilesOn = Setting.Toggle(Profiles.Variable, "Opponent looks", SettingTiming.NextGame, "0");
        // Coach mode (the client integration): installed at the client's start (PracticeCoach.Install), so on or off
        // waits for the next start. Its hint delay is read at each game's start: the seconds of thinking after
        // which the hint shows by itself, 0 for the hint key only, as Coach.Read takes them; a delay that
        // a settings file wrote off these choices reads as itself, with no choice picked.
        public static readonly Setting CoachOn = Setting.Toggle(Coach.Variable, "Coach", SettingTiming.Restart, "0");
        public static readonly Setting CoachHint = Setting.Choice(Coach.HintVariable, "Coach hint", SettingTiming.NextGame,
            Coach.DefaultHintSeconds.ToString(CultureInfo.InvariantCulture), new[] { "0", "10", "25", "45" },
            new[] { "Key only", "10 s", "25 s", "45 s" }, HintSeconds);

        public static readonly Setting DevOverlay = Setting.Toggle("GWENT_DEV_OVERLAY", "Dev overlay", SettingTiming.NextGame, "0");

        // In the order used by the settings page.
        public static readonly Setting[] All =
        {
            Difficulty, OpponentDeck, SearchBudget, EmotesOn, EmoteRate,
            ArenaOn, ArenaDraftPicker, ProfilesOn, CoachOn, CoachHint, DevOverlay,
        };

        // The hint delay's seconds as Coach.Read takes them (unset or unreadable: its default).
        private static string HintSeconds(string value)
        {
            int ms = Coach.Read(name => name == Coach.HintVariable ? value : null).HintAfterMs;
            return (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        }

        // The rate's name as Emotes.ParseRate reads it.
        private static string RateName(string value)
        {
            double rate = Emotes.ParseRate(value);
            return rate == Emotes.QuietRate ? "quiet" : rate == Emotes.ChattyRate ? "chatty" : "normal";
        }

        // A path as the client opens it: a Unix path (it starts with /) through Wine's Z: drive, else as it is.
        public static string ClientPath(string path)
        {
            return path.StartsWith("/") ? "Z:" + path.Replace('/', '\\') : path;
        }

        // The project root of the playtest file <root>/.runtime/playtest/env.
        public static string ProjectRoot(string file)
        {
            return Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(file)));
        }
    }

    // The playtest file (.runtime/playtest/env) as text: what the settings file writer write_env writes, run-local.sh
    // sources and windows_session.py reads. The page rewrites the header and the export lines of its own variables
    // (ModSettings.All) with write_env's quoting; a value new to the file goes where write_env would put it. Every
    // other line, the opponent's agent line included, stays as it was and where it was.
    //
    // The mod names no agent variable here: the settings file writer agent_loader takes a GwentAI.dll that holds that
    // name as a string for one that reads the agent file itself (settings-file loader checks).
    public sealed class PlaytestFile
    {
        public const string PlaytestHeader = "# GwentAI settings";
        public const string PageHeader = "# GwentAI settings page";
        public const string ChallengerPrefix = "# challenger: ";

        private string m_Header;
        private string m_Challenger;
        // The lines after the header and the challenger, in order: an export of one of the page's variables
        // keeps its variable (rendered from m_Values), any other line its text.
        private readonly List<Line> m_Lines = new List<Line>();
        // The value of every exported variable (the last export, as bash and read_env take it).
        private readonly Dictionary<string, string> m_Values = new Dictionary<string, string>();

        private sealed class Line
        {
            public string Text;
            public string Variable;
        }

        // The page's variables, in write_env's order.
        private static readonly string[] Owned = ModSettings.All.Select(setting => setting.Variable).ToArray();

        // text: the file's text; null for no file.
        public static PlaytestFile Parse(string text)
        {
            PlaytestFile file = new PlaytestFile();
            if (text == null)
            {
                return file;
            }
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int index = 0; index < lines.Length; index++)
            {
                string line = lines[index];
                if (index == lines.Length - 1 && line.Length == 0)
                {
                    break;
                }
                if (index == 0 && (line.StartsWith(PlaytestHeader) || line.StartsWith(PageHeader)))
                {
                    file.m_Header = line;
                    continue;
                }
                if (file.m_Challenger == null && line.StartsWith(ChallengerPrefix))
                {
                    file.m_Challenger = line.Substring(ChallengerPrefix.Length);
                    continue;
                }
                string name;
                string value;
                bool export = Export(line, out name, out value);
                if (export)
                {
                    file.m_Values[name] = value;
                }
                file.m_Lines.Add(export && Array.IndexOf(Owned, name) >= 0 ? new Line { Variable = name } : new Line { Text = line });
            }
            return file;
        }

        // The header line the settings file writer or the page wrote; null without one.
        public string Header => m_Header;
        public bool WrittenByPage => m_Header != null && m_Header.StartsWith(PageHeader);
        // The challenger's spec in the "# challenger:" comment the settings file writer writes beside the agent line; null
        // without one (Practice's own form).
        public string Challenger => m_Challenger;
        public bool IsEmpty => m_Header == null && m_Challenger == null && m_Lines.Count == 0;

        // The value the file exports for the variable (the last export, as bash and read_env take it); null when
        // it exports none.
        public string Get(string variable)
        {
            string value;
            return m_Values.TryGetValue(variable, out value) ? value : null;
        }

        public void Set(string variable, string value)
        {
            int order = Array.IndexOf(Owned, variable);
            if (order < 0)
            {
                throw new ArgumentException($"The settings page does not write {variable}");
            }
            if (!m_Values.ContainsKey(variable))
            {
                m_Lines.Insert(Place(order), new Line { Variable = variable });
            }
            m_Values[variable] = value;
        }

        // Where write_env would put the page's order-th variable: before the first of the page's lines that
        // comes after it in write_env's order, else after the last of them, else after the last export line
        // (the agent's), else after the comments.
        private int Place(int order)
        {
            int lastOwned = -1;
            int lastExport = -1;
            for (int index = 0; index < m_Lines.Count; index++)
            {
                string variable = m_Lines[index].Variable;
                if (variable != null && Array.IndexOf(Owned, variable) > order)
                {
                    return index;
                }
                if (variable != null)
                {
                    lastOwned = index;
                }
                else if (m_Lines[index].Text.StartsWith("export "))
                {
                    lastExport = index;
                }
            }
            return (lastOwned >= 0 ? lastOwned : lastExport) + 1;
        }

        // The file as the page writes it, with its header stamped at utc; lines end in \n (bash sources it).
        public string Render(DateTime utc)
        {
            StringBuilder text = new StringBuilder();
            text.Append(PageHeader + " (" + utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) + "); source it or run scripts/run-local.sh; " +
                        "the registered form is env.registered\n");
            if (m_Challenger != null)
            {
                text.Append(ChallengerPrefix + m_Challenger + "\n");
            }
            foreach (Line line in m_Lines)
            {
                text.Append((line.Variable == null ? line.Text : "export " + line.Variable + "=" + Quote(m_Values[line.Variable])) + "\n");
            }
            return text.ToString();
        }

        // name and value of an `export NAME=value` line as the settings file writer read_env takes it; false for any other line.
        public static bool Export(string line, out string name, out string value)
        {
            name = value = null;
            List<string> words = Words(line);
            if (words.Count < 2 || words[0] != "export" || words[1].IndexOf('=') < 0)
            {
                return false;
            }
            int equals = words[1].IndexOf('=');
            name = words[1].Substring(0, equals);
            value = words[1].Substring(equals + 1);
            return true;
        }

        // Python's shlex.quote: the value as it is when every character is safe, else in single quotes.
        public static string Quote(string value)
        {
            if (value.Length == 0)
            {
                return "''";
            }
            bool safe = value.All(c => c < 128 && (char.IsLetterOrDigit(c) || c == '_' || "@%+=:,./-".IndexOf(c) >= 0));
            return safe ? value : "'" + value.Replace("'", "'\"'\"'") + "'";
        }

        // The words of one line as Python's shlex.split(line, comments=True) splits it (POSIX mode): single
        // quotes are literal, a backslash escapes the next character outside quotes and only " and \ inside
        // double quotes, an unquoted # starts a comment.
        public static List<string> Words(string line)
        {
            List<string> words = new List<string>();
            StringBuilder word = new StringBuilder();
            bool inWord = false;
            char quote = '\0';
            for (int index = 0; index < line.Length; index++)
            {
                char c = line[index];
                if (quote == '\'')
                {
                    if (c == '\'')
                    {
                        quote = '\0';
                    }
                    else
                    {
                        word.Append(c);
                    }
                }
                else if (quote == '"')
                {
                    if (c == '"')
                    {
                        quote = '\0';
                    }
                    else if (c == '\\' && index + 1 < line.Length && (line[index + 1] == '"' || line[index + 1] == '\\'))
                    {
                        word.Append(line[++index]);
                    }
                    else
                    {
                        word.Append(c);
                    }
                }
                else if (c == ' ' || c == '\t')
                {
                    if (inWord)
                    {
                        words.Add(word.ToString());
                        word.Length = 0;
                        inWord = false;
                    }
                }
                else if (c == '#')
                {
                    break;
                }
                else
                {
                    inWord = true;
                    if (c == '\'' || c == '"')
                    {
                        quote = c;
                    }
                    else if (c == '\\' && index + 1 < line.Length)
                    {
                        word.Append(line[++index]);
                    }
                    else
                    {
                        word.Append(c);
                    }
                }
            }
            if (inWord)
            {
                words.Add(word.ToString());
            }
            return words;
        }
    }

    // One change the page made or refused.
    public sealed class SettingChange
    {
        public Setting Setting;
        public string Value;
        // Why the page did not make it; null when made.
        public string Refusal;

        // A next-game value to put in force now (the process environment, and PracticeAI's clock).
        public bool Live => Refusal == null && Setting.Timing == SettingTiming.NextGame;
    }

    // What the page shows and changes: the values in force, the playtest file, and the restart values that wait.
    public sealed class SettingsModel
    {
        // The values this client started with (its environment then).
        private readonly Dictionary<string, string> m_Started;
        // The next-game values changed since the start.
        private readonly Dictionary<string, string> m_Changed = new Dictionary<string, string>();
        public PlaytestFile Playtest { get; private set; }

        public SettingsModel(IDictionary<string, string> started, PlaytestFile file)
        {
            m_Started = new Dictionary<string, string>(started);
            Playtest = file;
        }

        // The playtest file as it is on disk now (the page reads it each time it opens); the values in force stay.
        public void Reload(PlaytestFile file)
        {
            Playtest = file;
        }

        private string DefaultFor(Setting setting)
        {
            if (setting == ModSettings.SearchBudget && m_Started.TryGetValue(V2SearchTiers.DefaultVariable, out string budget))
            {
                return V2SearchTiers.Resolve(budget).Name;
            }
            return setting.Default;
        }

        // The value in force: for a next-game setting the one the next game uses, for a restart setting the one
        // this client started with. As written; Setting.Reads gives what the mod makes of it.
        public string Current(Setting setting)
        {
            string value;
            if (setting.Timing == SettingTiming.NextGame && m_Changed.TryGetValue(setting.Variable, out value))
            {
                return value;
            }
            return m_Started.TryGetValue(setting.Variable, out value) && !string.IsNullOrEmpty(value) ? value : DefaultFor(setting);
        }

        // The value the client's next start reads: the file's, else the default.
        public string Saved(Setting setting)
        {
            string saved = Playtest.Get(setting.Variable);
            if (saved == null && (setting == ModSettings.Difficulty || setting == ModSettings.OpponentDeck ||
                                  setting == ModSettings.SearchBudget || setting == ModSettings.DevOverlay))
            {
                return Current(setting);
            }
            return saved ?? setting.Default;
        }

        // The restart values the file changes, which wait for the next start.
        public List<Setting> PendingRestart
        {
            get
            {
                return ModSettings.All.Where(setting => setting.Timing == SettingTiming.Restart && setting.Reads(Saved(setting)) != setting.Reads(Current(setting))).ToList();
            }
        }

        // Writes value into the file and, for a next-game setting, puts it in force; refuses a value the setting
        // does not allow. A refused change changes nothing.
        public SettingChange Set(Setting setting, string value)
        {
            SettingChange change = new SettingChange { Setting = setting, Value = value };
            change.Refusal = setting.Refusal(value);
            if (change.Refusal != null)
            {
                return change;
            }
            Playtest.Set(setting.Variable, value);
            if (setting.Timing == SettingTiming.NextGame)
            {
                m_Changed[setting.Variable] = value;
            }
            return change;
        }

        // One click of the page against the file on disk: the file is read again first, so values that
        // another writer changed while the page was open stay; then the change and the save.
        // unsaved: null when the file is written, else why not (the change stands in the model either way).
        public SettingChange Click(PlaytestStore store, Setting setting, string value, DateTime utc, out string unsaved)
        {
            unsaved = null;
            Reload(store.Load());
            SettingChange change = Set(setting, value);
            if (change.Refusal != null)
            {
                return change;
            }
            try
            {
                store.Save(Playtest, utc);
            }
            catch (Exception ex)
            {
                unsaved = ex.Message;
            }
            return change;
        }

        // The registered form back: the file becomes registered, and each next-game value whose meaning differs
        // takes the registered value (the default when the form does not set it). Returns those live changes;
        // the restart values wait for the next start (PendingRestart).
        public List<SettingChange> Reset(PlaytestFile registered)
        {
            Playtest = registered;
            List<SettingChange> live = new List<SettingChange>();
            foreach (Setting setting in ModSettings.All.Where(setting => setting.Timing == SettingTiming.NextGame))
            {
                string value = registered.Get(setting.Variable) ?? DefaultFor(setting);
                if (setting.Reads(value) != setting.Reads(Current(setting)))
                {
                    m_Changed[setting.Variable] = value;
                    live.Add(new SettingChange { Setting = setting, Value = value });
                }
            }
            return live;
        }
    }

    // The playtest file on disk, and the registered form the page keeps beside it (env.registered): the file as
    // the file held before the first edit, or an empty copy for the defaults. An explicit reset
    // restores that saved form.
    public sealed class PlaytestStore
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        public readonly string Path;

        public PlaytestStore(string path)
        {
            Path = path;
        }

        public string RegisteredPath => Path + ".registered";

        public PlaytestFile Load()
        {
            return PlaytestFile.Parse(File.Exists(Path) ? File.ReadAllText(Path, Utf8) : null);
        }

        // The registered form: the copy the page kept, else the file itself when the page did not write it (no
        // file: the defaults); null when the page wrote the file and the copy is gone.
        public PlaytestFile Registered()
        {
            if (File.Exists(RegisteredPath))
            {
                return PlaytestFile.Parse(Text(RegisteredPath));
            }
            PlaytestFile file = Load();
            return file.WrittenByPage ? null : file;
        }

        // Writes the file with the page's header stamped at utc. Before the first write over a file the page
        // did not write, it keeps that file as the registered form.
        public void Save(PlaytestFile file, DateTime utc)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
            if (!File.Exists(RegisteredPath))
            {
                if (!File.Exists(Path))
                {
                    Write(RegisteredPath, new byte[0]);
                }
                else if (!Load().WrittenByPage)
                {
                    Write(RegisteredPath, File.ReadAllBytes(Path));
                }
            }
            Write(Path, Utf8.GetBytes(file.Render(utc)));
        }

        // Puts the registered form back as it was written (an empty copy: no file) and drops the copy. Returns the
        // file now in place; null, changing nothing, when the page wrote the file and kept no copy.
        public PlaytestFile Reset()
        {
            if (File.Exists(RegisteredPath))
            {
                byte[] bytes = File.ReadAllBytes(RegisteredPath);
                if (bytes.Length == 0)
                {
                    File.Delete(Path);
                }
                else
                {
                    Write(Path, bytes);
                }
                File.Delete(RegisteredPath);
                return PlaytestFile.Parse(bytes.Length == 0 ? null : Utf8.GetString(bytes));
            }
            PlaytestFile file = Load();
            return file.WrittenByPage ? null : file;
        }

        // The copy's text; null for an empty copy (no file).
        private static string Text(string path)
        {
            string text = File.ReadAllText(path, Utf8);
            return text.Length == 0 ? null : text;
        }

        // bytes into path whole or not at all: written beside it, then moved over it, so run-local.sh or
        // the settings file writer never read half a file.
        private static void Write(string path, byte[] bytes)
        {
            string next = path + ".tmp";
            File.WriteAllBytes(next, bytes);
            if (File.Exists(path))
            {
                File.Replace(next, path, null);
            }
            else
            {
                File.Move(next, path);
            }
        }
    }
}

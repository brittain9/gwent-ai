using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;

namespace GwentAI.Practice
{
    // The settings page in the client : an IMGUI window over the
    // menus that a key opens and closes. It lists the playtest file's values (ModSettings), puts a next-game change
    // in force at once (the process environment the mod's readers read, and PracticeAI's clock from the next game),
    // and saves every change to the file in the settings file writer's format. GwentAIMod calls Update each frame and
    // Draw from OnGUI. Never in a match: the page closes there, and the key shows a notice.
    public sealed class SettingsPage
    {
        // AppMatchState loads this scene for a match and unloads it after.
        private const string MatchScene = "Gameplay";
        private const int WindowId = 0x47574149;
        private const float Width = 660;
        private const float LabelWidth = 150;
        private static readonly int[] Presets = { 5000, 10000, 15000, 20000 };

        private readonly KeyCode m_Key;
        private readonly PlaytestStore m_Store;
        private readonly SettingsModel m_Model;
        private readonly Action<string> m_Log;
        private readonly string m_Mods;
        // Whether this client's search workers started on the native engine.
        private readonly bool m_NativeAtStart;
        // The input modules this page turned off; on again when it closes.
        private readonly List<BaseInputModule> m_Blocked = new List<BaseInputModule>();
        private readonly HashSet<string> m_Logged = new HashSet<string>();
        private bool m_Open;
        private Rect m_Window;
        private float m_Scale = 1;
        private string m_Status;
        private string m_Decks;
        private float m_NoticeUntil;
        // A click's change, run after the window's last control: IMGUI lays out each event's controls first, so a
        // change in the middle of an event would change the controls after it.
        private Action m_Click;
        private GUIStyle m_Heading;

        private SettingsPage(KeyCode key, PlaytestStore store, SettingsModel model, string mods, bool nativeAtStart, Action<string> log)
        {
            m_Key = key;
            m_Store = store;
            m_Model = model;
            m_Mods = mods;
            m_NativeAtStart = nativeAtStart;
            m_Log = log;
        }

        // The page, when the session names the playtest file (GWENT_PLAYTEST_FILE) and the key is not "off";
        // else null. Before Practice installs, so the values it records as the start's are the session's.
        public static SettingsPage Create(Action<string> log)
        {
            string named = Environment.GetEnvironmentVariable(ModSettings.FileVariable);
            if (string.IsNullOrEmpty(named))
            {
                return null;
            }
            string keyName = Environment.GetEnvironmentVariable(ModSettings.KeyVariable);
            if (keyName == "off")
            {
                log($"GwentAI settings page: off ({ModSettings.KeyVariable}=off)");
                return null;
            }
            KeyCode key = Key(keyName, log);
            string path = ModSettings.ClientPath(named);
            Dictionary<string, string> started = new Dictionary<string, string>();
            foreach (Setting setting in ModSettings.All)
            {
                started[setting.Variable] = Environment.GetEnvironmentVariable(setting.Variable);
            }
            PlaytestStore store = new PlaytestStore(path);
            SettingsModel model = new SettingsModel(started, PlaytestFile.Parse(null));
            string mods = Path.GetDirectoryName(typeof(SettingsPage).Assembly.Location);
            bool native = Environment.GetEnvironmentVariable(ModSettings.NativeWorkersVariable) == "1";
            log($"GwentAI settings page: {key} opens it between games; changes are saved to {path}");
            return new SettingsPage(key, store, model, mods, native, log);
        }

        private static KeyCode Key(string name, Action<string> log)
        {
            if (string.IsNullOrEmpty(name))
            {
                return (KeyCode)Enum.Parse(typeof(KeyCode), ModSettings.DefaultKey);
            }
            try
            {
                return (KeyCode)Enum.Parse(typeof(KeyCode), name, true);
            }
            catch (ArgumentException)
            {
                log($"GwentAI settings page: {ModSettings.KeyVariable}={name} is not a key name (UnityEngine.KeyCode); {ModSettings.DefaultKey} opens the page");
                return (KeyCode)Enum.Parse(typeof(KeyCode), ModSettings.DefaultKey);
            }
        }

        // Each frame, on the main thread: the key, and a match that starts under an open page.
        public void Update()
        {
            try
            {
                bool pressed = Input.GetKeyDown(m_Key);
                if (!pressed && !m_Open)
                {
                    return;
                }
                bool match = SceneManager.GetSceneByName(MatchScene).isLoaded;
                if (pressed && m_Open)
                {
                    Close();
                }
                else if (pressed && match)
                {
                    m_NoticeUntil = Time.realtimeSinceStartup + 4;
                }
                else if (pressed)
                {
                    Open();
                }
                else if (match)
                {
                    Close();
                }
                if (m_Open)
                {
                    Block();
                }
            }
            catch (Exception ex)
            {
                Fail("key", ex);
            }
        }

        // From OnGUI: nothing while the page is closed and no notice shows.
        public void Draw()
        {
            if (!m_Open && Time.realtimeSinceStartup >= m_NoticeUntil)
            {
                return;
            }
            Matrix4x4 matrix = GUI.matrix;
            try
            {
                m_Scale = Scale();
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(m_Scale, m_Scale, 1));
                if (m_Open)
                {
                    m_Window = GUILayout.Window(WindowId, m_Window, DrawWindow, "GwentAI settings", GUILayout.Width(Width));
                }
                else
                {
                    GUI.Box(new Rect(20, 20, 520, 28), $"GwentAI settings open between games ({m_Key})");
                }
            }
            catch (Exception ex)
            {
                Fail("draw", ex);
            }
            finally
            {
                GUI.matrix = matrix;
            }
        }

        private void Open()
        {
            m_Model.Reload(m_Store.Load());
            m_Decks = Decks(m_Mods);
            m_Status = null;
            m_Scale = Scale();
            m_Window = new Rect(Mathf.Max(0, (Screen.width / m_Scale - Width) / 2), 40, Width, 0);
            m_Open = true;
        }

        // The window's scale: 1 at 1080 pixels high, so it stays readable on a high-density screen.
        private static float Scale()
        {
            return Mathf.Max(1f, Screen.height / 1080f);
        }

        private void Close()
        {
            m_Open = false;
            Unblock();
        }

        // Clicks on an IMGUI window reach the client's own UI too. While the page is open, the event system's
        // input modules are off and the event system drops its current one, as the client's InputManager does
        // when the mouse goes away (TurnEventSystemOff); again each frame if the client turned one on.
        private void Block()
        {
            EventSystem system = EventSystem.current;
            if (system == null)
            {
                return;
            }
            bool changed = false;
            foreach (BaseInputModule module in system.GetComponents<BaseInputModule>())
            {
                if (module.enabled)
                {
                    module.enabled = false;
                    if (!m_Blocked.Contains(module))
                    {
                        m_Blocked.Add(module);
                    }
                    changed = true;
                }
            }
            if (changed)
            {
                system.enabled = false;
                system.enabled = true;
            }
        }

        // The modules this page turned off, on again; the event system takes one at its next update.
        private void Unblock()
        {
            foreach (BaseInputModule module in m_Blocked)
            {
                try
                {
                    if (module != null)
                    {
                        module.enabled = true;
                    }
                }
                catch (Exception ex)
                {
                    Fail("unblock", ex);
                }
            }
            m_Blocked.Clear();
        }

        private void DrawWindow(int id)
        {
            try
            {
                GUILayout.Label("Each click is saved to the playtest file. Most values work from the next game; Arena and the coach after a client restart.");
                Fixed("Opponent", Opponent(), "set before launching");
                Fixed("AI decks", m_Decks, "set before launching");
                Fixed("Native workers", NativeWorkers(), "set before launching");
                Fixed("Difficulty", PracticeAI.Tier?.Name ?? "hard (no tier)", "GWENT_AI_TIER before launching");
                Heading("From the next game");
                ClockRow();
                ChoiceRow(ModSettings.EmotesOn);
                ChoiceRow(ModSettings.EmoteRate);
                ChoiceRow(ModSettings.ProfilesOn);
                ChoiceRow(ModSettings.ArenaDraftPicker);
                ChoiceRow(ModSettings.CoachHint);
                Heading("After a client restart");
                ChoiceRow(ModSettings.ArenaOn);
                ChoiceRow(ModSettings.CoachOn);
                List<Setting> pending = m_Model.PendingRestart;
                if (pending.Count > 0)
                {
                    GUILayout.Label("Restart the client to apply: " +
                                    string.Join("; ", pending.Select(setting => $"{setting.Label} {Name(setting, m_Model.Current(setting))} -> {Name(setting, m_Model.Saved(setting))}").ToArray()));
                }
                GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Reset to the registered form"))
                {
                    m_Click = Reset;
                }
                if (GUILayout.Button($"Close ({m_Key})"))
                {
                    m_Click = Close;
                }
                GUILayout.EndHorizontal();
                if (m_Status != null)
                {
                    GUILayout.Label(m_Status);
                }
                GUI.DragWindow();
                Action click = m_Click;
                m_Click = null;
                click?.Invoke();
            }
            catch (Exception ex)
            {
                Fail("page", ex);
            }
        }

        private void Heading(string text)
        {
            GUILayout.Space(6);
            m_Heading = m_Heading ?? new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold };
            GUILayout.Label(text, m_Heading);
        }

        private static void Fixed(string label, string value, string how)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(LabelWidth));
            GUILayout.Label($"{value}  (change: {how})");
            GUILayout.EndHorizontal();
        }

        private void ClockRow()
        {
            Setting clock = ModSettings.ThinkTime;
            GUILayout.BeginHorizontal();
            GUILayout.Label(clock.Label, GUILayout.Width(LabelWidth));
            if (PracticeAI.WorkBudget)
            {
                GUILayout.Label("set by the opponent's work budget (its spec), not the clock");
                GUILayout.EndHorizontal();
                return;
            }
            int ms = Milliseconds(m_Model.Saved(clock));
            if (GUILayout.Button("-", GUILayout.Width(28)))
            {
                Click(clock, clock.StepFrom(ms, -1).ToString(CultureInfo.InvariantCulture));
            }
            GUILayout.Label(Seconds(ms), GUILayout.Width(64));
            if (GUILayout.Button("+", GUILayout.Width(28)))
            {
                Click(clock, clock.StepFrom(ms, 1).ToString(CultureInfo.InvariantCulture));
            }
            foreach (int preset in Presets)
            {
                if (GUILayout.Button(Seconds(preset)))
                {
                    Click(clock, preset.ToString(CultureInfo.InvariantCulture));
                }
            }
            GUILayout.EndHorizontal();
            double extend = PracticeAI.Settings != null ? Math.Max(1, PracticeAI.Settings.Extend) : DefaultPlay.ThinkExtend;
            string now = Milliseconds(m_Model.Current(clock)) != ms ? $"; now {Seconds(Milliseconds(m_Model.Current(clock)))}" : "";
            // A tier scales the base clock (Tiers.Clock); the line shows the clock it plays.
            int played = Tiers.Clock(PracticeAI.Tier, ms);
            string tier = played != ms ? $" ({PracticeAI.Tier.Name}: {Seconds(played)} a play)" : "";
            GUILayout.Label($"Most plays stop from {Seconds(played / 2)}, hard ones run to {Seconds((int)(played * extend))}{tier}; {clock.Min / 1000} to {clock.Max / 1000} s{now}");
        }

        private void ChoiceRow(Setting setting)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(setting.Label, GUILayout.Width(LabelWidth));
            string saved = m_Model.Saved(setting);
            int index = setting.ChoiceIndex(saved);
            int picked = GUILayout.Toolbar(index, setting.ChoiceLabels, GUILayout.Width(80 * setting.Choices.Length));
            if (picked != index && picked >= 0)
            {
                Click(setting, setting.Choices[picked]);
            }
            string current = m_Model.Current(setting);
            if (setting.Reads(current) != setting.Reads(saved))
            {
                GUILayout.Label($"now {Name(setting, current)}");
            }
            GUILayout.EndHorizontal();
        }

        private void Click(Setting setting, string value)
        {
            m_Click = () => Change(setting, value);
        }

        // One click: the model's change, in force at once when it is a next-game value, then saved.
        private void Change(Setting setting, string value)
        {
            try
            {
                // The file is read again first: another writer's change while the page is open stays.
                string unsaved;
                SettingChange change = m_Model.Click(m_Store, setting, value, DateTime.UtcNow, out unsaved);
                if (change.Refusal != null)
                {
                    m_Status = "Not changed: " + change.Refusal;
                    return;
                }
                if (change.Live)
                {
                    Apply(change);
                }
                string when = setting.Timing == SettingTiming.NextGame
                    ? setting == ModSettings.ArenaDraftPicker ? "from the next arena draft" : "from the next game"
                    : "at the next client start";
                m_Log($"GwentAI settings page: {setting.Variable}={value} {when}");
                if (unsaved != null)
                {
                    m_Log("GwentAI settings page: could not save the playtest file: " + unsaved);
                }
                m_Status = $"{setting.Label}: {Name(setting, value)} {when}" + (unsaved == null ? "" : $"; not saved ({unsaved}), in force in this client only");
            }
            catch (Exception ex)
            {
                Fail("change", ex);
            }
        }

        private void Reset()
        {
            try
            {
                PlaytestFile registered = m_Store.Reset();
                if (registered == null)
                {
                    m_Status = "No registered form is kept (the page wrote the file and env.registered is gone): restart with your saved settings";
                    return;
                }
                List<SettingChange> live = m_Model.Reset(registered);
                foreach (SettingChange change in live)
                {
                    Apply(change);
                }
                int pending = m_Model.PendingRestart.Count;
                m_Log($"GwentAI settings page: the registered form is back ({live.Count} values from the next game, {pending} at the next start)");
                m_Status = $"The registered form is back: {live.Count} values change from the next game, {pending} at the next client start";
            }
            catch (Exception ex)
            {
                Fail("reset", ex);
            }
        }

        // A next-game value in force: in the process environment, which the mod's readers read at each game
        // (Emotes, Profiles, the coach's hint delay) and draft (ArenaMatch), and for the clock, PracticeAI's
        // setting for the next game.
        private void Apply(SettingChange change)
        {
            Environment.SetEnvironmentVariable(change.Setting.Variable, change.Value);
            int ms;
            if (change.Setting == ModSettings.ThinkTime && int.TryParse(change.Value, NumberStyles.None, CultureInfo.InvariantCulture, out ms) && ms > 0)
            {
                PracticeAI.ThinkMsFromNextGame(ms);
            }
        }

        private string Opponent()
        {
            string running = PracticeAI.Label ?? (PracticeAI.Installed ? "Practice's own form" : "the client's AI (Practice AI not installed)");
            // the settings file writer writes the challenger comment exactly when it writes the agent line.
            string next = m_Model.Playtest.Challenger;
            bool differs = PracticeAI.Installed && (next ?? "") != (PracticeAI.Label ?? "");
            return differs ? $"{running}; next start: {next ?? "Practice's own form"}" : running;
        }

        // How this client's search workers run, and how the next start's will when the file says otherwise.
        private string NativeWorkers()
        {
            bool next = m_Model.Playtest.Get(ModSettings.NativeWorkersVariable) == "1";
            string now = m_NativeAtStart ? "native engine" : "managed (C#)";
            return next == m_NativeAtStart ? now : $"{now}; next start: {(next ? "native engine" : "managed (C#)")}";
        }

        // The AI's deck set as the roster tool installed it beside the mod (deck_roster.py install).
        private static string Decks(string mods)
        {
            try
            {
                string layers = Path.Combine(mods, "GwentAI-layers.json");
                if (!File.Exists(layers))
                {
                    return "no roster installed (the client's Practice decks)";
                }
                JObject data = JObject.Parse(File.ReadAllText(layers));
                JArray decks = data["AiDecks"] as JArray;
                return data["AiDeckSet"] != null ? $"{data["AiDeckSet"]} ({decks?.Count ?? 0} lists)" : "the full roster";
            }
            catch (Exception ex)
            {
                return "unknown (" + ex.Message + ")";
            }
        }

        private static string Name(Setting setting, string value)
        {
            if (setting.IsClock)
            {
                return Seconds(Milliseconds(value));
            }
            int index = setting.ChoiceIndex(value);
            return index >= 0 ? setting.ChoiceLabels[index] : value;
        }

        private static int Milliseconds(string value)
        {
            int ms;
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ms) && ms > 0
                ? ms
                : int.Parse(ModSettings.ThinkTime.Default, CultureInfo.InvariantCulture);
        }

        private static string Seconds(int ms)
        {
            return (ms / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s";
        }

        // A failed handler: logged once, the page closed, the menu's input back.
        private void Fail(string where, Exception ex)
        {
            if (m_Logged.Add(where + ex.GetType().Name + ex.Message))
            {
                m_Log($"GwentAI settings page: {where} failed; the page closes: {ex}");
            }
            m_Open = false;
            if (where != "unblock")
            {
                Unblock();
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CrimsonUI;
using GwentUnity;
using HarmonyLib;
using Localization;
using RedTools;
using UnityEngine.SceneManagement;

namespace GwentAI.Practice
{
    // The native Settings menu owns the tab, switchers, focus, sounds, and scrolling.
    // Mod values still belong to the playtest file.
    public sealed class SettingsPage
    {
        private const string MatchScene = "Gameplay";
        private const SettingsCategory ModCategory = (SettingsCategory)17000;
        private const int FirstModKey = 17000;
        private static SettingsPage s_Page;

        private readonly PlaytestStore m_Store;
        private readonly SettingsModel m_Model;
        private readonly Action<string> m_Log;
        private Menu m_Menu;

        private SettingsPage(string path, Action<string> log)
        {
            var started = new Dictionary<string, string>();
            foreach (Setting setting in ModSettings.All)
            {
                started[setting.Variable] = Environment.GetEnvironmentVariable(setting.Variable);
            }
            started[V2SearchTiers.DefaultVariable] = Environment.GetEnvironmentVariable(V2SearchTiers.DefaultVariable);
            m_Store = new PlaytestStore(path);
            m_Model = new SettingsModel(started, PlaytestFile.Parse(null));
            m_Log = log;
        }

        public static void Install(HarmonyLib.Harmony harmony, Action<string> log)
        {
            string named = ModSettings.EnabledPlaytestFile;
            if (string.IsNullOrEmpty(named))
            {
                return;
            }
            var page = new SettingsPage(ModSettings.ClientPath(named), log);
            harmony.Patch(AccessTools.Method(typeof(UISettingsPanel), "CreateCategories"),
                prefix: new HarmonyMethod(typeof(SettingsPage), nameof(CreateCategoriesPrefix)),
                postfix: new HarmonyMethod(typeof(SettingsPage), nameof(CreateCategoriesPostfix)),
                finalizer: new HarmonyMethod(typeof(SettingsPage), nameof(CreateCategoriesFinalizer)));
            harmony.Patch(AccessTools.Method(typeof(UISettingsInnerPanel), nameof(UISettingsInnerPanel.ShowCategory)),
                postfix: new HarmonyMethod(typeof(SettingsPage), nameof(ShowCategoryPostfix)));
            harmony.Patch(AccessTools.Method(typeof(LocalizationManager), nameof(LocalizationManager.GetTranslationText)),
                prefix: new HarmonyMethod(typeof(SettingsPage), nameof(TranslatePrefix)));
            s_Page = page;
            log($"GwentAI settings: Settings > Mod saves to {page.m_Store.Path}");
        }

        private static void CreateCategoriesPrefix(UISettingsPanel __instance, ref PlatformsSettings settings, out Menu __state)
        {
            __state = null;
            SettingsPage page = s_Page;
            if (page == null || settings?.Categories == null || SceneManager.GetSceneByName(MatchScene).isLoaded)
            {
                return;
            }
            try
            {
                var registry = Singleton<SettingsRegistry>.Instance;
                Menu menu = page.CreateMenu(__instance, registry.Wrappers);
                var categories = new List<PlatformSettingsCategory>(settings.Categories)
                {
                    new PlatformSettingsCategory { Category = ModCategory, Settings = menu.Rows.Select(row => row.PlatformEntry).ToList() }
                };
                // Entry.Init resolves each node here. Remove the temporary registrations even
                // when the native menu throws, so saves of the game's preferences never see these nodes.
                __state = menu;
                menu.Registry.AddRange(menu.Rows.Select(row => (ISettingsNode)row.Node));
                page.m_Menu = menu;
                settings = new PlatformsSettings { Categories = categories };
            }
            catch (Exception ex)
            {
                page.Report("creating the tab", ex);
            }
        }

        private static void CreateCategoriesPostfix(UISettingsPanel __instance, Menu __state)
        {
            if (__state == null)
            {
                return;
            }
            try
            {
                var entries = __instance.GetComponentsInChildren<UISettingsEntry>(true);
                foreach (Row row in __state.Rows)
                {
                    row.Entry = entries.First(entry => ReferenceEquals(entry.Entry, row.PlatformEntry));
                    row.Entry.OptionChanged.AddListener((_, choice) => s_Page.ChangeOption(__state, row, choice));
                    row.UpdateInteractable();
                }
                __instance.OnSettingsHidden.AddListener(() =>
                {
                    if (s_Page.m_Menu == __state)
                    {
                        s_Page.m_Menu = null;
                    }
                });
            }
            catch (Exception ex)
            {
                s_Page.Report("connecting the tab controls", ex);
            }
        }

        private static void CreateCategoriesFinalizer(Menu __state)
        {
            if (__state == null)
            {
                return;
            }
            foreach (Row row in __state.Rows)
            {
                __state.Registry.Remove(row.Node);
            }
        }

        private static void ShowCategoryPostfix(SettingsCategory category)
        {
            SettingsPage page = s_Page;
            Menu menu = page?.m_Menu;
            if (category != ModCategory || menu == null || menu.Panel == null)
            {
                return;
            }
            try
            {
                page.m_Model.Reload(page.m_Store.Load());
                menu.Status = null;
                page.RefreshRows(menu);
            }
            catch (Exception ex)
            {
                page.Report("reading the playtest file", ex);
            }
        }

        private static bool TranslatePrefix(string key, ref string __result)
        {
            Menu menu = s_Page?.m_Menu;
            string text;
            if (key == null || menu == null || !menu.Translations.TryGetValue(key, out text) || menu.Panel == null)
            {
                return true;
            }
            __result = text;
            return false;
        }

        private Menu CreateMenu(UISettingsPanel panel, List<ISettingsNode> registry)
        {
            m_Model.Reload(m_Store.Load());
            var menu = new Menu(panel, registry);
            menu.Translations[$"panel_settings_button_{(int)ModCategory}"] = "Mod";
            menu.Translations[$"panel_settings_category_{(int)ModCategory}"] = "Mod";
            foreach (Setting setting in ModSettings.All)
            {
                string label = setting.Timing == SettingTiming.Restart ? setting.Label + " (restart)" : setting.Label;
                menu.AddRow(label, setting);
                if (setting == ModSettings.SearchBudget)
                {
                    menu.AddRow("Status", read: () => menu.Status ?? PendingStatus());
                }
            }
            menu.AddRow("Opponent", read: Opponent);
            menu.Restore = menu.AddRow("Reset mod settings");
            RefreshRows(menu);
            return menu;
        }

        private void RefreshRows(Menu menu)
        {
            menu.Refreshing = true;
            try
            {
                foreach (Row row in menu.Rows)
                {
                    if (row.Setting != null)
                    {
                        string saved = m_Model.Saved(row.Setting);
                        row.Refresh(menu, row.Setting.SwitcherChoices(saved), row.Setting.SwitcherValue(saved));
                    }
                    else if (row == menu.Restore)
                    {
                        row.Refresh(menu, new List<KeyValuePair<string, string>>
                        {
                            new KeyValuePair<string, string>("", "Keep"),
                            new KeyValuePair<string, string>("restore", "Restore"),
                        }, "");
                    }
                    else
                    {
                        row.Refresh(menu, FixedValue(row.Read()), "");
                    }
                }
            }
            finally
            {
                menu.Refreshing = false;
            }
        }

        private static List<KeyValuePair<string, string>> FixedValue(string label)
        {
            return new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("", label) };
        }

        private void ChangeOption(Menu menu, Row row, string choice)
        {
            if (menu.Refreshing || row.Selected == choice || menu != m_Menu || SceneManager.GetSceneByName(MatchScene).isLoaded)
            {
                return;
            }
            try
            {
                if (row == menu.Restore)
                {
                    RefreshRows(menu);
                    var popup = GwentUIManager.Instance.PopupManager.ShowAcceptCancelPopup("Restore registered settings?",
                        "Restore the mod settings last registered by the launcher.", titleIsLocKey: false, messageIsLocKey: false);
                    popup.OnDialogClosed.AddListener(result =>
                    {
                        if (result == PopupData.EResult.Accept)
                        {
                            Restore(menu);
                        }
                    });
                    return;
                }
                string value = row.Values[choice];
                string unsaved;
                SettingChange change = m_Model.Click(m_Store, row.Setting, value, DateTime.UtcNow, out unsaved);
                if (change.Live)
                {
                    Apply(change);
                }
                string when = row.Setting == ModSettings.ArenaDraftPicker ? "next draft"
                    : row.Setting.Timing == SettingTiming.Restart ? "after a restart" : "next game";
                menu.Status = change.Refusal ?? (unsaved != null ? "Could not save the playtest file"
                    : m_Model.PendingRestart.Count > 0 ? PendingStatus() : $"{row.Setting.Label}: {when}");
                m_Log($"GwentAI settings: {row.Setting.Variable}={value}. {menu.Status} {unsaved}");
            }
            catch (Exception ex)
            {
                Report("changing a setting", ex);
                menu.Status = "Could not change the setting";
            }
            RefreshOpenMenu(menu);
        }

        private void Restore(Menu menu)
        {
            if (menu != m_Menu || menu.Panel == null || SceneManager.GetSceneByName(MatchScene).isLoaded)
            {
                return;
            }
            try
            {
                PlaytestFile registered = m_Store.Reset();
                if (registered == null)
                {
                    menu.Status = "Registered settings are unavailable";
                }
                else
                {
                    foreach (SettingChange change in m_Model.Reset(registered))
                    {
                        Apply(change);
                    }
                    menu.Status = m_Model.PendingRestart.Count > 0 ? "Restored. Restart to apply." : "Registered settings restored";
                }
                m_Log($"GwentAI settings: {menu.Status}");
            }
            catch (Exception ex)
            {
                menu.Status = "Could not restore settings";
                Report("restoring settings", ex);
            }
            RefreshOpenMenu(menu);
        }

        private void RefreshOpenMenu(Menu menu)
        {
            try
            {
                RefreshRows(menu);
            }
            catch (Exception ex)
            {
                Report("refreshing the tab", ex);
            }
        }

        private static void Apply(SettingChange change)
        {
            Environment.SetEnvironmentVariable(change.Setting.Variable, change.Value);
            if (change.Setting == ModSettings.DevOverlay)
            {
                DevOverlay.SetEnabled(change.Value == "1");
            }
        }

        private string PendingStatus()
        {
            var pending = m_Model.PendingRestart;
            return pending.Count == 0 ? "Changes save automatically"
                : "Restart to apply " + string.Join(", ", pending.Select(setting => setting.Label).ToArray());
        }

        private string Opponent()
        {
            return PracticeAI.Installed ? "Gwent AI" : "Built-in AI";
        }

        private void Report(string where, Exception ex)
        {
            m_Log($"GwentAI settings: {where} failed: {ex}");
        }

        private sealed class Menu
        {
            public readonly UISettingsPanel Panel;
            public readonly List<ISettingsNode> Registry;
            public readonly List<Row> Rows = new List<Row>();
            public readonly Dictionary<string, string> Translations = new Dictionary<string, string>();
            public Row Restore;
            public string Status;
            public bool Refreshing;

            public Menu(UISettingsPanel panel, List<ISettingsNode> registry)
            {
                Panel = panel;
                Registry = registry;
            }

            public Row AddRow(string label, Setting setting = null, Func<string> read = null)
            {
                var row = new Row((SettingsKey)(FirstModKey + Rows.Count), setting, read);
                Rows.Add(row);
                Translations[SettingsHelper.GetLocalizationKey(row.PlatformEntry)] = label;
                return row;
            }
        }

        private sealed class Row
        {
            public readonly PlatformSettingsEntry PlatformEntry;
            public readonly SettingsNodeWrapper Node = new SettingsNodeWrapper();
            public readonly Setting Setting;
            public readonly Func<string> Read;
            public readonly Dictionary<string, string> Values = new Dictionary<string, string>();
            public UISettingsEntry Entry;
            public string Selected;

            public Row(SettingsKey key, Setting setting, Func<string> read)
            {
                PlatformEntry = new PlatformSettingsEntry { Setting = key };
                Setting = setting;
                Read = read;
            }

            public void Refresh(Menu menu, List<KeyValuePair<string, string>> choices, string selected)
            {
                Values.Clear();
                var ids = new List<string>(choices.Count);
                for (int i = 0; i < choices.Count; i++)
                {
                    // The stock switcher localizes option keys without digits. Its numeric options are
                    // rendered verbatim, so use letter IDs to separate display text from persisted values.
                    string id = "choice" + (char)('a' + i);
                    ids.Add(id);
                    Values.Add(id, choices[i].Key);
                    menu.Translations[SettingsHelper.WrapKey(PlatformEntry.Setting, id)] = choices[i].Value;
                    if (choices[i].Key == selected)
                    {
                        Selected = id;
                    }
                }
                Node.Create(PlatformEntry.Setting, Selected, ids, shouldSync: false);
                if (Entry != null)
                {
                    Entry.UpdateNode(Node);
                    UpdateInteractable();
                }
            }

            public void UpdateInteractable()
            {
                bool editable = Values.Count > 1;
                Entry.SetInteractable(editable);
                Entry.Switcher.PrevArrow.gameObject.SetActive(editable);
                Entry.Switcher.NextArrow.gameObject.SetActive(editable);
            }
        }
    }
}

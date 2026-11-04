using System;
using GwentAI.Practice;
using GwentGameplay;
using MelonLoader;

[assembly: MelonInfo(typeof(GwentAI.GwentAIMod), "GwentAI", "0.5.0", "gwent-ai", null)]
[assembly: MelonGame("CDProjektRED", "Gwent")]

namespace GwentAI
{
    // Entry point. Practice opponents play with the fair search
    // (GWENT_STOCK_AI=1 keeps the client's own AI), installed on the first
    // frame after the client has loaded its shared game data, before any
    // game. Code that drives Practice itself can turn the install off
    // (PracticeAI.Enabled) in its OnInitializeMelon. The settings page
    // (SettingsPage) runs whenever the session names the playtest file,
    // whoever installs Practice.
    public class GwentAIMod : MelonMod
    {
        // Whether Practice was installed, and whether that was tried.
        private bool m_Practice;
        private bool m_PracticeTried;
        private SettingsPage m_Page;

        public override void OnInitializeMelon()
        {
            // First: the page records the session's values before anything runs.
            try
            {
                m_Page = SettingsPage.Create(LoggerInstance.Msg);
            }
            catch (Exception ex)
            {
                LoggerInstance.Error("GwentAI: the settings page did not start; Practice plays as the playtest file set it. " + ex);
            }
            // Practice: the fair search, unless the stock AI is asked for.
            if (Environment.GetEnvironmentVariable("GWENT_STOCK_AI") == "1")
            {
                PracticeAI.Enabled = false;
                return;
            }
            bool enabled = PracticeAI.Enabled;
            PracticeAI.Enabled = false;
            try
            {
                string mods = System.IO.Path.GetDirectoryName(typeof(GwentAIMod).Assembly.Location);
                Search.CardRoles.Initialize(System.IO.Path.GetDirectoryName(mods));
                PracticeAI.Enabled = enabled;
            }
            catch (Exception ex)
            {
                LoggerInstance.Error("GwentAI could not load its local card data. Practice AI is disabled; run setup to regenerate the data. " + ex);
            }
        }

        // Unity's Mono does not finish quitting while a thread is blocked
        // reading a socket: with search workers connected, the client hung
        // on quit until the workers exited.
        public override void OnApplicationQuit()
        {
            WorkerSearch.CloseAll();
        }

        public override void OnGUI()
        {
            m_Page?.Draw();
        }

        public override void OnUpdate()
        {
            m_Page?.Update();
            if (!m_PracticeTried && PracticeAI.Enabled && GameSharedData.Instance != null)
            {
                // Once: a failed install leaves its error in the log and the
                // client's own AI in Practice.
                m_PracticeTried = true;
                try
                {
                    PracticeAI.Install(HarmonyInstance, LoggerInstance.Msg);
                    m_Practice = true;
                }
                catch (Exception ex)
                {
                    LoggerInstance.Error("GwentAI: the Practice AI did not install, and the client's own AI plays Practice. " + ex);
                }
            }
            if (m_Practice)
            {
                PracticeAI.Update();
            }
        }
    }
}

using System;
using GwentAI.Practice;
using GwentGameplay;
using MelonLoader;

[assembly: MelonInfo(typeof(GwentAI.GwentAIMod), "GwentAI", "1.0.0", "gwent-ai", null)]
[assembly: MelonGame("CDProjektRED", "Gwent")]

namespace GwentAI
{
    // Entry point. Practice opponents play with the fair search
    // (GWENT_STOCK_AI=1 keeps the client's own AI), installed on the first
    // frame after the client has loaded its shared game data, before any
    // game. Code that drives Practice itself can turn the install off
    // (PracticeAI.Enabled) in its OnInitializeMelon. The Mod tab can be
    // enabled independently by a session that names its playtest file.
    public class GwentAIMod : MelonMod
    {
        // Whether Practice was installed, and whether that was tried.
        private bool m_Practice;
        private bool m_PracticeTried;
        private PowerSaver m_PowerSaver;

        public override void OnInitializeMelon()
        {
            try
            {
                FileLogBuffering.Install(HarmonyInstance);
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning("GwentAI: client log buffering did not install. " + ex.Message);
            }
            // The tab records the session's values before Practice installs.
            try
            {
                SettingsPage.Install(HarmonyInstance, LoggerInstance.Msg);
            }
            catch (Exception ex)
            {
                LoggerInstance.Error("GwentAI: the Mod settings tab did not start. " + ex);
            }
            try
            {
                m_PowerSaver = PowerSaver.Create(LoggerInstance.Msg);
            }
            catch (Exception ex)
            {
                LoggerInstance.Error("GwentAI: power saver did not start; client uses default frame pacing. " + ex);
            }
            try
            {
                DevOverlay.Install(LoggerInstance.Msg);
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning("GwentAI: dev overlay did not start. " + ex.Message);
            }
            try
            {
                LocalProgression.Install(HarmonyInstance, LoggerInstance.Warning);
            }
            catch (Exception ex)
            {
                LoggerInstance.Error("GwentAI: local player progression did not start. " + ex);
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

        public override void OnUpdate()
        {
            m_PowerSaver?.Update();
            LocalProgression.Update();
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

using System;
using System.Globalization;
using GwentUnity;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace GwentAI.Practice
{
    // Client frame pacing and optional graphics overrides. The native pacing
    // remains in effect whenever the current window/scene has no explicit cap.
    public sealed class PowerSaver
    {
        private const string MatchScene = "Gameplay";
        private const int DefaultMenuFps = 60;
        private const int DefaultBackgroundFps = 10;
        private const float RecheckSeconds = 0.5f;

        private readonly int m_ForegroundFps;
        private readonly int m_MenuFps;
        private readonly int m_BackgroundFps;
        private readonly bool m_DisableMsaa;
        private readonly bool m_LowPower;
        private readonly Action<string> m_Log;

        private bool? m_LastFocused;
        private bool m_SceneChanged;
        private bool m_InMatch;
        private int m_AppliedFps;
        private int m_NativeFps;
        private int m_NativeVSync;
        private ISettingsNode m_StockQuality;
        private float m_NextCheck;
        private bool m_Failed;

        private PowerSaver(int foregroundFps, int menuFps, int backgroundFps, bool disableMsaa, bool lowPower, Action<string> log)
        {
            m_ForegroundFps = foregroundFps;
            m_MenuFps = menuFps;
            m_BackgroundFps = backgroundFps;
            m_DisableMsaa = disableMsaa || lowPower;
            m_LowPower = lowPower;
            m_Log = log;
            if (menuFps > 0)
            {
                m_SceneChanged = true;
                SceneManager.sceneLoaded += OnSceneLoaded;
                SceneManager.sceneUnloaded += OnSceneUnloaded;
            }
        }

        public static PowerSaver Create(Action<string> log)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GWENT_BENCH"))
                || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                return null;
            }
            int fg = ParseFrameLimit(Environment.GetEnvironmentVariable("GWENT_FPS"), 0);
            int menu = ParseFrameLimit(Environment.GetEnvironmentVariable("GWENT_MENU_FPS"), DefaultMenuFps);
            int bg = ParseFrameLimit(Environment.GetEnvironmentVariable("GWENT_BG_FPS"), DefaultBackgroundFps);
            bool disableMsaa = Environment.GetEnvironmentVariable("GWENT_MSAA") == "0";
            bool lowPower = Environment.GetEnvironmentVariable("GWENT_LOW_POWER") == "1";
            if (fg <= 0 && menu <= 0 && bg <= 0 && !disableMsaa && !lowPower)
            {
                return null;
            }
            PowerSaver saver = new PowerSaver(fg, menu, bg, disableMsaa, lowPower, log);
            log($"GwentAI power saver: fg={(fg > 0 ? fg + "fps" : "default")} "
                + $"menu={(menu > 0 ? menu + "fps" : "default")} "
                + $"bg={(bg > 0 ? bg + "fps" : "off")} "
                + $"msaa={(saver.m_DisableMsaa ? "off" : "default")} "
                + $"low_power={(lowPower ? "on" : "off")}");
            return saver;
        }

        public void Update()
        {
            if (m_Failed)
            {
                return;
            }
            try
            {
                bool focused = Application.isFocused;
                bool stateChanged = focused != m_LastFocused || m_SceneChanged;
                if (!stateChanged && m_AppliedFps == 0 && !m_DisableMsaa)
                {
                    return;
                }
                float now = Time.realtimeSinceStartup;
                if (!stateChanged && now < m_NextCheck)
                {
                    return;
                }
                if (m_SceneChanged)
                {
                    m_InMatch = SceneManager.GetSceneByName(MatchScene).isLoaded;
                    m_SceneChanged = false;
                }
                m_LastFocused = focused;
                m_NextCheck = now + RecheckSeconds;
                Apply(focused, m_InMatch);
            }
            catch (Exception ex)
            {
                m_Failed = true;
                if (m_MenuFps > 0)
                {
                    SceneManager.sceneLoaded -= OnSceneLoaded;
                    SceneManager.sceneUnloaded -= OnSceneUnloaded;
                }
                m_StockQuality?.NodeSaved.RemoveListener(OnStockQualitySaved);
                try
                {
                    ApplyFrameLimit(0);
                }
                catch (Exception restoreError)
                {
                    m_Log?.Invoke("GwentAI could not restore native frame pacing: " + restoreError.Message);
                }
                m_Log?.Invoke("GwentAI power saver disabled after error: " + ex.Message);
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode) => m_SceneChanged = true;

        private void OnSceneUnloaded(Scene scene) => m_SceneChanged = true;

        private void OnStockQualitySaved(ISettingsNode node)
        {
            if (m_AppliedFps > 0)
            {
                // The stock settings menu can explicitly select VSync Off while
                // our cap has already set the same Unity value.
                m_NativeVSync = QualitySettings.vSyncCount;
                m_NextCheck = 0;
            }
        }

        private void Apply(bool focused, bool inMatch)
        {
            int targetFps = !inMatch && m_MenuFps > 0 ? m_MenuFps : m_ForegroundFps;
            if (!focused && m_BackgroundFps > 0)
            {
                targetFps = targetFps > 0 ? Math.Min(targetFps, m_BackgroundFps) : m_BackgroundFps;
            }
            if ((targetFps > 0 || m_AppliedFps > 0) && m_StockQuality == null && Singleton<SettingsRegistry>.IsSpawned)
            {
                var settings = Singleton<SettingsRegistry>.Instance;
                if (settings != null && settings.IsInitialized)
                {
                    m_StockQuality = settings.GetNodeForKey(SettingsKey.UNITY_QUALITY);
                    m_StockQuality?.NodeSaved.AddListener(OnStockQualitySaved);
                    if (m_AppliedFps > 0)
                    {
                        // Stock initialization can set VSync Off without a save
                        // event while the cap has already set the same value.
                        string vSync = settings.GetNodeForKey(SettingsKey.VSYNC)?.GetValueAsString();
                        m_NativeVSync = vSync switch
                        {
                            "none" => 0,
                            "full" => 1,
                            "half" => 2,
                            _ => m_NativeVSync
                        };
                    }
                }
            }
            ApplyFrameLimit(targetFps);
            if (m_DisableMsaa && QualitySettings.antiAliasing != 0)
            {
                QualitySettings.antiAliasing = 0;
            }
            if (m_LowPower)
            {
                if (QualitySettings.shadows != ShadowQuality.Disable)
                {
                    QualitySettings.shadows = ShadowQuality.Disable;
                }
                if (QualitySettings.anisotropicFiltering != AnisotropicFiltering.Disable)
                {
                    QualitySettings.anisotropicFiltering = AnisotropicFiltering.Disable;
                }
                if (QualitySettings.pixelLightCount > 1)
                {
                    QualitySettings.pixelLightCount = 1;
                }
                if (QualitySettings.softParticles)
                {
                    QualitySettings.softParticles = false;
                }
                if (QualitySettings.realtimeReflectionProbes)
                {
                    QualitySettings.realtimeReflectionProbes = false;
                }
                if (QualitySettings.particleRaycastBudget > 4)
                {
                    QualitySettings.particleRaycastBudget = 4;
                }
                if (QualitySettings.masterTextureLimit != 0)
                {
                    QualitySettings.masterTextureLimit = 0;
                }
            }
        }

        private void ApplyFrameLimit(int targetFps)
        {
            if (targetFps == 0 && m_AppliedFps == 0)
            {
                return;
            }
            int currentFps = Application.targetFrameRate;
            int currentVSync = QualitySettings.vSyncCount;
            if (m_AppliedFps == 0 || currentFps != m_AppliedFps)
            {
                m_NativeFps = currentFps;
            }
            if (m_AppliedFps == 0 || currentVSync != 0)
            {
                m_NativeVSync = currentVSync;
            }

            int nextFps = targetFps > 0 ? targetFps : m_NativeFps;
            int nextVSync = targetFps > 0 ? 0 : m_NativeVSync;
            if (currentFps != nextFps)
            {
                Application.targetFrameRate = nextFps;
            }
            // Record a successful FPS override before the VSync write so the
            // error handler can restore it if that second write fails.
            if (targetFps > 0)
            {
                m_AppliedFps = targetFps;
            }
            if (currentVSync != nextVSync)
            {
                QualitySettings.vSyncCount = nextVSync;
            }
            if (targetFps == 0)
            {
                m_AppliedFps = 0;
            }
        }

        private static int ParseFrameLimit(string raw, int fallback)
        {
            int parsed;
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed >= 0
                ? parsed
                : fallback;
        }
    }
}

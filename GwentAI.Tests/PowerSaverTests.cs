using System;
using GwentAI.Practice;
using GwentUnity;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Xunit;

namespace GwentAI.Tests
{
    public sealed class PowerSaverTests : IDisposable
    {
        private static readonly string[] s_Variables =
        {
            "GWENT_BENCH", "GWENT_FPS", "GWENT_MENU_FPS", "GWENT_BG_FPS", "GWENT_MSAA", "GWENT_LOW_POWER"
        };
        private readonly string[] m_Previous;

        public PowerSaverTests()
        {
            m_Previous = Array.ConvertAll(s_Variables, Environment.GetEnvironmentVariable);
            foreach (string variable in s_Variables)
            {
                Environment.SetEnvironmentVariable(variable, null);
            }
            Application.isFocused = true;
            Application.targetFrameRate = -1;
            QualitySettings.FailNextVSyncWrite = false;
            QualitySettings.vSyncCount = 1;
            SystemInfo.graphicsDeviceType = GraphicsDeviceType.Direct3D11;
            Time.realtimeSinceStartup = 0;
            SceneManager.Reset();
            Singleton<SettingsRegistry>.Instance = new SettingsRegistry();
        }

        public void Dispose()
        {
            for (int index = 0; index < s_Variables.Length; index++)
            {
                Environment.SetEnvironmentVariable(s_Variables[index], m_Previous[index]);
            }
        }

        [Fact]
        public void SavingVSyncOffDuringTheMenuCapKeepsItOffInGameplay()
        {
            Environment.SetEnvironmentVariable("GWENT_MENU_FPS", "30");
            var saver = PowerSaver.Create(_ => { });
            saver.Update();
            Assert.Equal((30, 0), Pacing);

            Singleton<SettingsRegistry>.Instance.SaveUnityQuality(vSync: 0);
            SceneManager.Load("Gameplay");
            saver.Update();

            Assert.Equal((-1, 0), Pacing);
        }

        [Fact]
        public void DefaultMenuCapLimitsMenusTo60FpsAndRestoresNativeInGameplay()
        {
            var saver = PowerSaver.Create(_ => { });
            saver.Update();
            Assert.Equal((60, 0), Pacing);

            SceneManager.Load("Gameplay");
            saver.Update();
            Assert.Equal((-1, 1), Pacing);

            SceneManager.Unload("Gameplay");
            saver.Update();
            Assert.Equal((60, 0), Pacing);
        }

        [Fact]
        public void ExplicitZeroMenuCapDisablesDefaultMenuCap()
        {
            Environment.SetEnvironmentVariable("GWENT_MENU_FPS", "0");
            var saver = PowerSaver.Create(_ => { });
            saver?.Update();
            Assert.Equal((-1, 1), Pacing);
        }

        [Fact]
        public void DefaultBackgroundCapRestoresTheCurrentNativePacingOnEachRefocus()
        {
            SceneManager.Load("Gameplay");
            var saver = PowerSaver.Create(_ => { });
            saver?.Update();
            Assert.Equal((-1, 1), Pacing);

            Application.isFocused = false;
            saver?.Update();
            Assert.Equal((10, 0), Pacing);

            Application.isFocused = true;
            saver?.Update();
            Assert.Equal((-1, 1), Pacing);

            Application.targetFrameRate = 72;
            QualitySettings.vSyncCount = 2;
            Application.isFocused = false;
            saver?.Update();
            Assert.Equal((10, 0), Pacing);

            Application.isFocused = true;
            saver?.Update();
            Assert.Equal((72, 2), Pacing);
        }

        [Fact]
        public void RefocusingAfterStockSettingsLoadKeepsTheSavedVSyncOff()
        {
            SceneManager.Load("Gameplay");
            Singleton<SettingsRegistry>.Instance = null;
            Application.isFocused = false;
            var saver = PowerSaver.Create(_ => { });
            saver.Update();
            Assert.Equal((10, 0), Pacing);

            var settings = new SettingsRegistry();
            settings.LoadUnityQuality(vSync: 0);
            Singleton<SettingsRegistry>.Instance = settings;
            Application.isFocused = true;
            saver.Update();

            Assert.Equal((-1, 0), Pacing);
        }

        [Fact]
        public void AFailedCapWriteRestoresTheNativeFrameRate()
        {
            Application.isFocused = false;
            QualitySettings.FailNextVSyncWrite = true;
            var saver = PowerSaver.Create(_ => { });
            saver.Update();

            Assert.Equal((-1, 1), Pacing);
        }

        [Fact]
        public void BackgroundCapPreservesNativeSettingChangesMadeWhileUnfocused()
        {
            SceneManager.Load("Gameplay");
            Application.isFocused = false;
            var saver = PowerSaver.Create(_ => { });
            saver.Update();
            Assert.Equal((10, 0), Pacing);

            Application.targetFrameRate = 72;
            QualitySettings.vSyncCount = 2;
            Time.realtimeSinceStartup = 1;
            saver.Update();
            Assert.Equal((10, 0), Pacing);

            Application.isFocused = true;
            saver.Update();
            Assert.Equal((72, 2), Pacing);
        }

        [Fact]
        public void ConfiguredCapsFollowGameplayAndFocusTransitions()
        {
            Environment.SetEnvironmentVariable("GWENT_FPS", "60");
            Environment.SetEnvironmentVariable("GWENT_MENU_FPS", "30");
            Environment.SetEnvironmentVariable("GWENT_BG_FPS", "12");
            SceneManager.Load("MainMenu");
            var saver = PowerSaver.Create(_ => { });
            saver.Update();
            Assert.Equal((30, 0), Pacing);

            SceneManager.Load("Gameplay");
            saver.Update();
            Assert.Equal((60, 0), Pacing);

            Application.isFocused = false;
            saver.Update();
            Assert.Equal((12, 0), Pacing);

            Application.isFocused = true;
            saver.Update();
            Assert.Equal((60, 0), Pacing);

            SceneManager.Unload("Gameplay");
            saver.Update();
            Assert.Equal((30, 0), Pacing);
        }

        [Theory]
        [InlineData("5", "30", "Gameplay")]
        [InlineData("60", "5", "MainMenu")]
        public void LosingFocusKeepsTheTighterSceneCap(string foreground, string menu, string scene)
        {
            Environment.SetEnvironmentVariable("GWENT_FPS", foreground);
            Environment.SetEnvironmentVariable("GWENT_MENU_FPS", menu);
            SceneManager.Load(scene);
            var saver = PowerSaver.Create(_ => { });
            saver.Update();
            Assert.Equal((5, 0), Pacing);

            Application.isFocused = false;
            saver.Update();

            Assert.Equal((5, 0), Pacing);
        }

        [Theory]
        [InlineData("0", -1, 1)]
        [InlineData("60", 60, 0)]
        public void ExplicitZeroBackgroundCapPreservesTheSelectedForegroundPacing(string foreground, int fps, int vSync)
        {
            SceneManager.Load("Gameplay");
            Environment.SetEnvironmentVariable("GWENT_FPS", foreground);
            Environment.SetEnvironmentVariable("GWENT_BG_FPS", "0");
            var saver = PowerSaver.Create(_ => { });
            saver?.Update();
            Assert.Equal((fps, vSync), Pacing);

            Application.isFocused = false;
            saver?.Update();
            Assert.Equal((fps, vSync), Pacing);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void BenchAndNullGraphicsSessionsKeepNativePacing(bool bench)
        {
            if (bench)
            {
                Environment.SetEnvironmentVariable("GWENT_BENCH", "1");
            }
            else
            {
                SystemInfo.graphicsDeviceType = GraphicsDeviceType.Null;
            }
            Application.isFocused = false;
            var saver = PowerSaver.Create(_ => { });
            saver?.Update();

            Assert.Equal((-1, 1), Pacing);
        }

        private static (int TargetFps, int VSync) Pacing => (Application.targetFrameRate, QualitySettings.vSyncCount);
    }
}

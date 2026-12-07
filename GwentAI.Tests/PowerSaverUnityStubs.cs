using System;
using System.Collections.Generic;

// The client Unity player supplies these APIs in production. The pacing tests
// exercise the real PowerSaver entry points and observe its writes here.
namespace UnityEngine
{
    public static class Application
    {
        public static bool isFocused { get; set; }
        public static int targetFrameRate { get; set; }
    }

    public static class SystemInfo
    {
        public static Rendering.GraphicsDeviceType graphicsDeviceType { get; set; }
    }

    public static class Time
    {
        public static float realtimeSinceStartup { get; set; }
    }

    public static class QualitySettings
    {
        private static int s_VSyncCount;
        public static bool FailNextVSyncWrite { private get; set; }
        public static int vSyncCount
        {
            get => s_VSyncCount;
            set
            {
                if (FailNextVSyncWrite)
                {
                    FailNextVSyncWrite = false;
                    throw new InvalidOperationException("Injected VSync write failure.");
                }
                s_VSyncCount = value;
            }
        }
        public static int antiAliasing { get; set; }
        public static ShadowQuality shadows { get; set; }
        public static AnisotropicFiltering anisotropicFiltering { get; set; }
        public static int pixelLightCount { get; set; }
        public static bool softParticles { get; set; }
        public static bool realtimeReflectionProbes { get; set; }
        public static int particleRaycastBudget { get; set; }
        public static int masterTextureLimit { get; set; }
    }

    public enum ShadowQuality { Disable, All }
    public enum AnisotropicFiltering { Disable, ForceEnable }
}

namespace UnityEngine.Rendering
{
    public enum GraphicsDeviceType { Null, Direct3D11 }
}

namespace UnityEngine.SceneManagement
{
    public enum LoadSceneMode { Additive }

    public struct Scene
    {
        public bool isLoaded { get; set; }
    }

    public static class SceneManager
    {
        private static readonly HashSet<string> s_LoadedScenes = new();
        public static event Action<Scene, LoadSceneMode> sceneLoaded;
        public static event Action<Scene> sceneUnloaded;

        public static Scene GetSceneByName(string name) => new Scene { isLoaded = s_LoadedScenes.Contains(name) };

        public static void Load(string name)
        {
            s_LoadedScenes.Add(name);
            sceneLoaded?.Invoke(GetSceneByName(name), LoadSceneMode.Additive);
        }

        public static void Unload(string name)
        {
            s_LoadedScenes.Remove(name);
            sceneUnloaded?.Invoke(GetSceneByName(name));
        }

        public static void Reset()
        {
            s_LoadedScenes.Clear();
            sceneLoaded = null;
            sceneUnloaded = null;
        }
    }
}

namespace GwentUnity
{
    public class Singleton<T>
    {
        public static T Instance { get; set; }
        public static bool IsSpawned => Instance != null;
    }

    public enum SettingsKey { UNITY_QUALITY, VSYNC }

    public interface ISettingsNode
    {
        SettingsSaved NodeSaved { get; }
        string GetValueAsString();
    }

    public sealed class SettingsSaved
    {
        private event Action<ISettingsNode> m_Saved;

        public void AddListener(Action<ISettingsNode> listener) => m_Saved += listener;
        public void RemoveListener(Action<ISettingsNode> listener) => m_Saved -= listener;
        public void Invoke(ISettingsNode node) => m_Saved?.Invoke(node);
    }

    public sealed class SettingsRegistry
    {
        private sealed class Setting : ISettingsNode
        {
            public string Value { get; set; }
            public SettingsSaved NodeSaved { get; } = new SettingsSaved();
            public string GetValueAsString() => Value;
        }

        private readonly Setting m_Quality = new();
        private readonly Setting m_VSync = new() { Value = "full" };

        public bool IsInitialized => true;

        public ISettingsNode GetNodeForKey(SettingsKey key) => key == SettingsKey.UNITY_QUALITY ? m_Quality : m_VSync;

        public void LoadUnityQuality(int vSync)
        {
            m_VSync.Value = vSync switch { 0 => "none", 1 => "full", 2 => "half", _ => throw new ArgumentOutOfRangeException(nameof(vSync)) };
            UnityEngine.QualitySettings.vSyncCount = vSync;
        }

        public void SaveUnityQuality(int vSync)
        {
            LoadUnityQuality(vSync);
            m_Quality.NodeSaved.Invoke(m_Quality);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using GwentGameplay;
using Localization;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace GwentAI.Practice
{
    // Non-invasive top-right corner HUD showing live AI telemetry during active matches when
    // GWENT_DEV_OVERLAY=1 (Off by default; toggled in Settings > Mod without restart).
    // Strictly fair: reads only the AI's own search tier, deck name, search time, and returned
    // root statistics; never inspects hidden opponent hand/deck cards.
    // Draws only on EventType.Repaint with fixed Rects so it never intercepts clicks or affects
    // UI layout, and allocates nothing when disabled.
    public sealed class DevOverlay : MonoBehaviour
    {
        public const string Variable = "GWENT_DEV_OVERLAY";
        private const string MatchScene = "Gameplay";
        private const float Margin = 14f;
        private const float PadX = 10f;
        private const float PadY = 7f;
        private const float LineHeight = 18f;
        private const float MinWidth = 260f;
        private const float MaxWidth = 440f;

        private static readonly object s_Lock = new object();
        private static volatile bool s_Enabled;
        private static volatile bool s_InMatch;
        private static volatile string[] s_Lines;
        private static DevOverlay s_Instance;

        private static string s_Backend = "Gwent AI";
        private static string s_Tier = "";
        private static string s_DeckLine;
        private static bool s_Thinking;
        private static double s_LastMs;
        private static bool s_HasTime;
        private static bool s_HasWin;
        private static double s_WinProb;
        private static string s_TopLine;

        // Cached Unity IMGUI objects (created lazily once on first Repaint when enabled).
        private Texture2D m_BgTexture;
        private Texture2D m_BorderTexture;
        private GUIStyle m_HeaderStyle;
        private GUIStyle m_LineStyle;
        private readonly GUIContent m_Content = new GUIContent();

        public static bool Enabled => s_Enabled;

        public static void RefreshEnabled()
        {
            s_Enabled = Environment.GetEnvironmentVariable(Variable) == "1";
        }

        public static void SetEnabled(bool enabled)
        {
            s_Enabled = enabled;
            if (enabled)
            {
                lock (s_Lock)
                {
                    if (s_InMatch)
                    {
                        RebuildLinesLocked();
                    }
                }
            }
            else
            {
                s_Lines = null;
            }
        }

        // Called once from GwentAIMod.OnInitializeMelon() inside the Unity client.
        public static void Install(Action<string> log)
        {
            RefreshEnabled();
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GWENT_BENCH"))
                || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                return;
            }
            if (s_Instance != null)
            {
                return;
            }
            GameObject host = new GameObject("GwentAI.DevOverlay");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            s_Instance = host.AddComponent<DevOverlay>();
            if (s_Enabled)
            {
                log("GwentAI dev overlay: on (toggle in Settings > Mod)");
            }
        }

        public static void BeginMatch(string backendLabel, string tierLabel, string deckName)
        {
            RefreshEnabled();
            lock (s_Lock)
            {
                s_Backend = string.IsNullOrEmpty(backendLabel) ? "AI" : backendLabel;
                s_Tier = tierLabel ?? "";
                s_DeckLine = string.IsNullOrEmpty(deckName) ? null : "AI Deck: " + Truncate(deckName, 36);
                s_Thinking = false;
                s_LastMs = 0;
                s_HasTime = false;
                s_HasWin = false;
                s_WinProb = 0.5;
                s_TopLine = null;
                s_InMatch = true;
                if (s_Enabled)
                {
                    RebuildLinesLocked();
                }
                else
                {
                    s_Lines = null;
                }
            }
        }

        public static void SearchStarted()
        {
            if (!s_Enabled)
            {
                return;
            }
            lock (s_Lock)
            {
                if (!s_InMatch)
                {
                    return;
                }
                s_Thinking = true;
                RebuildLinesLocked();
            }
        }

        public static void SearchIdle()
        {
            if (!s_Enabled)
            {
                return;
            }
            lock (s_Lock)
            {
                if (!s_InMatch)
                {
                    return;
                }
                s_Thinking = false;
                RebuildLinesLocked();
            }
        }

        public static void SearchFinished(double elapsedMs, double? winProb, string bestLabel, double? bestQ, string secondLabel, double? secondQ)
        {
            if (!s_Enabled)
            {
                return;
            }
            lock (s_Lock)
            {
                if (!s_InMatch)
                {
                    return;
                }
                s_Thinking = false;
                s_LastMs = Math.Max(0, elapsedMs);
                s_HasTime = true;
                if (winProb.HasValue)
                {
                    s_HasWin = true;
                    s_WinProb = Clamp01(winProb.Value);
                }
                if (!string.IsNullOrEmpty(bestLabel) && bestQ.HasValue)
                {
                    double q1 = Clamp01(bestQ.Value) * 100.0;
                    if (!string.IsNullOrEmpty(secondLabel) && secondQ.HasValue)
                    {
                        double q2 = Clamp01(secondQ.Value) * 100.0;
                        double delta = q1 - q2;
                        string sign = delta >= 0 ? "+" : "";
                        s_TopLine = string.Format(CultureInfo.InvariantCulture,
                            "Top: {0} ({1:F1}%) vs {2} ({3:F1}%, \u0394{4}{5:F1}%)",
                            Truncate(bestLabel, 18), q1, Truncate(secondLabel, 18), q2, sign, delta);
                    }
                    else
                    {
                        s_TopLine = string.Format(CultureInfo.InvariantCulture,
                            "Top: {0} ({1:F1}%)", Truncate(bestLabel, 28), q1);
                    }
                }
                RebuildLinesLocked();
            }
        }

        public static void EndMatch()
        {
            lock (s_Lock)
            {
                s_InMatch = false;
                s_Thinking = false;
                s_Lines = null;
            }
        }

        // Formats a Search/Actions.Legal key into a concise human-readable label on the main thread.
        public static string FormatActionKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return null;
            }
            if (key == "pass")
            {
                return "Pass";
            }
            if (key == "keep")
            {
                return "Keep";
            }
            if (key == "done")
            {
                return "Done";
            }
            string[] parts = key.Split(' ');
            if (parts.Length < 2)
            {
                return key;
            }
            string kind = parts[0];
            if (kind == "card" || kind == "play")
            {
                return CardNameFromToken(parts[1]) ?? key;
            }
            if (kind == "mull")
            {
                return "Mull " + (CardNameFromToken(parts[1]) ?? parts[1]);
            }
            if (kind == "ch")
            {
                return CardNameFromToken(parts[1]) ?? parts[1];
            }
            if (kind == "row")
            {
                return parts.Length >= 3 ? "Row " + parts[2] : "Row " + parts[1];
            }
            if (kind == "tgt")
            {
                string cardName = CardNameFromToken(parts[1]);
                return cardName != null ? "Tgt " + cardName : "Tgt " + parts[1];
            }
            return key;
        }

        private static string CardNameFromToken(string token)
        {
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }
            int colon = token.IndexOf(':');
            string idText = colon > 0 ? token.Substring(0, colon) : token;
            int templateId;
            if (!int.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out templateId))
            {
                return null;
            }
            try
            {
                LocalizationManager loc = LocalizationManager.Instance;
                if (loc != null)
                {
                    string translated = loc.GetTranslationText(templateId.ToString(CultureInfo.InvariantCulture) + "_name");
                    if (!string.IsNullOrEmpty(translated))
                    {
                        return translated;
                    }
                }
            }
            catch (Exception)
            {
                // Fall back to template debug name below.
            }
            try
            {
                GameSharedData shared = GameSharedData.Instance;
                if (shared != null && shared.SharedRuntimeTemplates != null &&
                    shared.SharedRuntimeTemplates.TryGetValue(templateId, out RuntimeCardTemplate runtime) &&
                    runtime != null && runtime.Template != null && !string.IsNullOrEmpty(runtime.Template.DebugName))
                {
                    return runtime.Template.DebugName;
                }
            }
            catch (Exception)
            {
                // Fall back to token below.
            }
            return null;
        }

        private static void RebuildLinesLocked()
        {
            List<string> lines = new List<string>(4);
            string status = s_Thinking
                ? "Thinking..."
                : s_HasTime ? string.Format(CultureInfo.InvariantCulture, "{0:F0}ms", s_LastMs) : "Ready";
            string detail = string.IsNullOrEmpty(s_Tier) ? status : s_Tier + " | " + status;
            lines.Add("AI: " + s_Backend + " (" + detail + ")");
            if (s_DeckLine != null)
            {
                lines.Add(s_DeckLine);
            }
            if (s_HasWin)
            {
                lines.Add(string.Format(CultureInfo.InvariantCulture, "AI Win: {0:F1}%", s_WinProb * 100.0));
            }
            if (s_TopLine != null)
            {
                lines.Add(s_TopLine);
            }
            s_Lines = lines.ToArray();
        }

        private static double Clamp01(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return 0.5;
            }
            return value < 0.0 ? 0.0 : value > 1.0 ? 1.0 : value;
        }

        private static string Truncate(string text, int maxLength)
        {
            if (text == null || text.Length <= maxLength)
            {
                return text;
            }
            return text.Substring(0, maxLength - 1) + "\u2026";
        }

        private void EnsureStyles()
        {
            if (m_BgTexture == null)
            {
                m_BgTexture = MakePixel(new Color(0.05f, 0.06f, 0.09f, 0.80f));
                m_BorderTexture = MakePixel(new Color(0.45f, 0.55f, 0.70f, 0.45f));
            }
            if (m_LineStyle == null)
            {
                m_LineStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 13,
                    fontStyle = FontStyle.Normal,
                    alignment = TextAnchor.MiddleLeft,
                    wordWrap = false,
                    clipping = TextClipping.Clip,
                    padding = new RectOffset(0, 0, 0, 0),
                    margin = new RectOffset(0, 0, 0, 0),
                };
                m_LineStyle.normal.textColor = new Color(0.92f, 0.94f, 0.97f, 1f);

                m_HeaderStyle = new GUIStyle(m_LineStyle)
                {
                    fontStyle = FontStyle.Bold,
                };
                m_HeaderStyle.normal.textColor = new Color(0.75f, 0.90f, 1.0f, 1f);
            }
        }

        private static Texture2D MakePixel(Color color)
        {
            Texture2D tex = new Texture2D(1, 1);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.SetPixel(0, 0, color);
            tex.Apply();
            return tex;
        }

        private void OnGUI()
        {
            if (!s_Enabled || !s_InMatch)
            {
                return;
            }
            Event current = Event.current;
            if (current == null || current.type != EventType.Repaint)
            {
                return;
            }
            string[] lines = s_Lines;
            if (lines == null || lines.Length == 0 || !SceneManager.GetSceneByName(MatchScene).isLoaded)
            {
                return;
            }
            EnsureStyles();
            Matrix4x4 previousMatrix = GUI.matrix;
            try
            {
                float scale = Mathf.Max(1f, Screen.height / 1080f);
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
                float maxLineW = 0f;
                for (int i = 0; i < lines.Length; i++)
                {
                    m_Content.text = lines[i];
                    GUIStyle style = i == 0 ? m_HeaderStyle : m_LineStyle;
                    Vector2 size = style.CalcSize(m_Content);
                    if (size.x > maxLineW)
                    {
                        maxLineW = size.x;
                    }
                }
                float width = Mathf.Clamp(maxLineW + PadX * 2f, MinWidth, MaxWidth);
                float height = lines.Length * LineHeight + PadY * 2f;
                float x = Mathf.Max(Margin, Screen.width / scale - width - Margin);
                float y = Margin;

                Rect panel = new Rect(x, y, width, height);
                GUI.DrawTexture(panel, m_BgTexture);
                // Crisp 1px border around the translucent pill.
                GUI.DrawTexture(new Rect(x, y, width, 1f), m_BorderTexture);
                GUI.DrawTexture(new Rect(x, y + height - 1f, width, 1f), m_BorderTexture);
                GUI.DrawTexture(new Rect(x, y, 1f, height), m_BorderTexture);
                GUI.DrawTexture(new Rect(x + width - 1f, y, 1f, height), m_BorderTexture);

                float textWidth = width - PadX * 2f;
                for (int i = 0; i < lines.Length; i++)
                {
                    m_Content.text = lines[i];
                    GUI.Label(new Rect(x + PadX, y + PadY + i * LineHeight, textWidth, LineHeight), m_Content, i == 0 ? m_HeaderStyle : m_LineStyle);
                }
            }
            catch (Exception)
            {
                // Never interfere with match rendering.
            }
            finally
            {
                GUI.matrix = previousMatrix;
            }
        }
    }
}

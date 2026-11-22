using System;
using System.Collections.Generic;
using System.Text;
using CuProf.Core;
using CuProf.Probes;
using UnityEngine;

namespace CuProf.UI
{
    internal static class Hud
    {
        private static bool? _visible;
        public static bool Visible
        {
            get => _visible ?? (_visible = CuConfig.HudVisibleOnStart.Value).Value;
            set => _visible = value;
        }

        private static GUIStyle _style;
        private static Texture2D _white;
        private static string _text = "";
        private static readonly GUIContent _content = new GUIContent();
        private static Vector2 _textSize;
        private static float _nextRefresh;
        private static readonly StringBuilder _sb = new StringBuilder(2048);
        private static readonly List<int> _top = new List<int>();

        private static readonly Color Bg = new Color(0.05f, 0.06f, 0.08f, 0.72f);
        private const int GraphBars = 240;
        private const float GraphH = 48f;

        public static void OnGUI()
        {
            if (!Visible) return;
            var ev = Event.current;
            if (ev == null || ev.type != EventType.Repaint) return;
            Ensure();

            float now = Time.unscaledTime;
            if (now >= _nextRefresh || _text.Length == 0)
            {
                _nextRefresh = now + Mathf.Max(0f, CuConfig.HudRefreshSeconds.Value);
                _text = BuildText();
                _content.text = _text;
                _textSize = _style.CalcSize(_content);
            }

            float scale = Mathf.Clamp(CuConfig.HudScale.Value, 0.5f, 3f) * Mathf.Max(0.75f, Screen.height / 1080f);
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            try
            {
                float w = Mathf.Max(_textSize.x, GraphBars * 1.5f) + 16f;
                float h = _textSize.y + GraphH + 18f;
                float sw = Screen.width / scale, sh = Screen.height / scale;
                int anchor = CuConfig.HudAnchor.Value;
                float x = anchor == 1 || anchor == 3 ? sw - w - 8f : 8f;
                float y = anchor == 2 || anchor == 3 ? sh - h - 8f : 8f;

                var prev = GUI.color;
                GUI.color = Bg;
                GUI.DrawTexture(new Rect(x, y, w, h), _white);
                GUI.color = prev;

                DrawGraph(new Rect(x + 8f, y + 6f, GraphBars * 1.5f, GraphH));
                GUI.Label(new Rect(x + 8f, y + GraphH + 10f, w, _textSize.y), _content, _style);
            }
            finally { GUI.matrix = old; }
        }

        private static void Ensure()
        {
            if (_style != null) return;
            _white = Texture2D.whiteTexture;
            _style = new GUIStyle(GUI.skin.label) { fontSize = 13, richText = true, wordWrap = false, alignment = TextAnchor.UpperLeft };
            _style.normal.textColor = new Color(0.9f, 0.93f, 0.95f);
        }

        // Frame-time graph: a GraphBars x GraphPx ring texture, one column written per new frame,
        // drawn with a single DrawTextureWithTexCoords (u offset + Repeat wrap does the scrolling).
        private const int GraphPx = 48;
        private const float GraphScaleMs = 50f;
        private static Texture2D _graph;
        private static readonly Color32[] _column = new Color32[GraphPx];
        private static long _graphFrames; // frames already written into the texture
        private static int _graphCol;     // next column to write

        private static void DrawGraph(Rect r)
        {
            if (_graph == null)
            {
                _graph = new Texture2D(GraphBars, GraphPx, TextureFormat.RGBA32, false)
                    { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat, hideFlags = HideFlags.HideAndDontSave };
                var clear = new Color32[GraphBars * GraphPx];
                _graph.SetPixels32(clear);
                _graphFrames = Math.Max(0, FrameRecorder.FramesCommitted - GraphBars);
            }

            long target = FrameRecorder.FramesCommitted;
            long first = Math.Max(_graphFrames, target - GraphBars);
            first = Math.Max(first, target - FrameRecorder.GraphFrames + 1);
            if (target > first)
            {
                int line1 = (int)(GraphPx * 16.7f / GraphScaleMs), line2 = (int)(GraphPx * 33.3f / GraphScaleMs);
                for (long f = first; f < target; f++)
                {
                    int idx = (int)(f % FrameRecorder.GraphFrames);
                    float ms = FrameRecorder.FrameMsHistory[idx];
                    int h = Mathf.Clamp(Mathf.CeilToInt(ms / GraphScaleMs * GraphPx), 1, GraphPx);
                    var bar = ms < 17.5f ? new Color32(115, 242, 128, 255) : ms < 34f ? new Color32(255, 204, 77, 255) : new Color32(255, 102, 102, 255);
                    for (int y = 0; y < GraphPx; y++)
                        _column[y] = y < h ? bar : (y == line1 || y == line2) ? new Color32(255, 255, 255, 40) : new Color32(0, 0, 0, 0);
                    _graph.SetPixels32(_graphCol, 0, 1, GraphPx, _column);
                    _graphCol = (_graphCol + 1) % GraphBars;
                }
                _graph.Apply(false);
            }
            _graphFrames = target;
            GUI.DrawTextureWithTexCoords(r, _graph, new Rect((float)_graphCol / GraphBars, 0f, 1f, 1f));
        }

        private static string Ms(float v) => v < 0 ? "-" : v.ToString(v < 10 ? "0.00" : "0.0");

        private static string BuildText()
        {
            var sb = _sb;
            sb.Length = 0;
            FrameRecorder.Stats(120, out float fps, out float low, out float maxMs);
            string fpsColor = fps >= 55 ? "#7CFC7C" : fps >= 30 ? "#FFD24C" : "#FF7C7C";
            sb.Append("<b>CuProf</b>  <color=").Append(fpsColor).Append("><b>").Append(fps.ToString("0")).Append(" fps</b></color>")
              .Append("  1% low ").Append(low.ToString("0"))
              .Append("  frame ").Append(Ms(fps > 0 ? 1000f / fps : 0)).Append(" ms  max ").Append(Ms(maxMs));
            if (Exporter.Recording)
                sb.Append("  <color=#FF5050><b>● REC ").Append(TimeSpan.FromSeconds(Exporter.RecordingSeconds).ToString(@"mm\:ss")).Append("</b></color>");
            sb.Append('\n');

            if (FrameRecorder.LastCpuMs > 0 || FrameRecorder.LastGpuMs > 0)
                sb.Append("CPU main ").Append(Ms(FrameRecorder.LastCpuMs)).Append(" ms  GPU ").Append(Ms(FrameRecorder.LastGpuMs)).Append(" ms  ");
            if (FrameRecorder.LastDrawCalls >= 0)
                sb.Append("draws ").Append(FrameRecorder.LastDrawCalls).Append("  batches ").Append(FrameRecorder.LastBatches).Append("  ");
            // Unity's Boehm GC is not generational (gen0 == gen2), so a single count is shown.
            sb.Append("mono ").Append(FrameRecorder.LastMonoUsed >> 20).Append(" / ").Append(FrameRecorder.LastGcReserved >> 20)
              .Append(" MB  GC ").Append(GC.CollectionCount(0)).Append('\n');

            if (CuConfig.HudShowEngine.Value && EngineStages.Installed.Count > 0)
            {
                sb.Append("Engine ");
                Stage(sb, "Engine/Update.Scripts", "Update");
                Stage(sb, "Engine/LateUpdate.Scripts", "Late");
                Stage(sb, "Engine/FixedUpdate.Scripts", "Fixed");
                Stage(sb, "Engine/Physics2D", "Phys2D");
                Stage(sb, "Engine/Animation", "Anim");
                Stage(sb, "Engine/Rendering", "Render");
                Stage(sb, "Engine/UI.Canvases", "UI");
                Stage(sb, "Engine/Audio", "Audio");
                Stage(sb, "Engine/WaitForPresent", "Wait");
                sb.Append('\n');
            }

            sb.Append("World  entities ").Append(FrameStats.Entities).Append("  visible chunks ").Append(FrameStats.VisibleChunks).Append('\n');

            if (CuConfig.HudShowCensus.Value)
            {
                bool any = false;
                foreach (var e in EntityCensus.Entries)
                {
                    int act = EntityCensus.Active(e);
                    int scan = e.ScanCount;
                    if (act <= 0 && scan <= 0) continue;
                    sb.Append(any ? "  " : "Enemies ");
                    any = true;
                    sb.Append(Short(e.Name)).Append(' ').Append(act >= 0 ? act.ToString() : "?");
                    int ren = EntityCensus.Rendered(e);
                    if (ren >= 0) sb.Append('/').Append(ren).Append('v');
                    if (scan >= 0) sb.Append(" (").Append(scan).Append(')');
                    sb.Append(' ').Append(Ms(EntityCensus.EmaMs(e))).Append("ms");
                }
                if (any) sb.Append('\n');
            }

            int topN = Mathf.Clamp(CuConfig.HudTopSections.Value, 0, 30);
            if (topN > 0)
            {
                Commands.TopSections(_top, topN, excludeEngine: true);
                foreach (int id in _top)
                {
                    sb.Append("  ").Append(Ms(FrameRecorder.EmaMs[id])).Append(" ms  ").Append(Sections.Name(id));
                    float calls = FrameRecorder.EmaCalls[id];
                    if (calls >= 1.5f) sb.Append("  ×").Append(calls.ToString("0"));
                    sb.Append('\n');
                }
            }

            if (CuConfig.HudShowNet.Value && NetHook.Present)
            {
                var v = NetHook.View;
                sb.Append("Net  ").Append(NetView.StatusNames[v.Status]);
                if (v.Status >= 4)
                {
                    sb.Append("  ").Append(NetView.RoleNames[v.Role]).Append(" [").Append(NetView.TransportNames[v.Transport]).Append("]  ")
                      .Append(v.Players).Append(" players");
                    if (v.Role == 1 && v.LocalPingMs >= 0) sb.Append("  ping ").Append(v.LocalPingMs.ToString("0")).Append(" ms");
                    if (v.MaxPeerPingMs >= 0) sb.Append("  peers ").Append(v.AvgPeerPingMs.ToString("0")).Append('/').Append(v.MaxPeerPingMs.ToString("0")).Append(" ms");
                    sb.Append("\n     up ").Append((v.UpBps / 1024f).ToString("0.0")).Append(" KB/s  down ").Append((v.DownBps / 1024f).ToString("0.0")).Append(" KB/s");
                    if (v.LossPct >= 0) sb.Append("  loss ").Append(v.LossPct.ToString("0.#")).Append('%');
                    if (v.PendingReliable >= 0) sb.Append("  pending ").Append(v.PendingReliable).Append(" B");
                    sb.Append('\n');
                    AppendTopMsgs(sb, 1, "     sent ");
                    AppendTopMsgs(sb, 0, "     recv ");
                    if (v.Role != 1) AppendTopMsgs(sb, 2, "     loop ");
                }
                else sb.Append('\n');
            }

            if (Time.realtimeSinceStartup - Exporter.LastExportTime < 6f && Exporter.LastExportPath.Length > 0)
                sb.Append("<color=#7CC8FF>saved → ").Append(Exporter.LastExportPath).Append("</color>\n");

            if (sb.Length > 0 && sb[sb.Length - 1] == '\n') sb.Length--;
            return sb.ToString();
        }

        private static void AppendTopMsgs(StringBuilder sb, int dir, string label)
        {
            int[] best = { -1, -1, -1 };
            for (int id = 0; id < 256; id++)
            {
                long b = NetHook.LastBytes[dir][id];
                if (b <= 0) continue;
                for (int k = 0; k < best.Length; k++)
                {
                    if (best[k] < 0 || b > NetHook.LastBytes[dir][best[k]])
                    {
                        for (int j = best.Length - 1; j > k; j--) best[j] = best[j - 1];
                        best[k] = id;
                        break;
                    }
                }
            }
            if (best[0] < 0) return;
            sb.Append(label);
            foreach (int id in best)
            {
                if (id < 0) break;
                sb.Append(NetHook.MsgName(id)).Append(' ').Append((NetHook.LastBytes[dir][id] / 1024f).ToString("0.0")).Append("K  ");
            }
            sb.Append('\n');
        }

        private static void Stage(StringBuilder sb, string section, string label)
        {
            if (!Sections.TryGet(section, out int id)) return;
            sb.Append(' ').Append(label).Append(' ').Append(Ms(FrameRecorder.EmaMs[id]));
        }

        private static string Short(string typeName)
        {
            foreach (var suffix in new[] { "Behaviour", "Handler", "Script" })
                if (typeName.EndsWith(suffix) && typeName.Length > suffix.Length) return typeName.Substring(0, typeName.Length - suffix.Length);
            return typeName;
        }
    }
}

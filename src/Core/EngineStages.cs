using System;
using System.Collections.Generic;
using System.Diagnostics;
using CuProf.Probes;
using UnityEngine.LowLevel;

namespace CuProf.Core
{
    /// <summary>
    /// Inserts begin/end markers around selected Unity PlayerLoop systems (works in release players, unlike
    /// sampler-based recorders) and a frame-end node at the very end of PostLateUpdate that commits each frame.
    /// </summary>
    public static class EngineStages
    {
        private sealed class CuProfMarker { }

        private sealed class Stage
        {
            public string Section, Parent, First, Last;
            public int Id = -1;
            public long Start;
            public PlayerLoopSystem.UpdateFunction BeginFn, EndFn;
        }

        // Stage name, parent system, first subsystem, last subsystem (spans inclusive).
        private static readonly Stage[] Stages =
        {
            new Stage { Section = "Engine/WaitForPresent", Parent = "TimeUpdate", First = "WaitForLastPresentationAndUpdateTime" },
            new Stage { Section = "Engine/FixedUpdate.Scripts", Parent = "FixedUpdate", First = "ScriptRunBehaviourFixedUpdate" },
            new Stage { Section = "Engine/Physics2D", Parent = "FixedUpdate", First = "Physics2DFixedUpdate" },
            new Stage { Section = "Engine/Physics3D", Parent = "FixedUpdate", First = "PhysicsFixedUpdate" },
            new Stage { Section = "Engine/Update.Scripts", Parent = "Update", First = "ScriptRunBehaviourUpdate" },
            new Stage { Section = "Engine/Update.Coroutines", Parent = "Update", First = "ScriptRunDelayedDynamicFrameRate" },
            new Stage { Section = "Engine/Animation", Parent = "PreLateUpdate", First = "DirectorUpdateAnimationBegin", Last = "DirectorUpdateAnimationEnd" },
            new Stage { Section = "Engine/LateUpdate.Scripts", Parent = "PreLateUpdate", First = "ScriptRunBehaviourLateUpdate" },
            new Stage { Section = "Engine/UpdateAllRenderers", Parent = "PostLateUpdate", First = "UpdateAllRenderers" },
            new Stage { Section = "Engine/UI.Canvases", Parent = "PostLateUpdate", First = "PlayerUpdateCanvases" },
            new Stage { Section = "Engine/UI.Geometry", Parent = "PostLateUpdate", First = "PlayerEmitCanvasGeometry" },
            new Stage { Section = "Engine/Rendering", Parent = "PostLateUpdate", First = "FinishFrameRendering" },
            new Stage { Section = "Engine/Audio", Parent = "PostLateUpdate", First = "UpdateAudio" },
            new Stage { Section = "Engine/Present", Parent = "PostLateUpdate", First = "PresentAfterDraw" },
        };

        private static readonly List<PlayerLoopSystem.UpdateFunction> _keepAlive = new List<PlayerLoopSystem.UpdateFunction>();
        private static int _physics2DId = -1;
        public static bool FrameEndInstalled { get; private set; }
        public static readonly List<string> Installed = new List<string>();
        public static readonly List<string> Missing = new List<string>();
        public static int DetailCount { get; private set; }
        internal static FrameBreakdown Breakdown { get; private set; }
        internal static string[] PhaseNames { get; private set; } = Array.Empty<string>();

        public static int FixedStepsThisFrame() => _physics2DId >= 0 ? Sections.Calls[_physics2DId] : 0;

        public static IEnumerable<string> StageSectionNames()
        {
            foreach (var s in Stages) yield return s.Section;
        }

        /// <summary>Installs the frame-end node (always), stage markers and optionally per-subsystem markers.</summary>
        public static void Install(bool stages, bool detail, Action frameEnd) =>
            Install(stages, detail, false, frameEnd);

        internal static void Install(bool stages, bool detail, bool breakdown, Action frameEnd)
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var subs = loop.subSystemList;
            int post = IndexOf(subs, "PostLateUpdate");
            if (breakdown && (post < 0 || post >= ushort.MaxValue || subs[post].subSystemList == null || frameEnd == null))
            {
                Plugin.Log.LogWarning("FrameBreakdown disabled: no measurable PostLateUpdate commit point.");
                breakdown = false;
            }
            if (subs == null) return;

            if (stages)
            {
                foreach (var st in Stages)
                {
                    var stage = st;
                    int pi = IndexOf(subs, stage.Parent);
                    if (pi < 0) { Missing.Add(stage.Section); continue; }
                    var parent = subs[pi];
                    var children = parent.subSystemList;
                    int first = IndexOf(children, stage.First);
                    int last = stage.Last == null ? first : IndexOf(children, stage.Last);
                    if (first < 0 || last < first) { Missing.Add(stage.Section); continue; }

                    stage.Id = Sections.GetOrAdd(stage.Section);
                    stage.BeginFn = () => stage.Start = Sections.Begin(stage.Id);
                    stage.EndFn = () => Sections.End(stage.Id, stage.Start);
                    _keepAlive.Add(stage.BeginFn);
                    _keepAlive.Add(stage.EndFn);

                    var list = new List<PlayerLoopSystem>(children);
                    list.Insert(last + 1, Node(stage.EndFn));
                    list.Insert(first, Node(stage.BeginFn));
                    parent.subSystemList = list.ToArray();
                    subs[pi] = parent;
                    Installed.Add(stage.Section);
                    if (stage.Section == "Engine/Physics2D") _physics2DId = stage.Id;
                }
            }

            FrameBreakdown wall = null;
            string[] phaseNames = null;
            if (breakdown)
            {
                (wall, phaseNames) = InstallBreakdown(subs, post, detail);
                if (detail) InstallDetail(subs, post + 1);
            }
            else if (detail) InstallDetail(subs, 0);
            if (post >= 0 && frameEnd != null)
            {
                PlayerLoopSystem.UpdateFunction fn = () => frameEnd();
                _keepAlive.Add(fn);
                var parent = subs[post];
                var list = new List<PlayerLoopSystem>(parent.subSystemList ?? Array.Empty<PlayerLoopSystem>()) { Node(fn) };
                parent.subSystemList = list.ToArray();
                subs[post] = parent;
                FrameEndInstalled = true;
            }

            loop.subSystemList = subs;
            PlayerLoop.SetPlayerLoop(loop);
            if (wall != null)
            {
                Breakdown = wall;
                PhaseNames = phaseNames;
            }
        }

        private static (FrameBreakdown, string[]) InstallBreakdown(PlayerLoopSystem[] subs, int post, bool detail)
        {
            var wall = new FrameBreakdown((ushort)post);
            var names = new string[post + 1];
            for (int pi = 0; pi <= post; pi++)
            {
                var parent = subs[pi];
                var children = parent.subSystemList;
                if (children == null || parent.type == null) continue;
                ushort phase = (ushort)pi;
                names[pi] = parent.type.Name;
                var list = new List<PlayerLoopSystem>(children.Length * 3 + 2)
                {
                    KeepNode(() =>
                    {
                        long tick = Stopwatch.GetTimestamp();
                        if (WindowsTiming.CpuEnabled && wall.IsFirstPhase) WindowsTiming.CaptureFirstPhase();
                        wall.EnterPhase(phase, tick);
                    })
                };
                for (int i = 0; i < children.Length; i++)
                {
                    var child = children[i];
                    if (child.type == null || child.type == typeof(CuProfMarker)) { list.Add(child); continue; }
                    int index = i;
                    int id = detail ? Sections.GetOrAdd("Loop/" + parent.type.Name + "." + child.type.Name) : -1;
                    if (detail) DetailCount++;
                    long start = 0;
                    list.Add(KeepNode(() => wall.EnterChild(phase, index, start = Stopwatch.GetTimestamp())));
                    list.Add(child);
                    list.Add(KeepNode(() =>
                    {
                        long end = Stopwatch.GetTimestamp();
                        wall.ExitChild(phase, index, end);
                        if (id >= 0 && start != 0 && end >= start) Sections.Add(id, end - start);
                        start = 0;
                    }));
                }
                list.Add(KeepNode(() => wall.ExitPhase(phase, Stopwatch.GetTimestamp())));
                parent.subSystemList = list.ToArray();
                subs[pi] = parent;
            }
            return (wall, names);
        }

        private static PlayerLoopSystem KeepNode(PlayerLoopSystem.UpdateFunction fn)
        {
            _keepAlive.Add(fn);
            return Node(fn);
        }

        /// <summary>Wraps every subsystem of every top-level PlayerLoop phase as Loop/&lt;Phase&gt;.&lt;System&gt;.
        /// Includes native work and GC that Unity performs inside that system (invisible to Harmony).</summary>
        private static void InstallDetail(PlayerLoopSystem[] subs, int firstPhase)
        {
            for (int pi = firstPhase; pi < subs.Length; pi++)
            {
                var parent = subs[pi];
                var children = parent.subSystemList;
                if (children == null || parent.type == null) continue;
                var list = new List<PlayerLoopSystem>(children.Length * 3);
                foreach (var child in children)
                {
                    if (child.type == null || child.type == typeof(CuProfMarker)) { list.Add(child); continue; }
                    var st = new Stage { Section = "Loop/" + parent.type.Name + "." + child.type.Name };
                    st.Id = Sections.GetOrAdd(st.Section);
                    st.BeginFn = () => st.Start = Sections.Begin(st.Id);
                    st.EndFn = () => Sections.End(st.Id, st.Start);
                    _keepAlive.Add(st.BeginFn);
                    _keepAlive.Add(st.EndFn);
                    list.Add(Node(st.BeginFn));
                    list.Add(child);
                    list.Add(Node(st.EndFn));
                    DetailCount++;
                }
                parent.subSystemList = list.ToArray();
                subs[pi] = parent;
            }
        }

        private static PlayerLoopSystem Node(PlayerLoopSystem.UpdateFunction fn) =>
            new PlayerLoopSystem { type = typeof(CuProfMarker), updateDelegate = fn };

        private static int IndexOf(PlayerLoopSystem[] list, string typeName)
        {
            if (list == null) return -1;
            for (int i = 0; i < list.Length; i++)
                if (list[i].type != null && list[i].type.Name == typeName) return i;
            return -1;
        }
    }
}

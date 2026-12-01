using System;
using System.Diagnostics;
using System.Threading;
using BepInEx;
using UnityEngine;
using UnityEngine.LowLevel;

namespace CuProf.Diagnostics.Smoke
{
    [BepInPlugin("cuprof.diagnostics.smoke", "CuProf Diagnostics Smoke", "1.0.0")]
    [BepInDependency("cuprof")]
    public sealed class SmokePlugin : BaseUnityPlugin
    {
        private sealed class SpikeNode { }
        private DelayBehaviour _first, _second;
        private int _nextFrame, _remaining;
        private bool _spin;

        private void Start()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var existing = loop.subSystemList;
            var nodes = new PlayerLoopSystem[existing.Length + 1];
            nodes[0] = new PlayerLoopSystem { type = typeof(SpikeNode), updateDelegate = EarlySpike };
            Array.Copy(existing, 0, nodes, 1, existing.Length);
            loop.subSystemList = nodes;
            PlayerLoop.SetPlayerLoop(loop);

            var callbacks = new GameObject("CuProf diagnostics smoke callbacks");
            DontDestroyOnLoad(callbacks);
            _first = callbacks.AddComponent<DelayBehaviour>();
            _second = callbacks.AddComponent<DelayBehaviour>();
        }

        private void Update()
        {
            int next = Time.frameCount + 1;
            if (Input.GetKeyDown(KeyCode.F6)) Schedule("sleep", next, 1, false);
            else if (Input.GetKeyDown(KeyCode.F7)) Schedule("spin", next, 1, true);
            else if (Input.GetKeyDown(KeyCode.F8))
            {
                Api.Mark("smoke/callback");
                _first.Delay(next, 80);
                _second.Delay(next, 140);
            }
            else if (Input.GetKeyDown(KeyCode.F9))
            {
                Api.Mark("smoke/exception");
                _first.ThrowOn(next);
            }
            else if (Input.GetKeyDown(KeyCode.F10)) Schedule("consecutive", next, 3, false);
        }

        private void Schedule(string name, int next, int frames, bool spin)
        {
            Api.Mark("smoke/" + name);
            _nextFrame = next;
            _remaining = frames;
            _spin = spin;
        }

        private void EarlySpike()
        {
            // At the first top-level node Unity may not have advanced Time.frameCount yet.
            if (_remaining == 0) return;
            if (Time.frameCount < _nextFrame - 1) return;
            _remaining--;
            if (_spin)
            {
                long start = Stopwatch.GetTimestamp();
                long duration = (Stopwatch.Frequency + 3) / 4;
                while (Stopwatch.GetTimestamp() - start < duration) { }
            }
            else Thread.Sleep(250);
        }
    }

    public sealed class DelayBehaviour : MonoBehaviour
    {
        private int _updateFrame = -1, _throwFrame = -1, _delayMs;

        internal void Delay(int frame, int milliseconds)
        {
            _updateFrame = frame;
            _delayMs = milliseconds;
        }

        internal void ThrowOn(int frame) => _throwFrame = frame;

        private void Update()
        {
            if (Time.frameCount != _updateFrame) return;
            _updateFrame = -1;
            Thread.Sleep(_delayMs);
        }

        private void LateUpdate()
        {
            if (Time.frameCount != _throwFrame) return;
            _throwFrame = -1;
            Thread.Sleep(210);
            throw new InvalidOperationException("CuProf smoke callback");
        }
    }
}

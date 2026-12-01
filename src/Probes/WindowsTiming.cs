using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace CuProf.Probes
{
    internal static class WindowsTiming
    {
        internal static bool CpuEnabled { get; private set; }
        internal static bool EtwEnabled => _spike != null;
        internal static uint? ProcessId { get; private set; }
        internal static uint? MainThreadId { get; private set; }

        private static long _previousCpu = -1, _firstPhaseCpu = -1;
        private static IntPtr _library, _thread;
        private static Spike _spike;
        private static Stop _stop;

        internal static void Init(bool cpu, bool etw)
        {
            if (!cpu && !etw) return;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Plugin.Log.LogWarning("Windows timing probes disabled: Windows is required.");
                return;
            }
            try
            {
                ProcessId = GetCurrentProcessId();
                MainThreadId = GetCurrentThreadId();
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                Plugin.Log.LogWarning("Windows timing probes disabled: " + e.Message);
                return;
            }
            if (cpu)
            {
                try
                {
                    _thread = GetCurrentThread(); // pseudo-handle; only read it on the Unity thread
                    CpuEnabled = true;
                    ReadCpu(); // Resolve the entry point before the first export; never seed the frame baseline here.
                }
                catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
                {
                    DisableCpu(e);
                }
            }
            if (etw) InitEtw();
        }

        private static void DisableCpu(Exception e)
        {
            CpuEnabled = false;
            Plugin.Log.LogWarning("MainThreadCpuTimes disabled: " + e.Message);
        }

        internal static long ReadCpu()
        {
            if (!CpuEnabled) return -1;
            try
            {
                if (GetThreadTimes(_thread, out _, out _, out var kernel, out var user))
                    return kernel.Ticks + user.Ticks;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                DisableCpu(e);
            }
            return -1;
        }

        internal static void CaptureFirstPhase() => _firstPhaseCpu = ReadCpu();

        internal static (long main, long beforeFirstPhase) CompleteCpu(long end, bool wallValid)
        {
            long previous = _previousCpu;
            long first = _firstPhaseCpu;
            _previousCpu = end;
            _firstPhaseCpu = -1;
            if (previous < 0 || end < previous) return (-1, -1);
            return (end - previous, wallValid && first >= previous && first <= end ? first - previous : -1);
        }

        private static void InitEtw()
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                Plugin.Log.LogWarning("EtwSpikeMarkers disabled: a Windows x64 process is required.");
                return;
            }

            try
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(typeof(Plugin).Assembly.Location));
                string path = Path.Combine(directory, "CuProf.Etw.dll");
                _library = LoadLibraryExW(path, IntPtr.Zero, 0x00000100 | 0x00000800); // DLL_LOAD_DIR | SYSTEM32
                if (_library == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot load " + path +
                    " (Win32 error " + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ").");

                var start = GetExport<Start>("CuprofEtwStart");
                var spike = GetExport<Spike>("CuprofEtwSpike");
                var stop = GetExport<Stop>("CuprofEtwStop");
                uint result = start();
                if (result != 0) throw new InvalidOperationException("TraceLogging registration failed: " + result);
                _stop = stop;
                _spike = spike;
            }
            catch (Exception e) when (e is Win32Exception || e is EntryPointNotFoundException || e is DllNotFoundException
                                      || e is InvalidOperationException || e is IOException || e is ArgumentException
                                      || e is NotSupportedException)
            {
                Plugin.Log.LogWarning("EtwSpikeMarkers disabled: " + e.Message);
                Shutdown();
            }
        }

        private static T GetExport<T>(string name) where T : Delegate
        {
            IntPtr address = GetProcAddress(_library, name);
            if (address == IntPtr.Zero) throw new EntryPointNotFoundException("CuProf.Etw.dll is missing " + name + ".");
            return Marshal.GetDelegateForFunctionPointer<T>(address);
        }

        internal static (long start, long end) EmitSpike(uint frame, long frameStart, long frameEnd)
        {
            if (_spike == null) return (-1, -1);
            long start = Stopwatch.GetTimestamp();
            uint attempted = _spike(frame, frameStart, frameEnd, Stopwatch.Frequency, start);
            long end = Stopwatch.GetTimestamp();
            return attempted == 1 ? (start, end) : (-1, -1);
        }

        internal static void Shutdown()
        {
            _stop?.Invoke();
            _stop = null;
            _spike = null;
            if (_library == IntPtr.Zero) return;
            FreeLibrary(_library);
            _library = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime
        {
            public uint Low, High;
            public long Ticks => ((long)High << 32) | Low;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint Start();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint Spike(uint frame, long frameStartTick, long frameEndTick, long tickFrequency, long emitStartTick);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Stop();

        [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetThreadTimes(IntPtr thread, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr module);
    }
}

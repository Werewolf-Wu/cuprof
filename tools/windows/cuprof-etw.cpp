#include <windows.h>
#include <winmeta.h>
#include <TraceLoggingProvider.h>
#include <stdint.h>

TRACELOGGING_DEFINE_PROVIDER(
    g_cuprof, "CuProf",
    (0x4f7b93d2, 0x5a6a, 0x46e9, 0xa3, 0xd9, 0xb9, 0xe4, 0x21, 0x17, 0xed, 0x6a));

extern "C" __declspec(dllexport) uint32_t __cdecl CuprofEtwStart()
{
    return TraceLoggingRegister(g_cuprof);
}

extern "C" __declspec(dllexport) uint32_t __cdecl CuprofEtwSpike(
    uint32_t frame, int64_t frameStartTick, int64_t frameEndTick, int64_t tickFrequency, int64_t emitStartTick)
{
    if (!TraceLoggingProviderEnabled(g_cuprof, WINEVENT_LEVEL_INFO, 0x1)) return 0;
    TraceLoggingWrite(g_cuprof, "FrameSpike",
        TraceLoggingLevel(WINEVENT_LEVEL_INFO), TraceLoggingKeyword(0x1),
        TraceLoggingUInt32(frame, "frame"), TraceLoggingInt64(frameStartTick, "frameStartTick"),
        TraceLoggingInt64(frameEndTick, "frameEndTick"), TraceLoggingInt64(tickFrequency, "tickFrequency"),
        TraceLoggingInt64(emitStartTick, "emitStartTick"));
    return 1;
}

extern "C" __declspec(dllexport) void __cdecl CuprofEtwStop()
{
    TraceLoggingUnregister(g_cuprof);
}

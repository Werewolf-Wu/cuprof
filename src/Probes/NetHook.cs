using System.Collections.Generic;
using CuProf.Core;

namespace CuProf.Probes
{
    /// <summary>Snapshot shown by the HUD and console (main thread).</summary>
    public sealed class NetView
    {
        public byte Status;     // 0 absent, 1 disabled, 2 init failed, 3 idle, 4 connecting, 5 connected
        public byte Role;       // 0 none, 1 client, 2 host, 3 dedicated
        public byte Transport;  // 0 none, 1 LiteNetLib, 2 Steam, 3 other
        public int Players;
        public ushort ServerTick;
        public byte Quality;
        public float LocalPingMs = -1, AvgPeerPingMs = -1, MaxPeerPingMs = -1;
        public float UpBps, DownBps, UpPps, DownPps, LossPct = -1;
        public int PendingReliable = -1, PendingUnreliable = -1;
        public float QueueTimeMs = -1;
        public long AttributedUpBytes, AttributedDownBytes; // last interval

        public static readonly string[] StatusNames = { "absent", "disabled", "init failed", "idle", "connecting", "connected" };
        public static readonly string[] RoleNames = { "none", "client", "host", "dedicated" };
        public static readonly string[] TransportNames = { "none", "LiteNetLib", "Steam", "other" };
    }

    /// <summary>Together-independent shared state, so code outside Probes/Together never loads Together types.</summary>
    public static class NetHook
    {
        public static bool Present;
        public static string Version = "";
        public static readonly NetView View = new NetView();
        public static readonly List<string> Report = new List<string>();
        public static RecordRing Ring;
        /// <summary>Set by TogetherProbe.Install; called every frame with (now, frame).</summary>
        public static System.Action<double, int> Tick;
        public static readonly string[] MsgNames = new string[256];

        // Running totals since start / reset, [0]=received [1]=sent [2]=host loopback
        public static readonly long[][] TotalCount = { new long[256], new long[256], new long[256] };
        public static readonly long[][] TotalBytes = { new long[256], new long[256], new long[256] };
        public static readonly long[][] TotalTicks = { new long[256], new long[256], new long[256] };
        public static readonly string[] DirNames = { "recv", "sent", "loopback" };
        // Last completed 1 s window
        public static readonly long[][] LastBytes = { new long[256], new long[256], new long[256] };
        public static readonly int[][] LastCount = { new int[256], new int[256], new int[256] };

        public static string MsgName(int id) => MsgNames[id & 255] ?? ("msg" + id);

        public static void ResetTotals()
        {
            for (int d = 0; d < 3; d++)
            {
                System.Array.Clear(TotalCount[d], 0, 256);
                System.Array.Clear(TotalBytes[d], 0, 256);
                System.Array.Clear(TotalTicks[d], 0, 256);
            }
        }
    }
}

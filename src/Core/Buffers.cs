using System;

namespace CuProf.Core
{
    /// <summary>Little-endian writer into a reusable byte array.</summary>
    public sealed class RecordWriter
    {
        public byte[] Buf;
        public int Pos;

        public RecordWriter(int capacity) { Buf = new byte[capacity]; }

        public void Reset() { Pos = 0; }

        private void Ensure(int n)
        {
            if (Pos + n <= Buf.Length) return;
            var b = new byte[Math.Max(Buf.Length * 2, Pos + n)];
            Buffer.BlockCopy(Buf, 0, b, 0, Pos);
            Buf = b;
        }

        public unsafe void U8(byte v) { Ensure(1); Buf[Pos++] = v; }
        public unsafe void U16(ushort v) { Ensure(2); fixed (byte* p = &Buf[Pos]) *(ushort*)p = v; Pos += 2; }
        public unsafe void I32(int v) { Ensure(4); fixed (byte* p = &Buf[Pos]) *(int*)p = v; Pos += 4; }
        public unsafe void U32(uint v) { Ensure(4); fixed (byte* p = &Buf[Pos]) *(uint*)p = v; Pos += 4; }
        public unsafe void I64(long v) { Ensure(8); fixed (byte* p = &Buf[Pos]) *(long*)p = v; Pos += 8; }
        public unsafe void F32(float v) { Ensure(4); fixed (byte* p = &Buf[Pos]) *(float*)p = v; Pos += 4; }
        public unsafe void F64(double v) { Ensure(8); fixed (byte* p = &Buf[Pos]) *(double*)p = v; Pos += 8; }

        /// <summary>Patch a u32 at an earlier offset (used for the record length prefix).</summary>
        public unsafe void PatchU32(int at, uint v) { fixed (byte* p = &Buf[at]) *(uint*)p = v; }

        public static ushort Sat16(int v) => v <= 0 ? (ushort)0 : v >= 65535 ? (ushort)65535 : (ushort)v;
        public static byte Sat8(long v) => v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)v;
    }

    /// <summary>
    /// Circular byte store of variable-length records with a timestamp index.
    /// Main-thread only; Copy* returns detached arrays that can be handed to the writer thread.
    /// </summary>
    public sealed class RecordRing
    {
        private readonly byte[] _buf;
        private long _head; // total bytes ever written

        private readonly long[] _start;
        private readonly int[] _len;
        private readonly double[] _time;
        private long _recTotal;

        public RecordRing(int bytes, int maxRecords)
        {
            _buf = new byte[Math.Max(1 << 16, bytes)];
            _start = new long[maxRecords];
            _len = new int[maxRecords];
            _time = new double[maxRecords];
        }

        public int Capacity => _buf.Length;

        public void Append(byte[] src, int len, double time)
        {
            if (len > _buf.Length) return;
            int phys = (int)(_head % _buf.Length);
            int first = Math.Min(len, _buf.Length - phys);
            Buffer.BlockCopy(src, 0, _buf, phys, first);
            if (first < len) Buffer.BlockCopy(src, first, _buf, 0, len - first);

            int slot = (int)(_recTotal % _start.Length);
            _start[slot] = _head;
            _len[slot] = len;
            _time[slot] = time;
            _recTotal++;
            _head += len;
        }

        private bool Valid(long rec)
        {
            if (rec < 0 || rec >= _recTotal || _recTotal - rec > _start.Length) return false;
            int slot = (int)(rec % _start.Length);
            return _head - _start[slot] <= _buf.Length;
        }

        /// <summary>Copies all records with time >= since (contiguous, oldest first).</summary>
        public byte[] CopySince(double since, out int records)
        {
            long first = _recTotal;
            for (long r = _recTotal - 1; r >= 0 && Valid(r); r--)
            {
                if (_time[(int)(r % _start.Length)] < since) break;
                first = r;
            }
            records = (int)(_recTotal - first);
            if (records == 0) return Array.Empty<byte>();
            long from = _start[(int)(first % _start.Length)];
            int total = (int)(_head - from);
            var dst = new byte[total];
            int phys = (int)(from % _buf.Length);
            int part = Math.Min(total, _buf.Length - phys);
            Buffer.BlockCopy(_buf, phys, dst, 0, part);
            if (part < total) Buffer.BlockCopy(_buf, 0, dst, part, total - part);
            return dst;
        }

        /// <summary>Seconds of history currently held.</summary>
        public double Span(double now)
        {
            long oldest = _recTotal - 1;
            while (oldest - 1 >= 0 && Valid(oldest - 1)) oldest--;
            return _recTotal == 0 ? 0 : now - _time[(int)(oldest % _start.Length)];
        }
    }
}

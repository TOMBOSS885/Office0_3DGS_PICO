#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace RoomXR
{
    // Start and Count are in points. Revision belongs to this block, not the
    // flattened frame. A GPU cache must also match the session and destination.
    internal readonly struct GaussianRange
    {
        public readonly uint Id;
        public readonly int Start, Count, Revision;

        internal GaussianRange(uint id, int start, int count, int revision)
        {
            Id = id;
            Start = start;
            Count = count;
            Revision = revision;
        }
    }

    // Exclusive to the consumer between Take and Recycle. Only the first
    // Count points and BlockCount ranges are valid, independent of capacity.
    internal sealed class GaussianFrame
    {
        public string Session;
        public int Revision, Tag, Count, BlockCount;
        public double ReadyMs;
        public float[] Centers;
        public byte[] Packed;
        public GaussianRange[] Ranges;
        public readonly float[] Min = new float[3], Max = new float[3], Pose = new float[15];
        internal object Lease;
    }

    // GSP1 is little endian, with UUID.bytes in network order. One reader
    // owns the stream and scratch. A published map and its blocks are immutable.
    internal sealed class GaussianProtocol
    {
        internal enum Kind { Snapshot = 1, Delta, Complete, Heartbeat }

        internal struct Header
        {
            internal Kind Kind;
            internal string Session;
            internal int Tag, Revision, BaseRevision, BlockCount, PayloadBytes, ChangedPoints;
            public override string ToString() =>
                $"session={Session} kind={Kind} revision={Revision} base={BaseRevision} tag={Tag} blocks={BlockCount} bytes={HeaderBytes + PayloadBytes}";
        }

        internal sealed class Block
        {
            internal uint Id;
            internal int Count, Revision;
            internal byte[] Data;
            internal readonly float[] Min = new float[3], Max = new float[3];
        }

        internal sealed class Map
        {
            internal Header Header;
            internal float[] Pose;
            internal Block[] Blocks;
            internal int Count;
        }

        const int HeaderBytes = 40, PoseBytes = 60, MaxBlocks = 65536;
        const int CenterBytes = 16, PackedBytes = 72, PointBytes = CenterBytes + PackedBytes;
        const int ChunkBytes = 65536;
        readonly byte[] scratch = new byte[ChunkBytes];
        readonly int maxPoints;
        readonly Func<long, bool> canAllocate;
        readonly Func<bool> cancelled;
        long bytes, outstanding;

        internal long Bytes => Interlocked.Read(ref bytes);
        internal static double NowMs => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);

        internal GaussianProtocol(int maxPoints, Func<long, bool> canAllocate, Func<bool> cancelled)
        {
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("GSP1 requires little endian.");
            if (maxPoints < 1 || maxPoints > 4_000_000) throw new ArgumentOutOfRangeException(nameof(maxPoints));
            this.maxPoints = maxPoints;
            this.canAllocate = canAllocate;
            this.cancelled = cancelled;
        }

        void CheckStop()
        {
            if (cancelled()) throw new OperationCanceledException();
        }

        // The socket thread can be part-way through a large packet while the
        // other thread grows its output. Check both outstanding reservations
        // against the same headroom, without holding a lock across I/O or callbacks.
        sealed class Reservation : IDisposable
        {
            readonly GaussianProtocol protocol;
            long remaining;

            internal Reservation(GaussianProtocol protocol, long extra)
            {
                this.protocol = protocol;
                remaining = extra;
                long total = Interlocked.Add(ref protocol.outstanding, extra);
                try
                {
                    if (!protocol.canAllocate(total))
                        throw new InvalidOperationException($"GSP1 内存不足，无法分配 {total} 字节，保留已显示地图");
                    protocol.CheckStop();
                }
                catch { Dispose(); throw; }
            }

            internal void Allocated(long size)
            {
                remaining -= size;
                Interlocked.Add(ref protocol.outstanding, -size);
            }

            public void Dispose() => Allocated(remaining);
        }

        Reservation Reserve(long extra)
        {
            CheckStop();
            return extra > 0 && canAllocate != null ? new Reservation(this, extra) : null;
        }

        void Read(Stream stream, byte[] target, int length)
        {
            for (int pos = 0; pos < length;)
            {
                CheckStop();
                int n = stream.Read(target, pos, Math.Min(ChunkBytes, length - pos));
                if (n <= 0) throw new EndOfStreamException($"GSP1 EOF ({pos}/{length})");
                Interlocked.Add(ref bytes, n);
                pos += n;
            }
        }

        internal Header ReadHeader(Stream stream)
        {
            Read(stream, scratch, HeaderBytes);
            var b = scratch;
            if (BitConverter.ToUInt32(b, 0) != 0x31505347) throw new InvalidDataException("GSP1 magic");
            var h = new Header {
                Kind = (Kind)BitConverter.ToUInt16(b, 4), Tag = BitConverter.ToUInt16(b, 6),
                // Guid(byte[]) would reverse the first three fields of the Python UUID.
                Session = BitConverter.ToString(b, 8, 16).Replace("-", "").ToLowerInvariant(),
                Revision = BitConverter.ToInt32(b, 24), BaseRevision = BitConverter.ToInt32(b, 28),
                BlockCount = BitConverter.ToInt32(b, 32), PayloadBytes = BitConverter.ToInt32(b, 36)
            };
            if (h.Kind < Kind.Snapshot || h.Kind > Kind.Heartbeat || h.Tag > 3 ||
                h.Session == "00000000000000000000000000000000" ||
                (h.Revision < 1 && !(h.Revision == 0 && h.Kind == Kind.Heartbeat)))
                throw new InvalidDataException("GSP1 invalid header " + h);
            if (h.Kind == Kind.Heartbeat || h.Kind == Kind.Complete)
            {
                if (h.BaseRevision != h.Revision || h.BlockCount != 0 || h.PayloadBytes != 0)
                    throw new InvalidDataException("GSP1 invalid control " + h);
                return h;
            }

            bool snapshot = h.Kind == Kind.Snapshot;
            if ((snapshot ? h.BaseRevision != 0 : h.Revision < 2 || h.BaseRevision != h.Revision - 1) ||
                h.BlockCount < 1 || h.BlockCount > MaxBlocks)
                throw new InvalidDataException("GSP1 invalid revision or block count " + h);
            long data = (long)h.PayloadBytes - 8L * h.BlockCount - (snapshot ? PoseBytes : 0);
            if (data < 0 || data % PointBytes != 0 ||
                (snapshot && data / PointBytes < h.BlockCount))
                throw new InvalidDataException("GSP1 invalid payload size " + h);
            CheckLimit(data / PointBytes);
            h.ChangedPoints = (int)(data / PointBytes);
            return h;
        }

        // Stale packets never touch block state or require a map-sized allocation.
        internal void Discard(Stream stream, Header h)
        {
            for (int left = h.PayloadBytes; left > 0; left -= ChunkBytes)
                Read(stream, scratch, Math.Min(left, ChunkBytes));
        }

        float[] ReadPose(Stream stream)
        {
            Read(stream, scratch, PoseBytes);
            var p = new float[15];
            Buffer.BlockCopy(scratch, 0, p, 0, PoseBytes);
            foreach (float v in p)
                if (!float.IsFinite(v)) throw new InvalidDataException("GSP1 non-finite pose");
            // Match the publisher's cross(forward, up) and look checks.
            double x = (double)p[4]*p[8] - (double)p[5]*p[7];
            double y = (double)p[5]*p[6] - (double)p[3]*p[8];
            double z = (double)p[3]*p[7] - (double)p[4]*p[6];
            double horizontal = (double)p[12]*p[12] + (double)p[14]*p[14];
            if (x*x + y*y + z*z < 1e-16 ||
                horizontal <= 1e-10 * Math.Max(1.0, horizontal + (double)p[13]*p[13]))
                throw new InvalidDataException("GSP1 degenerate pose");
            return p;
        }

        // Validate once per replacement. Keep the renderer's original SH2 bytes
        // and raw xyz (metres, Y down). No sigmoid, covariance scaling or Y flip.
        void Validate(Block block)
        {
            int geo = block.Count * CenterBytes;
            var c = MemoryMarshal.Cast<byte, float>(block.Data.AsSpan(0, geo));
            var h = MemoryMarshal.Cast<byte, ushort>(block.Data.AsSpan(geo));
            for (int k = 0; k < 3; k++) block.Min[k] = block.Max[k] = c[k];
            for (int i = 0, a = 0; i < block.Count; i++, a += 36)
            {
                if ((i & 4095) == 0) CheckStop();
                for (int k = 0; k < 3; k++)
                {
                    float v = c[i * 4 + k];
                    if (!float.IsFinite(v)) throw new InvalidDataException("GSP1 non-finite center");
                    if (v < block.Min[k]) block.Min[k] = v;
                    if (v > block.Max[k]) block.Max[k] = v;
                }
                float alpha = c[i * 4 + 3];
                if (!(alpha >= 0 && alpha <= 1)) throw new InvalidDataException("GSP1 invalid alpha");
                for (int j = a; j < a + 6; j++)
                    if ((h[j] & 0x7fff) > 0x3c00) throw new InvalidDataException("GSP1 unnormalized covariance");
                for (int j = a + 6; j < a + 33; j++)
                    if ((h[j] & 0x7c00) == 0x7c00) throw new InvalidDataException("GSP1 non-finite SH");
                // Negative zero is a valid zero in binary16.
                if (h[a] > 0x8000 || h[a + 3] > 0x8000 || h[a + 5] > 0x8000 ||
                    ((h[a + 33] | h[a + 35]) & 0x7fff) != 0 ||
                    (h[a + 34] >= 0x7c00 && h[a + 34] != 0x8000))
                    throw new InvalidDataException("GSP1 invalid covariance diagonal, unit or padding");
            }
        }

        internal Map ReadUpdate(Stream stream, Header h, Map current)
        {
            bool snapshot = h.Kind == Kind.Snapshot;
            if (!snapshot && (h.Kind != Kind.Delta || current == null ||
                h.Session != current.Header.Session || h.BaseRevision != current.Header.Revision))
                throw new InvalidDataException("GSP1 missing delta base");
            // Budget the whole transaction before reading any variable-sized data.
            // Include byte arrays, block objects, bounds, and the merged reference index.
            int oldSize = snapshot ? 0 : current.Blocks.Length;
            using var budget = Reserve(512L + 256L * h.BlockCount + 8L * oldSize + (long)PointBytes * h.ChangedPoints);
            float[] pose = snapshot ? ReadPose(stream) : current.Pose;
            var changes = new Block[h.BlockCount];
            int left = h.ChangedPoints;
            for (int k = 0; k < changes.Length; k++)
            {
                Read(stream, scratch, 8);
                uint id = BitConverter.ToUInt32(scratch, 0);
                int n = BitConverter.ToInt32(scratch, 4);
                if (n < 0 || n > left || (snapshot && n == 0))
                    throw new InvalidDataException("GSP1 invalid point count in block " + id);
                left -= n;
                var b = changes[k] = new Block { Id = id, Count = n, Revision = h.Revision };
                if (n == 0) continue;
                b.Data = new byte[n * PointBytes];
                budget?.Allocated(b.Data.Length);
                Read(stream, b.Data, b.Data.Length);
                Validate(b);
            }
            if (left != 0) throw new InvalidDataException("GSP1 trailing payload");
            Array.Sort(changes, (a, b) => a.Id.CompareTo(b.Id));
            for (int i = 1; i < changes.Length; i++)
                if (changes[i].Id == changes[i - 1].Id) throw new InvalidDataException("GSP1 duplicate block ID");
            CheckStop();
            var map = new Map { Header = h, Pose = pose, Blocks = changes, Count = h.ChangedPoints };
            if (!snapshot) Merge(map, current);
            return map;
        }

        // Merge sorted indexes, sharing unchanged blocks. A failed edit cannot
        // modify the previous map. Enforce limits on the final state, not the
        // transient order of inserts and deletions in the packet.
        void Merge(Map next, Map current)
        {
            var old = current.Blocks;
            var changes = next.Blocks;
            int size = old.Length, points = current.Count + next.Count;
            int i = 0;
            foreach (var b in changes)
            {
                while (i < old.Length && old[i].Id < b.Id) i++;
                if (i < old.Length && old[i].Id == b.Id)
                {
                    points -= old[i].Count;
                    if (b.Count == 0) size--;
                }
                else if (b.Count == 0) throw new InvalidDataException("GSP1 missing deletion target");
                else size++;
            }
            CheckLimit(points);
            if (points < 1 || size < 1 || size > MaxBlocks)
                throw new InvalidDataException("GSP1 empty or oversized map");

            var merged = new Block[size];
            i = 0;
            int j = 0;
            foreach (var b in changes)
            {
                while (i < old.Length && old[i].Id < b.Id) merged[j++] = old[i++];
                if (i < old.Length && old[i].Id == b.Id) i++;
                if (b.Count != 0) merged[j++] = b;
            }
            Array.Copy(old, i, merged, j, old.Length - i);
            next.Count = points;
            next.Blocks = merged;
        }

        void CheckLimit(long count)
        {
            if (count > maxPoints)
                throw new InvalidDataException($"实时地图 {count:N0} 个高斯，超过接收上限 {maxPoints:N0}。请调整上限或减少发送端点数后重新播放。");
        }

        internal GaussianFrame Flatten(Map map, GaussianFrame reuse)
        {
            int n = map.Count, blocks = map.Blocks.Length;
            int previous = reuse == null ? 0 : reuse.Packed.Length / PackedBytes;
            bool grow = previous < n;
            bool index = reuse == null || reuse.Ranges.Length < blocks;
            int capacity = Math.Min(maxPoints, Math.Max(n, Math.Max(256, previous + previous / 2)));
            int slots = Math.Min(MaxBlocks, Math.Max(blocks, reuse == null ? 64 : reuse.Ranges.Length * 3 / 2));
            using var budget = Reserve((grow ? (long)capacity * PointBytes + 128 : 0) +
                                       (index ? slots * 16L + 64 : 0) + (reuse == null ? 384 : 0));
            var frame = reuse ?? new GaussianFrame();
            if (grow)
            {
                frame.Centers = new float[capacity * 4];
                budget?.Allocated(capacity * CenterBytes);
                CheckStop();
                frame.Packed = new byte[capacity * PackedBytes];
                budget?.Allocated(capacity * PackedBytes);
            }
            if (index) frame.Ranges = new GaussianRange[slots];
            Array.Copy(map.Pose, frame.Pose, 15);
            int start = 0, slot = 0;
            foreach (var b in map.Blocks)
            {
                CheckStop();
                frame.Ranges[slot++] = new GaussianRange(b.Id, start, b.Count, b.Revision);
                for (int k = 0; k < 3; k++)
                {
                    if (start == 0 || b.Min[k] < frame.Min[k]) frame.Min[k] = b.Min[k];
                    if (start == 0 || b.Max[k] > frame.Max[k]) frame.Max[k] = b.Max[k];
                }
                int geo = b.Count * CenterBytes;
                Copy(b.Data, 0, frame.Centers, start * CenterBytes, geo);
                Copy(b.Data, geo, frame.Packed, start * PackedBytes, b.Count * PackedBytes);
                start += b.Count;
            }
            frame.Session = map.Header.Session;
            frame.Revision = map.Header.Revision;
            frame.Tag = map.Header.Tag;
            frame.BlockCount = blocks;
            frame.Count = n;
            frame.ReadyMs = NowMs;
            return frame;
        }

        void Copy(byte[] source, int from, Array target, int to, int length)
        {
            const int chunk = 4 * 1024 * 1024;
            for (int i = 0; i < length; i += chunk)
            {
                if (i != 0) CheckStop();
                Buffer.BlockCopy(source, from + i, target, to + i, Math.Min(chunk, length - i));
            }
        }
    }
}
#endif

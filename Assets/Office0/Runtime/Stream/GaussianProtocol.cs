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
        public ulong SourceFrame, SourceUs;
        public double ReadyMs;
        public float[] Centers;
        public byte[] Packed;
        public GaussianRange[] Ranges;
        public readonly float[] Min = new float[3], Max = new float[3], Pose = new float[15];
        internal object Lease;
    }

    // Both versions are little endian, with UUID.bytes in network order. One reader
    // owns the stream and scratch. A published map and its blocks are immutable.
    internal sealed class GaussianProtocol
    {
        internal enum Kind { Snapshot = 1, Delta, Complete, Heartbeat }

        internal struct Header
        {
            internal Kind Kind;
            internal string Session;
            internal bool V2;
            internal ulong SourceFrame, SourceUs;
            internal int TraceBytes => V2 && BlockCount != 0 ? 20 : 0;
            internal int Tag, Revision, BaseRevision, BlockCount, PayloadBytes, ChangedPoints;
            public override string ToString() =>
                $"session={Session} kind={Kind} revision={Revision} base={BaseRevision} tag={Tag} blocks={BlockCount} bytes={HeaderBytes + PayloadBytes} protocol={(V2 ? "GSP2" : "GSP1")} {Trace(SourceFrame, SourceUs)}";
        }

        internal sealed class Block
        {
            internal uint Id;
            internal int Count, Revision;
            internal bool ConstantColor;
            internal byte[] Data;
            internal readonly float[] Min = new float[3], Max = new float[3];
        }

        internal sealed class Map
        {
            internal Header Header;
            internal float[] Pose;
            internal Block[] Blocks;
            internal int Count;
            // Keep the last known source across unlabelled corrections. The
            // actual header still reports unknown to the renderer and recorder.
            internal ulong KnownFrame = ulong.MaxValue, KnownUs = ulong.MaxValue;
        }

        const int HeaderBytes = 40, PoseBytes = 60, MaxBlocks = 65536;
        const int CenterBytes = 16, PackedBytes = 72, PointBytes = CenterBytes + PackedBytes;
        const int ChunkBytes = 65536, CompactBytes = 20;
        readonly byte[] scratch = new byte[ChunkBytes];
        readonly byte[] input = new byte[ChunkBytes];
        int buffered, offset, toRead;
        readonly int maxPoints;
        readonly Func<long, bool> canAllocate;
        readonly Func<bool> cancelled;
        long bytes, outstanding, readTicks;

        internal long Bytes => Interlocked.Read(ref bytes);
        internal double SocketReadMs => readTicks * (1000.0 / Stopwatch.Frequency);
        internal static double NowMs => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);
        internal static string Trace(ulong frame, ulong stamp) =>
            frame == ulong.MaxValue || stamp == ulong.MaxValue ? "input=- timestampUs=-" : $"input={frame} timestampUs={stamp}";

        internal GaussianProtocol(int maxPoints, Func<long, bool> canAllocate, Func<bool> cancelled)
        {
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("GSP requires little endian.");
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
                        throw new InvalidOperationException($"GSP 内存不足，无法分配 {total} 字节，保留已显示地图");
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

        int Pull(Stream stream, byte[] target, int pos, int count)
        {
            CheckStop();
            long before = Stopwatch.GetTimestamp();
            int n = stream.Read(target, pos, count);
            readTicks += Stopwatch.GetTimestamp() - before;
            if (n <= 0) throw new EndOfStreamException($"GSP EOF ({pos}/{pos+count})");
            Interlocked.Add(ref bytes, n);
            return n;
        }

        // Batch tiny block headers and payloads, never read beyond a transaction.
        // Count partial socket reads immediately, even if the last byte stalls.
        void Read(Stream stream, byte[] target, int length)
        {
            int pos = 0;
            while (pos < length)
            {
                CheckStop();
                if (buffered == 0)
                {
                    if (toRead <= 0) throw new InvalidDataException("GSP read beyond payload");
                    if (length-pos >= ChunkBytes || length-pos == toRead)
                    {
                        int n = Pull(stream, target, pos, Math.Min(ChunkBytes, toRead));
                        toRead -= n;
                        pos += n;
                        continue;
                    }
                    buffered = Pull(stream, input, 0, Math.Min(ChunkBytes, toRead));
                    toRead -= buffered;
                    offset = 0;
                }
                int take = Math.Min(buffered, length-pos);
                Buffer.BlockCopy(input, offset, target, pos, take);
                pos += take;
                offset += take;
                buffered -= take;
            }
        }

        internal Header ReadHeader(Stream stream)
        {
            // A reconnect may follow an incomplete payload.
            buffered = offset = 0;
            toRead = HeaderBytes;
            Read(stream, scratch, HeaderBytes);
            var b = scratch;
            uint magic = BitConverter.ToUInt32(b, 0);
            if (magic != 0x31505347 && magic != 0x32505347) throw new InvalidDataException("GSP magic");
            var h = new Header {
                V2 = magic == 0x32505347, SourceFrame = ulong.MaxValue, SourceUs = ulong.MaxValue,
                Kind = (Kind)BitConverter.ToUInt16(b, 4), Tag = BitConverter.ToUInt16(b, 6),
                // Guid(byte[]) would reverse the first three fields of the Python UUID.
                Session = BitConverter.ToString(b, 8, 16).Replace("-", "").ToLowerInvariant(),
                Revision = BitConverter.ToInt32(b, 24), BaseRevision = BitConverter.ToInt32(b, 28),
                BlockCount = BitConverter.ToInt32(b, 32), PayloadBytes = BitConverter.ToInt32(b, 36)
            };
            if (h.Kind < Kind.Snapshot || h.Kind > Kind.Heartbeat || h.Tag > 3 ||
                h.Session == "00000000000000000000000000000000" ||
                (h.Revision < 1 && !(h.Revision == 0 && h.Kind == Kind.Heartbeat)))
                throw new InvalidDataException("GSP invalid header " + h);
            if (h.Kind == Kind.Heartbeat || h.Kind == Kind.Complete)
            {
                int maxTag = h.V2 && h.Kind == Kind.Complete ? 1 : 0;
                if (h.Tag > maxTag || h.BaseRevision != h.Revision || h.BlockCount != 0 || h.PayloadBytes != 0)
                    throw new InvalidDataException("GSP invalid control " + h);
                return h;
            }

            bool snapshot = h.Kind == Kind.Snapshot;
            if ((snapshot ? h.BaseRevision != 0 : h.BaseRevision < 1 || h.BaseRevision >= h.Revision ||
                 (!h.V2 && h.BaseRevision != h.Revision - 1)) ||
                h.BlockCount < 1 || h.BlockCount > MaxBlocks)
                throw new InvalidDataException("GSP invalid revision or block count " + h);
            long data = (long)h.PayloadBytes - h.TraceBytes - 8L * h.BlockCount - (snapshot ? PoseBytes : 0);
            if (data < 0)
                throw new InvalidDataException("GSP invalid payload size " + h);
            CheckLimit(data / PointBytes);
            h.ChangedPoints = (int)(data / PointBytes);
            if (h.V2)
            {
                toRead = h.TraceBytes;
                Read(stream, scratch, h.TraceBytes);
                h.SourceFrame = BitConverter.ToUInt64(scratch, 0);
                h.SourceUs = BitConverter.ToUInt64(scratch, 8);
                h.ChangedPoints = BitConverter.ToInt32(scratch, 16);
            }
            CheckLimit(h.ChangedPoints);
            long saved = (long)h.ChangedPoints * PointBytes - data;
            int saving = PackedBytes - CompactBytes;
            if (h.ChangedPoints < 0 || (snapshot && h.ChangedPoints < h.BlockCount) ||
                saved < 0 || saved % saving != 0 || saved > (h.V2 ? (long)h.ChangedPoints * saving : 0))
                throw new InvalidDataException("GSP invalid payload size " + h);
            toRead = h.PayloadBytes - h.TraceBytes;
            return h;
        }

        // Stale packets never touch block state or require a map-sized allocation.
        internal void Discard(Stream stream, Header h)
        {
            for (int left = h.PayloadBytes - h.TraceBytes; left > 0; left -= ChunkBytes)
                Read(stream, scratch, Math.Min(left, ChunkBytes));
        }

        float[] ReadPose(Stream stream)
        {
            Read(stream, scratch, PoseBytes);
            var p = new float[15];
            Buffer.BlockCopy(scratch, 0, p, 0, PoseBytes);
            foreach (float v in p)
                if (!float.IsFinite(v)) throw new InvalidDataException("GSP non-finite pose");
            // Match the publisher's cross(forward, up) and look checks.
            double x = (double)p[4]*p[8] - (double)p[5]*p[7];
            double y = (double)p[5]*p[6] - (double)p[3]*p[8];
            double z = (double)p[3]*p[7] - (double)p[4]*p[6];
            double horizontal = (double)p[12]*p[12] + (double)p[14]*p[14];
            if (x*x + y*y + z*z < 1e-16 ||
                horizontal <= 1e-10 * Math.Max(1.0, horizontal + (double)p[13]*p[13]))
                throw new InvalidDataException("GSP degenerate pose");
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
            int words = block.ConstantColor ? 10 : 36;
            int shEndOffset = block.ConstantColor ? 9 : 33;
            for (int i = 0, a = 0; i < block.Count; i++, a += words)
            {
                if ((i & 4095) == 0) CheckStop();
                for (int k = 0; k < 3; k++)
                {
                    float v = c[i * 4 + k];
                    if (!float.IsFinite(v)) throw new InvalidDataException("GSP non-finite center");
                    if (v < block.Min[k]) block.Min[k] = v;
                    if (v > block.Max[k]) block.Max[k] = v;
                }
                float alpha = c[i * 4 + 3];
                if (!(alpha >= 0 && alpha <= 1)) throw new InvalidDataException("GSP invalid alpha");
                for (int j = a; j < a + 6; j++)
                    if ((h[j] & 0x7fff) > 0x3c00) throw new InvalidDataException("GSP unnormalized covariance");
                // Each SH coefficient is one RGB triple, including the DC-only profile.
                int shEnd = a + shEndOffset;
                for (int j = a + 6; j < shEnd; j += 3)
                    if ((h[j] & 0x7c00) == 0x7c00 || (h[j+1] & 0x7c00) == 0x7c00 ||
                        (h[j+2] & 0x7c00) == 0x7c00)
                        throw new InvalidDataException("GSP non-finite SH");
                // Negative zero is a valid zero in binary16.
                ushort unit = h[a + (block.ConstantColor ? 9 : 34)];
                if (h[a] > 0x8000 || h[a + 3] > 0x8000 || h[a + 5] > 0x8000 ||
                    (!block.ConstantColor && ((h[a + 33] | h[a + 35]) & 0x7fff) != 0) ||
                    (unit >= 0x7c00 && unit != 0x8000))
                    throw new InvalidDataException("GSP invalid covariance diagonal, unit or padding");
            }
        }

        internal Map ReadUpdate(Stream stream, Header h, Map current)
        {
            bool snapshot = h.Kind == Kind.Snapshot;
            if (!snapshot && (h.Kind != Kind.Delta || current == null ||
                h.Session != current.Header.Session || h.BaseRevision != current.Header.Revision))
                throw new InvalidDataException("GSP missing delta base");
            bool sameSession = current != null && current.Header.Session == h.Session;
            ulong lastFrame = sameSession ? current.KnownFrame : ulong.MaxValue;
            ulong lastUs = sameSession ? current.KnownUs : ulong.MaxValue;
            if (h.SourceFrame != ulong.MaxValue && h.SourceUs != ulong.MaxValue)
            {
                if (lastFrame != ulong.MaxValue && (lastFrame != h.SourceFrame || lastUs != h.SourceUs) &&
                    (h.SourceFrame <= lastFrame || h.SourceUs <= lastUs))
                    throw new IOException("GSP source regressed or inconsistent");
                lastFrame = h.SourceFrame;
                lastUs = h.SourceUs;
            }
            // Budget the whole transaction before reading any variable-sized data.
            // Include byte arrays, block objects, bounds, and the merged reference index.
            int oldSize = snapshot ? 0 : current.Blocks.Length;
            int remaining = h.PayloadBytes - h.TraceBytes - (snapshot ? PoseBytes : 0);
            using var budget = Reserve(512L + 256L * h.BlockCount + 8L * oldSize + remaining);
            float[] pose = snapshot ? ReadPose(stream) : current.Pose;
            if (snapshot && sameSession && !pose.AsSpan().SequenceEqual(current.Pose))
                throw new IOException("GSP alignment changed within one session");
            var changes = new Block[h.BlockCount];
            int left = h.ChangedPoints;
            for (int k = 0; k < changes.Length; k++)
            {
                if (remaining < 8) throw new InvalidDataException("GSP truncated block header");
                Read(stream, scratch, 8);
                uint id = BitConverter.ToUInt32(scratch, 0);
                int n = BitConverter.ToInt32(scratch, 4);
                bool compact = h.V2 && n < 0;
                if (compact) n &= int.MaxValue;
                if (n < 0 || n > left || ((compact || snapshot) && n == 0))
                    throw new InvalidDataException("GSP invalid point count in block " + id);
                int size = n * (compact ? CenterBytes + CompactBytes : PointBytes);
                remaining -= 8 + size;
                if (remaining < 0) throw new InvalidDataException("GSP block exceeds payload");
                left -= n;
                var b = changes[k] = new Block { Id = id, Count = n, Revision = h.Revision, ConstantColor = compact };
                if (n == 0) continue;
                b.Data = new byte[size];
                budget?.Allocated(b.Data.Length);
                Read(stream, b.Data, b.Data.Length);
                Validate(b);
            }
            if (left != 0 || remaining != 0) throw new InvalidDataException("GSP trailing payload");
            Array.Sort(changes, (a, b) => a.Id.CompareTo(b.Id));
            for (int i = 1; i < changes.Length; i++)
                if (changes[i].Id == changes[i - 1].Id) throw new InvalidDataException("GSP duplicate block ID");
            CheckStop();
            var map = new Map { Header = h, Pose = pose, Blocks = changes, Count = h.ChangedPoints,
                                KnownFrame = lastFrame, KnownUs = lastUs };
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
                else if (b.Count == 0) throw new InvalidDataException("GSP missing deletion target");
                else size++;
            }
            CheckLimit(points);
            if (points < 1 || size < 1 || size > MaxBlocks)
                throw new InvalidDataException("GSP empty or oversized map");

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
                if (b.ConstantColor)
                    ExpandColor(b, frame.Packed, start);
                else
                    Copy(b.Data, geo, frame.Packed, start * PackedBytes, b.Count * PackedBytes);
                start += b.Count;
            }
            frame.Session = map.Header.Session;
            frame.Revision = map.Header.Revision;
            frame.Tag = map.Header.Tag;
            frame.SourceFrame = map.Header.SourceFrame;
            frame.SourceUs = map.Header.SourceUs;
            frame.BlockCount = blocks;
            frame.Count = n;
            frame.ReadyMs = NowMs;
            return frame;
        }

        // Expand only a frame requested for presentation. Reused GPU staging
        // arrays may contain arbitrary nonzero SH data from a previous map.
        void ExpandColor(Block block, byte[] packed, int start)
        {
            var src = MemoryMarshal.Cast<byte, ushort>(block.Data.AsSpan(block.Count * CenterBytes));
            var dst = MemoryMarshal.Cast<byte, ushort>(packed.AsSpan(start * PackedBytes, block.Count * PackedBytes));
            dst.Clear();
            for (int i = 0, j = 0; i < src.Length; i += 10, j += 36)
            {
                if ((i & 8191) == 0) CheckStop();
                for (int k = 0; k < 9; k++) dst[j+k] = src[i+k];
                dst[j+34] = src[i+9];
            }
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

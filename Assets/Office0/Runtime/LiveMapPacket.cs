#if UNITY_EDITOR_WIN
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RoomXR
{
    // One headerless LiveRGBD::publish snapshot. Coordinates remain in the SLAM frame.
    internal sealed class LiveMapPacket
    {
        const int Stride = 72; // SH2, 18 uints per splat in OfficeGaussian.shader
        const int CapacityStep = 16384;
        int validCount;
        public int Count => validCount; // valid prefix, independent of capacity
        public readonly float[] Centers;
        public readonly byte[] Packed;
        public readonly float[] Min = new float[3], Max = new float[3];

        LiveMapPacket(int capacity)
        {
            Centers = new float[capacity * 4];
            Packed = new byte[capacity * Stride];
        }

        static int GeoBytes(int count) => ((count + 1023) / 1024) * 1024 * 16;

        public static int ByteCount(int count)
        {
            if (count < 1 || count > 3000000)
                throw new ArgumentOutOfRangeException(nameof(count), "Expected 1..3000000 LIVE_MAP points.");
            return GeoBytes(count) + ((count + 255) / 256) * 256 * Stride;
        }

        // Strict API: exact input and output lengths, no shared ownership.
        public static LiveMapPacket Decode(byte[] payload, int count)
        {
            Validate(payload, payload?.Length ?? 0, count);
            return new LiveMapPacket(count).Read(payload, count);
        }

        // Pass null or an exclusively owned back buffer, never a displayed packet.
        // Always retain the return value. Only Count * 4 floats and Count * 72 bytes
        // are valid. A failed conversion invalidates the scratch prefix (Count = 0).
        public static LiveMapPacket DecodeBuffered(byte[] payload, int length, int count, LiveMapPacket scratch)
        {
            Validate(payload, length, count);
            scratch = Reserve(count, scratch);
            if (payload == scratch.Packed) throw new ArgumentException("LIVE_MAP input aliases output.", nameof(payload));
            return scratch.Read(payload, count);
        }

        static int Capacity(int count) => ((count + CapacityStep - 1) / CapacityStep) * CapacityStep;
        internal static long Allocation(int count, LiveMapPacket scratch) =>
            scratch != null && scratch.Centers.Length >= count * 4 ? 0 : Capacity(count) * (16L + Stride);

        static LiveMapPacket Reserve(int count, LiveMapPacket scratch)
        {
            if (Allocation(count, scratch) > 0) return new LiveMapPacket(Capacity(count));
            return scratch;
        }

        internal const int TransferBytes = 65536;
        internal static void ReadAll(Stream stream, byte[] dest, int bytes)
        {
            for (int offset = 0; offset < bytes;)
            {
                int n = stream.Read(dest, offset, bytes - offset);
                if (n <= 0) throw new EndOfStreamException("建图管道中断，未收到完整响应");
                offset += n;
            }
        }

        // The wire has independent 1024/256 alignment tails. Stream xyz through
        // a small slab and read SH/covariance straight into the exclusive back packet.
        // A partial read or a failed normalization never publishes Count.
        internal static LiveMapPacket Receive(Stream stream, int bytes, int count, byte[] slab, LiveMapPacket scratch)
        {
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Little endian CPU required.");
            if (bytes != ByteCount(count) || slab.Length < TransferBytes)
                throw new InvalidDataException("Incorrect LIVE_MAP payload or slab length.");
            var packet = Reserve(count, scratch);
            packet.validCount = 0;
            int geo = GeoBytes(count), used = count * 16;
            for (int offset = 0; offset < geo; offset += TransferBytes)
            {
                ReadAll(stream, slab, Math.Min(TransferBytes, geo - offset));
                Buffer.BlockCopy(slab, 0, packet.Centers, offset, Math.Min(TransferBytes, used - offset));
            }
            ReadAll(stream, packet.Packed, count * Stride);
            ReadAll(stream, slab, bytes - geo - count * Stride);
            return packet;
        }

        static void Validate(byte[] payload, int length, int count)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            if (length != ByteCount(count) || length > payload.Length)
                throw new InvalidDataException("Incorrect LIVE_MAP byte length.");
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Little endian CPU required.");
        }

        LiveMapPacket Read(byte[] payload, int count)
        {
            validCount = 0;
            // Skip both alignment tails. Alpha is already sigmoid(opacity). All 9 RGB
            // triples are already coefficient-major, unlike f_rest_* in the saved PLY.
            Buffer.BlockCopy(payload, 0, Centers, 0, count * 16);
            Buffer.BlockCopy(payload, GeoBytes(count), Packed, 0, count * Stride);
            return Normalize(count);
        }

        internal LiveMapPacket Normalize(int count)
        {
            validCount = 0;
            var c = Centers;
            var h = MemoryMarshal.Cast<byte, ushort>(Packed.AsSpan(0, count * Stride));
            for (int k = 0; k < 3; k++) Min[k] = Max[k] = c[k];
            for (int i = 0, a = 0; i < count; i++, a += Stride / 2)
            {
                for (int k = 0; k < 3; k++)
                {
                    float v = c[4 * i + k];
                    if (!float.IsFinite(v)) throw new InvalidDataException("Non-finite LIVE_MAP center.");
                    if (v < Min[k]) Min[k] = v;
                    if (v > Max[k]) Max[k] = v;
                }
                float alpha = c[4 * i + 3];
                if (!(alpha >= 0 && alpha <= 1)) throw new InvalidDataException("Invalid LIVE_MAP alpha.");

                for (int j = a + 6; j < a + 33; j++)
                    if ((h[j] & 0x7c00) == 0x7c00) throw new InvalidDataException("Non-finite LIVE_MAP SH.");

                float xx = Unpack(h[a]), xy = Unpack(h[a + 1]), xz = Unpack(h[a + 2]);
                float yy = Unpack(h[a + 3]), yz = Unpack(h[a + 4]), zz = Unpack(h[a + 5]);
                // The producer multiplies linear scales by 100 before forming B * B^T.
                // Keep that factor in numerator and denominator, removing it from the
                // shader's linear scale only. Match GaussianPly's 1e-20 variance floor.
                float norm = Math.Max(1e-16f, Math.Max(xx, Math.Max(yy, zz)));
                if (xx < 0 || yy < 0 || zz < 0 ||
                    Math.Abs(xy) > norm || Math.Abs(xz) > norm || Math.Abs(yz) > norm)
                    throw new InvalidDataException("Invalid LIVE_MAP covariance.");

                h[a]     = Pack(xx / norm);
                h[a + 1] = Pack(xy / norm);
                h[a + 2] = Pack(xz / norm);
                h[a + 3] = Pack(yy / norm);
                h[a + 4] = Pack(yz / norm);
                h[a + 5] = Pack(zz / norm);
                h[a + 33] = 0;
                h[a + 34] = Pack((float)(Math.Sqrt(norm) * .01));
                h[a + 35] = 0;
            }
            validCount = count;
            return this;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static float Unpack(ushort half)
        {
            int bits = half & 0x7fff;
            if (bits >= 0x7c00) throw new InvalidDataException("Non-finite LIVE_MAP covariance.");
            if (bits < 0x400)
            {
                float small = bits * (1f / 16777216);
                return (half & 0x8000) == 0 ? small : -small;
            }
            // Shift the 10-bit fraction to 23 bits and adjust exponent bias from 15 to 127.
            return BitConverter.Int32BitsToSingle(((half & 0x8000) << 16) | ((bits << 13) + 0x38000000));
        }

        // Finite |v| <= sqrt(65504)/100 or 1. Round to nearest, ties to even.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ushort Pack(float v)
        {
            int raw = BitConverter.SingleToInt32Bits(v);
            int sign = (raw >> 16) & 0x8000;
            int bits = raw & 0x7fffffff;
            // Float spacing at 0.5 is 2^-24, exactly one binary16 subnormal step.
            if (bits < 0x38800000)
                return (ushort)(sign | (BitConverter.SingleToInt32Bits(.5f + Math.Abs(v)) - 0x3f000000));
            int rounded = bits + 0xfff + ((bits >> 13) & 1);
            return (ushort)(sign | ((rounded - 0x38000000) >> 13));
        }
    }
}
#endif

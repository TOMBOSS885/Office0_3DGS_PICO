using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using RoomXR;

static class LiveMapPacketChecks
{
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    static void Reject<T>(Action action, string reason) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Accepted " + reason);
    }

    // Test builders use byte offsets and known binary16 patterns, independent of the decoder.
    static int Geo(int n) => ((n + 1023) & ~1023) * 16;
    static int Size(int n) => Geo(n) + ((n + 255) & ~255) * 72;
    static void Put(byte[] bytes, int pos, int half)
    {
        bytes[pos] = (byte)half;
        bytes[pos + 1] = (byte)(half >> 8);
    }

    static int Lane(LiveMapPacket map, int point, int lane) =>
        BitConverter.ToUInt16(map.Packed, point * 72 + lane * 2);

    // Independent scalar reference, including subnormals.
    static double Half(int bits)
    {
        int e = (bits >> 10) & 31, fraction = bits & 1023;
        Check(e != 31, "Non-finite packed value");
        double value = e == 0 ? fraction / 16777216.0 : (1024 + fraction) * Math.Pow(2, e - 25);
        return (bits & 32768) == 0 ? value : -value;
    }

    static readonly int[] Cov = { 0x52a0, 0xce80, 0xc400, 0x5180, 0x4d80, 0x4f40 }; // 53,-26,-4,44,22,29
    static int ShBits(int k) => 0x3000 + k * 32 + ((k & 1) << 15);

    static byte[] Sample(int n, int spare = 0)
    {
        var b = new byte[Size(n) + spare];
        var xyza = new float[4 * n];
        for (int i = 0; i < n; i++)
        {
            xyza[4*i] = i - 2;
            xyza[4*i+1] = 4 - i;
            xyza[4*i+2] = 3;
            xyza[4*i+3] = i % 2 == 0 ? .25f : .75f;
        }
        Buffer.BlockCopy(xyza, 0, b, 0, n * 16);
        int start = Geo(n);
        for (int i = n * 16; i < start; i++) b[i] = 255; // poison unused geo
        for (int k = 0; k < 6; k++) Put(b, start + 2*k, Cov[k]);
        for (int k = 0; k < 27; k++) Put(b, start + 12 + 2*k, ShBits(k));
        for (int j = 66; j < 72; j++) b[start + j] = 255; // reserved, not SH or scale
        for (int i = 1; i < n; i++) Buffer.BlockCopy(b, start, b, start + i * 72, 72);
        for (int i = start + n * 72; i < b.Length; i++) b[i] = 255;
        return b;
    }

    static void Layout()
    {
        int[] counts = { 1, 256, 257, 1024, 1025, 3000000 };
        int[] sizes = { 34816, 34816, 53248, 90112, 124928, 264009728 };
        for (int j = 0; j < counts.Length; j++)
            Check(LiveMapPacket.ByteCount(counts[j]) == sizes[j], "Alignment or upper bound");
        foreach (int n in new[] { 1, 256, 257, 1024, 1025 })
        {
            var b = Sample(n);
            int last = n - 1;
            Put(b, Geo(n) + last * 72 + 64, 0x8001);
            var map = LiveMapPacket.Decode(b, n);
            Check(map.Count == n && map.Centers.Length == n*4 && map.Packed.Length == n*72, "Exact lengths");
            Check(map.Min.Length == 3 && map.Max.Length == 3 &&
                  map.Min[0] == -2 && map.Max[0] == last-2 && map.Min[1] == 4-last &&
                  map.Max[1] == 4 && map.Min[2] == 3 && map.Max[2] == 3, "Bounds or padding");
            for (int i = 0; i < n; i++)
            {
                for (int k = 0; k < 4; k++)
                    Check(map.Centers[4*i+k] == BitConverter.ToSingle(b, 16*i+4*k), "xyza changed");
                for (int k = 0; k < 27; k++)
                    Check(Lane(map,i,k+6) == (i == last && k == 26 ? 0x8001 : ShBits(k)), "SH order or bits");
                for (int k = 0; k < 6; k++)
                    Check(Math.Abs(Half(Lane(map,i,k)) - Half(Cov[k])/53) < .00025, "Normalized covariance");
                Check(Lane(map,i,33) == 0 && Lane(map,i,35) == 0 &&
                      Math.Abs(Half(Lane(map,i,34)) - Math.Sqrt(53)/100) < .000031, "Scale or tail");
            }
            Check(BitConverter.ToUInt16(b,Geo(n)) == Cov[0] && b[Geo(n)+68] == 255, "Input mutated");
            Array.Clear(b, 0, b.Length);
            Check(map.Centers[3] == .25f && Lane(map,0,6) == ShBits(0), "Output aliases input");
        }
        Console.WriteLine("PASS separate geo/attr alignments, active alpha, bounds, 27 SH lanes, covariance, scale, padding");
    }

    static void HalfEdges()
    {
        var b = new byte[Size(4)];
        int a = Geo(4);
        Put(b, a, 1);             // minimum positive binary16 variance
        Put(b, a+72, 0x7bff);     // maximum finite variance
        Put(b, a+72+6, 0x3c00);
        Put(b, a+144, 0x4000);    // divide subnormals by two, test both midpoint directions
        Put(b, a+144+6, 1);
        Put(b, a+144+10, 3);
        BitConverter.GetBytes(1f).CopyTo(b, 12);
        var map = LiveMapPacket.Decode(b, 4);
        Check(map.Centers[3] == 1 && map.Centers[7] == 0, "Alpha endpoints");
        Check(Lane(map,0,0) == 0x3c00 && Lane(map,0,34) == 41, "Subnormal input and unit");
        Check(Lane(map,1,0) == 0x3c00 && Lane(map,1,3) == 256 &&
              Math.Abs(Half(Lane(map,1,34)) - Math.Sqrt(65504)/100) < .001, "Largest variance");
        Check(Lane(map,2,3) == 0 && Lane(map,2,5) == 2, "Half tie rounding");
        Check(Lane(map,3,0) == 0 && Lane(map,3,34) == 0, "Zero covariance");
        // With max diagonal 1, every binary16 entry in [-1,1] must round-trip exactly.
        const int n = 0x3c00 + 1;
        var all = new byte[Size(n)];
        for (int k = 0; k < n; k++)
        {
            int row = Geo(n) + k*72;
            Put(all, row, 0x3c00);
            Put(all, row+2, k | 0x8000);
            Put(all, row+6, k);
        }
        map = LiveMapPacket.Decode(all, n);
        for (int k = 0; k < n; k++)
            Check(Lane(map,k,1) == (k | 0x8000) && Lane(map,k,3) == k, "Binary16 round trip");
        Console.WriteLine("PASS all binary16 patterns in [-1,1], extremes, subnormal ties and alpha endpoints");
    }

    static void Errors()
    {
        foreach (int bad in new[] { int.MinValue, -1, 0, 3000001, int.MaxValue })
            Reject<ArgumentOutOfRangeException>(() => LiveMapPacket.ByteCount(bad), "bad count");
        Reject<ArgumentNullException>(() => LiveMapPacket.Decode(null, 1), "null");
        Reject<InvalidDataException>(() => LiveMapPacket.Decode(new byte[Size(1)-1], 1), "truncated tail");
        Reject<InvalidDataException>(() => LiveMapPacket.Decode(Sample(1,1), 1), "trailing byte");
        Reject<ArgumentOutOfRangeException>(() => LiveMapPacket.Decode(Array.Empty<byte>(), 0), "empty map");

        var b = Sample(2);
        foreach (var value in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            for (int j = 0; j < 4; j++)
            {
                b = Sample(2);
                BitConverter.GetBytes(value).CopyTo(b, 16 + 4*j);
                Reject<InvalidDataException>(() => LiveMapPacket.Decode(b, 2), "non-finite xyza");
            }
        foreach (float bad in new[] { -0.01f, 1.01f })
        {
            BitConverter.GetBytes(bad).CopyTo(b, 28);
            Reject<InvalidDataException>(() => LiveMapPacket.Decode(b, 2), "alpha outside [0,1]");
        }
        foreach (int bad in new[] { 0x7c00, 0xfc00, 0x7e01 })
            for (int j = 0; j < 33; j++)
            {
                b = Sample(2);
                Put(b, Geo(2)+72+2*j, bad);
                Reject<InvalidDataException>(() => LiveMapPacket.Decode(b, 2), "non-finite attr");
            }
        b = Sample(2);
        Put(b, Geo(2), 0xbc00);
        Reject<InvalidDataException>(() => LiveMapPacket.Decode(b, 2), "negative diagonal");
        Put(b, Geo(2), Cov[0]);
        Put(b, Geo(2)+2, 0x7bff);
        Reject<InvalidDataException>(() => LiveMapPacket.Decode(b, 2), "excessive cross covariance");
        Console.WriteLine("PASS invalid counts and lengths, NaN/Inf in xyza and every active half lane, alpha and covariance range");
    }

    static void Buffering()
    {
        const int cap = 16384;
        var small = Sample(2, 99);
        var large = Sample(cap+1);
        var back = LiveMapPacket.DecodeBuffered(small, Size(2), 2, null);
        Check(back.Count == 2 && back.Packed.Length == cap*72 && back.Centers.Length == cap*4, "Capacity step");
        var same = LiveMapPacket.DecodeBuffered(Sample(cap), Size(cap), cap, back);
        Check(same == back && back.Count == cap && back.Max[0] == cap-3, "Reuse to capacity");
        var grown = LiveMapPacket.DecodeBuffered(large, large.Length, cap+1, back);
        Check(grown != back && grown.Count == cap+1 && grown.Packed.Length == 2*cap*72 &&
              grown.Centers.Length == 2*cap*4 && back.Count == cap, "Growth and ownership");

        foreach (int bad in new[] { -1, Size(2)-1, Size(2)+1, small.Length, int.MaxValue })
            Reject<InvalidDataException>(() => LiveMapPacket.DecodeBuffered(small, bad, 2, back), "invalid used length");
        Reject<InvalidDataException>(() => LiveMapPacket.DecodeBuffered(small, Size(257), 257, back), "short backing array");
        Reject<ArgumentOutOfRangeException>(() => LiveMapPacket.DecodeBuffered(small, Size(2), 0, back), "invalid buffered count");
        Reject<ArgumentNullException>(() => LiveMapPacket.DecodeBuffered(null, Size(2), 2, back), "null buffered input");
        Reject<ArgumentException>(() => LiveMapPacket.DecodeBuffered(back.Packed, Size(2), 2, back), "aliased buffer");
        Check(back.Count == cap && back.Max[0] == cap-3, "Length validation mutated scratch");
        Check(LiveMapPacket.DecodeBuffered(small, Size(2), 2, back) == back && back.Count == 2 &&
              back.Max[0] == -1 && back.Min[1] == 3 && back.Centers[7] == .75f, "Stale bounds after shrink");

        Put(small, Geo(2)+72+64, 0x7c00);
        Reject<InvalidDataException>(() => LiveMapPacket.DecodeBuffered(small, Size(2), 2, back), "invalid buffered SH");
        Check(back.Count == 0 && grown.Count == cap+1, "Poisoned scratch or changed front");
        Put(small, Geo(2)+72+64, ShBits(26));
        Check(LiveMapPacket.DecodeBuffered(small, Size(2), 2, back) == back && back.Count == 2 &&
              Lane(back,1,32) == ShBits(26), "Recovery after malformed packet");
        Console.WriteLine("PASS oversized input, 16384-point growth, shrink, length and capacity checks, isolated recovery");
    }

    sealed class Pieces : MemoryStream
    {
        public Pieces(byte[] bytes) : base(bytes, false) {}
        public override int Read(byte[] data,int offset,int count) => base.Read(data,offset,Math.Min(997,count));
    }

    static void Wire(byte[] bytes,int count)
    {
        var old=LiveMapPacket.Decode(bytes,count);
        var slab=new byte[LiveMapPacket.TransferBytes];
        using var stream=new Pieces(bytes);
        var packet=LiveMapPacket.Receive(stream,bytes.Length,count,slab,null);
        Check(packet.Count==0 && stream.Position==bytes.Length,"partially published or unread tail");
        packet.Normalize(count);
        Check(packet.Count==old.Count && old.Packed.AsSpan().SequenceEqual(packet.Packed.AsSpan(0,count*72)) &&
              old.Centers.AsSpan().SequenceEqual(packet.Centers.AsSpan(0,count*4)) &&
              old.Min.AsSpan().SequenceEqual(packet.Min) && old.Max.AsSpan().SequenceEqual(packet.Max),
              "wire differs from contiguous packet");
        Check(LiveMapPacket.Allocation(count,packet)==0,"reallocated warm packet");
        using var cut=new MemoryStream(bytes,0,bytes.Length-1,false);
        Reject<EndOfStreamException>(()=>LiveMapPacket.Receive(cut,bytes.Length,count,slab,packet),"missing last padding byte");
        Check(packet.Count==0,"partial packet published");
    }

    static void WireChecks()
    {
        foreach(int n in new[]{1,255,256,257,1023,1024,1025,4095,4096,4097,16385})
            Wire(Sample(n),n);
        Console.WriteLine("PASS 997-byte short reads, both padding tails, old/new bytes, interrupted transfer");
        const int nPoints=65536, repeats=18;
        var bytes=Sample(nPoints);
        var slab=new byte[LiveMapPacket.TransferBytes];
        var oldBuffer=new byte[((bytes.Length+2097151)/2097152)*2097152];
        using var wire=new MemoryStream(bytes,false);
        var p=LiveMapPacket.DecodeBuffered(bytes,bytes.Length,nPoints,null);
        var old=new double[repeats];var current=new double[repeats];
        void Run(bool direct,int i){
            wire.Position=0;
            long start=Stopwatch.GetTimestamp();
            if(direct)LiveMapPacket.Receive(wire,bytes.Length,nPoints,slab,p).Normalize(nPoints);
            else{
                LiveMapPacket.ReadAll(wire,oldBuffer,bytes.Length);
                LiveMapPacket.DecodeBuffered(oldBuffer,bytes.Length,nPoints,p);
            }
            (direct?current:old)[i]=(Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency;
        }
        Run(false,0);Run(true,0);
        long baseline=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<repeats;i++){Run((i&1)==0,i);Run((i&1)!=0,i);}
        long allocated=GC.GetAllocatedBytesForCurrentThread()-baseline;
        Array.Sort(old);Array.Sort(current);
        Check(allocated==0,"warmed transfer allocated");
        Console.WriteLine($"PASS MemoryStream points={nPoints} repeats={repeats} p50_ms={old[8]:F3}->{current[8]:F3} staging_bytes={oldBuffer.Length}->{slab.Length} allocated_bytes={allocated}");
    }

    static void Benchmark()
    {
        const int n = 65536, repeats = 20;
        var full = Sample(n);
        var shorter = Sample(n-1500, Size(n)-Size(n-1500));
        var buffers = new LiveMapPacket[2];
        for (int i = 0; i < 2; i++)
            buffers[i] = LiveMapPacket.DecodeBuffered(full, full.Length, n, null);
        long t0 = Stopwatch.GetTimestamp();
        long start = GC.GetAllocatedBytesForCurrentThread();
        var exact = LiveMapPacket.Decode(full, n);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        double ms = (Stopwatch.GetTimestamp()-t0)*1000.0/Stopwatch.Frequency;
        Check(allocated >= 88L*n && allocated < 88L*n+1024, "Unexpected allocations in strict decode");
        Check(exact.Count == n, "Strict count");
        Console.WriteLine($"PASS strict points={n} ms={ms:F3} allocated_bytes={allocated}");

        int smallSize = Size(n-1500);
        t0 = Stopwatch.GetTimestamp();
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < repeats; i++)
        {
            bool small = (i & 2) != 0;
            int count = small ? n-1500 : n;
            var res = LiveMapPacket.DecodeBuffered(small ? shorter : full, small ? smallSize : full.Length,
                                                   count, buffers[i & 1]);
            Check(res == buffers[i & 1] && res.Count == count && res.Max[0] == count-3, "Rotating buffers");
        }
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        ms = (Stopwatch.GetTimestamp()-t0)*1000.0/Stopwatch.Frequency;
        Check(allocated == 0, "Warm buffered decode allocated");
        Console.WriteLine($"PASS buffered points={n-1500}..{n} frames={repeats} mean_ms={ms/repeats:F3} allocated_bytes={allocated}");
    }

    struct Error
    {
        public long N;
        public double Max;
        double sum, squares, referenceSquares;

        public void Add(double value, double reference)
        {
            double diff = Math.Abs(value - reference);
            Check(double.IsFinite(diff), "Non-finite comparison");
            N++;
            Max = Math.Max(Max, diff);
            sum += diff;
            squares += diff * diff;
            referenceSquares += reference * reference;
        }

        public void Print(string label)
        {
            string relative = referenceSquares == 0 ? "n/a" : Math.Sqrt(squares/referenceSquares).ToString("G7");
            Console.WriteLine($"{label} scalars={N} mae={sum/N:G7} rmse={Math.Sqrt(squares/N):G7} max_abs={Max:G7} relative_l2={relative}");
        }
    }

    sealed class Comparison
    {
        public Error Center, Alpha, Covariance, SH;
        public int DifferentCenters;

        public void Print(int n)
        {
            Console.WriteLine($"PAIR by_vertex points={n} different_centers={DifferentCenters}");
            if (DifferentCenters != 0) Console.WriteLine("WARNING check snapshot identity and vertex order before interpreting errors.");
            Center.Print("center_xyz");
            Alpha.Print("alpha");
            Covariance.Print("covariance_upper6");
            SH.Print("sh_rgb27");
        }
    }

    // GPS-SLAM RawGaussianParams::savePly, binary little-endian SH2, all float32.
    // Map by name so an optional normals triplet never shifts the reference columns.
    static List<string> Header(Stream f, int n)
    {
        var fields = new List<string>();
        var line = new StringBuilder();
        bool magic = false, binary = false, vertex = false;
        for (int j = 0; j < 65536; j++)
        {
            int b = f.ReadByte();
            if (b < 0) throw new EndOfStreamException("Truncated PLY header");
            if (b != 10) { if (b != 13) line.Append((char)b); continue; }
            string s = line.ToString().Trim();
            line.Clear();
            if (!magic) { Check(s == "ply", "Expected PLY header"); magic = true; continue; }
            if (s == "end_header")
            {
                Check(binary && vertex && (fields.Count == 38 || fields.Count == 41), "Expected GPS-SLAM SH2 PLY");
                Check(f.Length - f.Position == (long)n * fields.Count * 4, "PLY data length mismatch");
                return fields;
            }
            if (s.Length == 0 || s.StartsWith("comment ") || s.StartsWith("obj_info ")) continue;
            if (s == "format binary_little_endian 1.0" && !binary) { binary = true; continue; }
            var tokens = s.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens[0] == "element")
            {
                Check(binary && !vertex && tokens.Length == 3 && tokens[1] == "vertex" &&
                      int.TryParse(tokens[2], out int count) && count == n, "Expected matching PLY vertex count");
                vertex = true;
                continue;
            }
            Check(vertex && tokens.Length == 3 && tokens[0] == "property" &&
                  (tokens[1] == "float" || tokens[1] == "float32") && fields.Count < 41 &&
                  !fields.Contains(tokens[2]), "Invalid PLY property");
            fields.Add(tokens[2]);
        }
        throw new InvalidDataException("Oversized PLY header");
    }

    static void ReadFully(Stream stream, byte[] bytes)
    {
        for (int i = 0; i < bytes.Length;)
        {
            int got = stream.Read(bytes, i, bytes.Length-i);
            if (got == 0) throw new EndOfStreamException("Truncated input");
            i += got;
        }
    }

    // Recover the same six unique entries the shader uses, in source units squared.
    // Reference is R(q) diag(exp(2*logScale)) R(q)^T computed in double precision.
    static Comparison Compare(LiveMapPacket map, Stream ply)
    {
        var fields = Header(ply, map.Count);
        int Field(string name)
        {
            int j = fields.IndexOf(name);
            if (j < 0) throw new InvalidDataException("Missing PLY property " + name);
            return j;
        }
        int ix = Field("x"), iy = Field("y"), iz = Field("z"), opacity = Field("opacity");
        int iw = Field("rot_0"), iqx = Field("rot_1"), iqy = Field("rot_2"), iqz = Field("rot_3");
        int[] scale = { Field("scale_0"), Field("scale_1"), Field("scale_2") };
        var sh = new int[27];
        for (int c = 0; c < 3; c++)
        {
            sh[c] = Field("f_dc_" + c);
            for (int k = 0; k < 8; k++) sh[3 + k*3 + c] = Field("f_rest_" + (c*8 + k));
        }
        var stats = new Comparison();
        var bytes = new byte[fields.Count*4];
        var v = new float[fields.Count];
        var r = new double[9];
        var variance = new double[3];
        for (int i = 0; i < map.Count; i++)
        {
            ReadFully(ply, bytes);
            Buffer.BlockCopy(bytes, 0, v, 0, bytes.Length);
            for (int k = 0; k < v.Length; k++) Check(float.IsFinite(v[k]), "Non-finite PLY field");
            if (map.Centers[4*i] != v[ix] || map.Centers[4*i+1] != v[iy] || map.Centers[4*i+2] != v[iz])
                stats.DifferentCenters++;
            stats.Center.Add(map.Centers[4*i], v[ix]);
            stats.Center.Add(map.Centers[4*i+1], v[iy]);
            stats.Center.Add(map.Centers[4*i+2], v[iz]);
            stats.Alpha.Add(map.Centers[4*i+3], 1.0/(1 + Math.Exp(-v[opacity])));
            for (int k = 0; k < sh.Length; k++) stats.SH.Add(Half(Lane(map,i,k+6)), v[sh[k]]);

            double w = v[iw], x = v[iqx], y = v[iqy], z = v[iqz];
            double norm2 = w*w + x*x + y*y + z*z;
            Check(norm2 >= 1e-12, "Degenerate PLY rotation");
            double s = 2/norm2;
            r[0] = 1-s*(y*y+z*z); r[1] = s*(x*y-w*z);   r[2] = s*(x*z+w*y);
            r[3] = s*(x*y+w*z);   r[4] = 1-s*(x*x+z*z); r[5] = s*(y*z-w*x);
            r[6] = s*(x*z-w*y);   r[7] = s*(y*z+w*x);   r[8] = 1-s*(x*x+y*y);
            for (int k = 0; k < 3; k++)
            {
                variance[k] = Math.Exp(2.0*v[scale[k]]);
                Check(variance[k] <= float.MaxValue, "Invalid PLY scale");
            }
            double unit = Half(Lane(map,i,34));
            int lane = 0;
            for (int a = 0; a < 3; a++)
                for (int b = a; b < 3; b++)
                {
                    double reference = 0;
                    for (int k = 0; k < 3; k++) reference += r[3*a+k]*variance[k]*r[3*b+k];
                    stats.Covariance.Add(Half(Lane(map,i,lane++))*unit*unit, reference);
                }
        }
        return stats;
    }

    static void CheckPair()
    {
        const int n = 2;
        var b = Sample(n);
        // q=(1,2,2,0), standard deviations (9,18,27) cm, upper triangle in cm^2
        // = [401,-104,-128,212,236,521]. The PLY holds log scales in metres.
        int[] bits = { 0x5e44, 0xd680, 0xd800, 0x5aa0, 0x5b60, 0x6012 };
        using var ply = new MemoryStream();
        using var writer = new BinaryWriter(ply, Encoding.ASCII, true);
        var names = new List<string> { "x","y","z","nx","ny","nz","f_dc_0","f_dc_1","f_dc_2" };
        for (int j = 0; j < 24; j++) names.Add("f_rest_" + j);
        names.AddRange(new[] { "opacity","scale_0","scale_1","scale_2","rot_0","rot_1","rot_2","rot_3" });
        var header = new StringBuilder("ply\nformat binary_little_endian 1.0\nelement vertex 2\n");
        foreach (var name in names) header.Append("property float ").Append(name).Append('\n');
        writer.Write(Encoding.ASCII.GetBytes(header.Append("end_header\n").ToString()));
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < 6; j++) Put(b, Geo(n)+i*72+j*2, bits[j]);
            writer.Write(i-2f); writer.Write(4f-i); writer.Write(3f);
            for (int j = 0; j < 3; j++) writer.Write(0f);
            for (int j = 0; j < 3; j++) writer.Write((float)Half(ShBits(j)));
            for (int j = 0; j < 24; j++) writer.Write((float)Half(ShBits(3 + j/8 + j%8*3)));
            writer.Write((float)(i == 0 ? -Math.Log(3) : Math.Log(3)));
            for (int j = 1; j <= 3; j++) writer.Write((float)Math.Log(.09*j));
            writer.Write(1f); writer.Write(2f); writer.Write(2f); writer.Write(0f);
        }
        writer.Flush();
        var map = LiveMapPacket.Decode(b,n);
        ply.Position = 0;
        var ok = Compare(map, ply);
        Check(ok.Center.N == 6 && ok.DifferentCenters == 0 && ok.Center.Max == 0 && ok.Alpha.N == 2 &&
              ok.Alpha.Max < 1e-7 && ok.SH.N == 54 && ok.SH.Max == 0 && ok.Covariance.N == 12 &&
              ok.Covariance.Max < .00007, "Synthetic PLY reference mismatch");

        map.Centers[0] += 1;
        map.Centers[3] = 0;
        Put(map.Packed, 68, 0);
        Put(map.Packed, 18, ShBits(4));
        ply.Position = 0;
        var changed = Compare(map, ply);
        Check(changed.DifferentCenters == 1 && changed.Center.Max == 1 && changed.Alpha.Max > .2 &&
              changed.Covariance.Max > .05 && changed.SH.Max > .1, "Missed perturbed pair");
        ply.Position = 0;
        Reject<InvalidDataException>(() => Compare(LiveMapPacket.Decode(b,1), ply), "different vertex count");
        ply.SetLength(ply.Length-1);
        ply.Position = 0;
        Reject<InvalidDataException>(() => Compare(map, ply), "truncated PLY");
        Console.WriteLine("PASS synthetic PLY, rotated anisotropic covariance, channel-major SH, perturbed and truncated pairs");
    }

    static void CheckFile(string path, int count, string ply)
    {
        int length = LiveMapPacket.ByteCount(count);
        byte[] bytes;
        using (var file = File.OpenRead(path))
        {
            Check(file.Length == length, "Expected exact raw geo+attr byte count, without a header");
            bytes = new byte[length];
            ReadFully(file, bytes);
        }
        var watch = Stopwatch.StartNew();
        var map = LiveMapPacket.Decode(bytes, count);
        watch.Stop();
        Wire(bytes,count);
        Console.WriteLine($"PASS raw packet points={count} bytes={length} decode_ms={watch.Elapsed.TotalMilliseconds:F3}");
        if (ply == null) return;
        using var reference = File.OpenRead(ply);
        Compare(map, reference).Print(count);
    }

    static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            Layout();
            HalfEdges();
            Errors();
            Buffering();
            CheckPair();
            WireChecks();
            Benchmark();
            if (args.Length != 0)
            {
                Check(args.Length == 2 || args.Length == 3, "Expected packet count [ply]");
                CheckFile(args[0], int.Parse(args[1]), args.Length == 3 ? args[2] : null);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL " + ex.Message);
            return 1;
        }
    }
}

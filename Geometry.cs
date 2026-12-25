using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Ef2Viewer;

readonly struct BinaryAsset
{
    private readonly byte[] bytes;
    public BinaryAsset(byte[] bytes) => this.bytes = bytes;
    public int Length => bytes.Length;
    public ReadOnlySpan<byte> At(int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > bytes.Length - length)
            throw new InvalidDataException("Asset data ends before the requested field.");
        return bytes.AsSpan(offset, length);
    }
    public int I32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(At(offset, 4));
    public int I16(int offset) => BinaryPrimitives.ReadInt16LittleEndian(At(offset, 2));
    public int U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(At(offset, 2));
    public int Big16(int offset) => BinaryPrimitives.ReadUInt16BigEndian(At(offset, 2));
    public int Big32(int offset) => BinaryPrimitives.ReadInt32BigEndian(At(offset, 4));
    public float F32(int offset) => BitConverter.Int32BitsToSingle(I32(offset));
    public Vector3 Vec(int offset) => new(F32(offset), F32(offset + 4), F32(offset + 8));
    public Vector2 UV(int offset) => new(F32(offset), F32(offset + 4));
    public string Str(int offset, int width)
    {
        var text = At(offset, width);
        int nul = text.IndexOf((byte)0);
        return Encoding.Latin1.GetString(nul < 0 ? text : text[..nul]);
    }
    public void Check(string magic, int version)
    {
        if (Str(0, 4) != magic || I32(4) != version)
            throw new InvalidDataException($"Expected {magic.Trim()} version {version}.");
    }
    public int Count(int offset, int max)
    {
        int n = I32(offset);
        if (n < 0 || n > max) throw new InvalidDataException("Invalid asset element count.");
        return n;
    }
}

readonly record struct Pose(Vector3 Position, Quaternion Rotation)
{
    public static readonly Pose Identity = new(Vector3.Zero, Quaternion.Identity);
    public Vector3 Transform(Vector3 point) => Position + Vector3.Transform(point, Rotation);
    public Pose Then(Pose local) => new(Transform(local.Position), Rotation * local.Rotation);
    public static Pose Read(BinaryAsset data, int at)
    {
        // Ritual stores the inverse of the convention used by System.Numerics.
        var q = new Quaternion(-data.I16(at), -data.I16(at + 2), -data.I16(at + 4), data.I16(at + 6));
        var position = new Vector3(data.I16(at + 8), data.I16(at + 10), data.I16(at + 12)) / 64f;
        return new Pose(position, q.LengthSquared() > 0 ? Quaternion.Normalize(q) : Quaternion.Identity);
    }
    public static Pose Between(Pose a, Pose b, float fraction) =>
        new(Vector3.Lerp(a.Position, b.Position, fraction), Quaternion.Slerp(a.Rotation, b.Rotation, fraction));
}

sealed record Bone(string Name, int Parent, Pose Bind);
readonly record struct Weight(int Bone, float Amount, Vector3 Point);

sealed record Surface(string Name, Vector2[] UV, int[] Indices)
{
    public Weight[][]? Weights { get; init; }
    public Vector3[][]? Frames { get; init; }
    public int FirstVertex { get; init; }
}

sealed record Mesh(string Path, Surface[] Surfaces)
{
    public Bone[] Bones { get; init; } = Array.Empty<Bone>();
    public float[] FrameTimes { get; init; } = new float[] { 0 };
    public Dictionary<string, Pose[]> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public float Duration => FrameTimes[^1];

    public static Mesh Read(Paks paks, string path) => System.IO.Path.GetExtension(path) switch
    {
        ".skb" => ReadSkb(new BinaryAsset(paks.Read(path)), path),
        ".tan" => ReadTan(new BinaryAsset(paks.Read(path)), path),
        ".lwo" => ReadLwo(new BinaryAsset(paks.Read(path)), path),
        _ => throw new InvalidDataException($"Unsupported mesh: {path}")
    };

    private static Mesh ReadSkb(BinaryAsset b, string path)
    {
        b.Check("SKL ", 4);
        var bones = new Bone[b.Count(76, 1024)];
        int boneTable = b.I32(80), bind = b.I32(88);
        for (int i = 0; i < bones.Length; i++)
        {
            int item = boneTable + i * 72;
            int parent = b.I32(item);
            if (parent < -1 || parent >= i) throw new InvalidDataException("Invalid skeleton hierarchy.");
            bones[i] = new Bone(b.Str(item + 8, 64), parent, Pose.Read(b, bind + i * 16));
        }

        var surfaces = new Surface[b.Count(72, 1024)];
        int surface = b.I32(84), firstVertex = 0;
        for (int i = 0; i < surfaces.Length; i++)
        {
            int vertices = b.Count(surface + 72, 100000);
            var indices = ReadTriangles(b, surface + b.I32(surface + 80), b.Count(surface + 68, 100000), vertices);
            var uv = new Vector2[vertices];
            var weights = new Weight[vertices][];
            int offset = surface + b.I32(surface + 84);
            for (int v = 0; v < vertices; v++)
            {
                uv[v] = b.UV(offset + 12);
                var influences = new Weight[b.Count(offset + 20, 256)];
                offset += 24;
                for (int w = 0; w < influences.Length; w++, offset += 20)
                {
                    int bone = b.I32(offset);
                    if ((uint)bone >= bones.Length) throw new InvalidDataException("Invalid skin weight bone.");
                    influences[w] = new Weight(bone, b.F32(offset + 4), b.Vec(offset + 8));
                }
                weights[v] = influences;
            }
            surfaces[i] = new Surface(b.Str(surface + 4, 64), uv, indices) { Weights = weights, FirstVertex = firstVertex };
            firstVertex += vertices;
            surface += b.Count(surface + 92, b.Length);
        }
        return new Mesh(path, surfaces) { Bones = bones };
    }

    private static Mesh ReadTan(BinaryAsset b, string path)
    {
        b.Check("TAN ", 2);
        int frameCount = b.Count(72, 30000), frameTable = b.I32(100), surface = b.I32(104);
        var scale = new Vector3[frameCount];
        var offset = new Vector3[frameCount];
        var times = new float[frameCount + 1];
        for (int frame = 0; frame < frameCount; frame++)
        {
            int at = frameTable + frame * 68;
            scale[frame] = b.Vec(at + 24);
            offset[frame] = b.Vec(at + 36);
            float seconds = b.F32(at + 64);
            times[frame + 1] = times[frame] + (seconds is > 0 and < 10 ? seconds : 0.05f);
        }
        var surfaces = new Surface[b.Count(80, 1024)];
        for (int i = 0; i < surfaces.Length; i++)
        {
            int vertices = b.Count(surface + 72, 100000);
            int frames = b.Count(surface + 68, frameCount);
            var indices = ReadTriangles(b, surface + b.I32(surface + 84), b.Count(surface + 80, 100000), vertices);
            var uv = new Vector2[vertices];
            int uvTable = surface + b.I32(surface + 92);
            for (int v = 0; v < vertices; v++) uv[v] = b.UV(uvTable + v * 8);
            int at = surface + b.I32(surface + 96);
            b.At(at, checked(frames * vertices * 8));
            var positions = new Vector3[frames][];
            for (int frame = 0; frame < frames; frame++)
            {
                var points = new Vector3[vertices];
                for (int v = 0; v < vertices; v++, at += 8)
                    points[v] = new Vector3(b.U16(at), b.U16(at + 2), b.U16(at + 4)) * scale[frame] + offset[frame];
                positions[frame] = points;
            }
            surfaces[i] = new Surface(b.Str(surface + 4, 64), uv, indices) { Frames = positions };
            surface += b.Count(surface + 100, b.Length);
        }
        var mesh = new Mesh(path, surfaces) { FrameTimes = times };
        int tagCount = b.Count(76, 16);
        for (int i = 0; i < tagCount; i++)
        {
            int at = b.I32(108 + i * 4);
            string name = b.Str(at, 64);
            var poses = new Pose[frameCount];
            for (int f = 0; f < frameCount; f++)
            {
                int tag = at + 64 + f * 48;
                var x = b.Vec(tag + 12); var y = b.Vec(tag + 24); var z = b.Vec(tag + 36);
                var axes = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
                poses[f] = new Pose(b.Vec(tag), Quaternion.CreateFromRotationMatrix(axes));
            }
            mesh.Tags[name] = poses;
        }
        return mesh;
    }

    private static Mesh ReadLwo(BinaryAsset b, string path)
    {
        if (b.Str(0, 4) != "FORM" || b.Str(8, 4) != "LWOB") throw new InvalidDataException("Expected LWOB mesh.");
        var positions = Array.Empty<Vector3>();
        var triangles = new List<int>();
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        for (int chunk = 12; chunk < b.Length;)
        {
            int start = chunk + 8, size = b.Big32(chunk + 4);
            b.At(start, size);
            switch (b.Str(chunk, 4))
            {
                case "PNTS":
                    positions = new Vector3[size / 12];
                    for (int i = 0; i < positions.Length; i++)
                    {
                        int p = start + i * 12;
                        positions[i] = new Vector3(BitConverter.Int32BitsToSingle(b.Big32(p)),
                            BitConverter.Int32BitsToSingle(b.Big32(p + 8)), BitConverter.Int32BitsToSingle(b.Big32(p + 4)));
                    }
                    break;
                case "POLS":
                    for (int p = start; p < start + size;)
                    {
                        int count = b.Big16(p);
                        b.At(p, 4 + count * 2);
                        for (int i = 1; i + 1 < count; i++)
                        {
                            triangles.Add(b.Big16(p + 2));
                            triangles.Add(b.Big16(p + 4 + i * 2));
                            triangles.Add(b.Big16(p + 2 + i * 2));
                        }
                        p += 4 + count * 2;
                    }
                    break;
                case "SRFS": name = b.Str(start, size); break;
            }
            chunk = start + size + (size & 1);
        }
        if (triangles.Any(i => i >= positions.Length)) throw new InvalidDataException("Invalid LWOB vertex index.");
        var uv = positions.Select(p => new Vector2(p.X, p.Z)).ToArray();
        return new Mesh(path, new[] { new Surface(name, uv, triangles.ToArray()) { Frames = new[] { positions } } });
    }

    private static int[] ReadTriangles(BinaryAsset b, int offset, int count, int vertices)
    {
        var indices = new int[count * 3];
        for (int i = 0; i < indices.Length; i++)
        {
            int index = b.I32(offset + i * 4);
            if ((uint)index >= vertices) throw new InvalidDataException("Invalid triangle vertex index.");
            indices[i] = index;
        }
        return indices;
    }
}

sealed class SkeletalClip
{
    private readonly BinaryAsset data;
    private readonly int frameOffset;
    private readonly int stride;
    public Dictionary<string, int> Bones { get; }
    public int Frames { get; }
    public int DeclaredFrames { get; }
    public float Step { get; }
    public float Duration => Frames * Step;

    public SkeletalClip(byte[] bytes)
    {
        data = new BinaryAsset(bytes);
        var header = ReadHeader(data);
        DeclaredFrames = header.Frames;
        Bones = header.Bones;
        float step = data.F32(88);
        Step = step is > 0 and < 10 ? step : 0.05f;
        frameOffset = data.I32(108);
        stride = 40 + header.BoneCount * 16;
        data.At(frameOffset, stride);
        Frames = Math.Min(DeclaredFrames, (data.Length - frameOffset) / stride);
    }

    public static (int Frames, int BoneCount, Dictionary<string, int> Bones) ReadHeader(BinaryAsset data)
    {
        data.Check("SKAN", 4);
        int frames = data.Count(76, 30000), count = data.Count(80, 1024), table = data.I32(104);
        if (frames == 0) throw new InvalidDataException("Animation has no frames.");
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int b = 0; b < count; b++) names.TryAdd(data.Str(table + b * 36 + 4, 32), b);
        return (frames, count, names);
    }

    public Pose Sample(int bone, float time)
    {
        var (a, b, fraction) = FrameAt(time);
        int at = frameOffset + 40 + bone * 16;
        return Pose.Between(Pose.Read(data, at + a * stride), Pose.Read(data, at + b * stride), fraction);
    }

    public Vector3 BoundsCenter(float time)
    {
        var (a, b, fraction) = FrameAt(time);
        Vector3 At(int frame)
        {
            int at = frameOffset + frame * stride;
            return (data.Vec(at) + data.Vec(at + 12)) / 2;
        }
        var center = Vector3.Lerp(At(a), At(b), fraction);
        return float.IsFinite(center.X) && float.IsFinite(center.Y) && float.IsFinite(center.Z) ? center : Vector3.Zero;
    }

    private (int A, int B, float Fraction) FrameAt(float time)
    {
        float frame = Math.Clamp(time / Step, 0, Frames - 1);
        int a = (int)frame;
        return (a, Math.Min(a + 1, Frames - 1), frame - a);
    }
}

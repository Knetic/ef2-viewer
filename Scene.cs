using System.Numerics;

namespace Ef2Viewer;

sealed class Scene
{
    private sealed record DrawPart(Mesh Mesh, Surface Surface, string? Image, Vector3[] Vertices, Vector3[] Normals);
    private sealed record LinkedModel(Attachment Attachment, Scene Scene);
    private readonly Catalog catalog;
    private readonly Dictionary<string, Mesh> meshes = new();
    private readonly Dictionary<string, MorphFile> morphFiles = new();
    private readonly Dictionary<string, Pose[]> poses = new();
    private readonly Dictionary<string, int[]> channels = new();
    private readonly Dictionary<string, int[]> sharedBones = new();
    private readonly HashSet<string> incompatibleMorphs = new();
    private readonly Dictionary<string, float> morphWeights;
    private readonly List<DrawPart> parts = new();
    private readonly List<LinkedModel> attachments = new();
    private Mesh? tan;
    private SkeletalClip? skeletal;
    private string? baseSkeleton;
    private string? clipPath;
    public ModelDef Definition { get; }
    public ClipRef[] Clips { get; }
    public ClipRef? CurrentClip { get; private set; }
    public string[] MorphNames => morphFiles.Values.SelectMany(m => m.Names).Distinct().OrderBy(n => n).ToArray();
    public int FrameCount => skeletal?.Frames ?? Math.Max(1, (tan?.FrameTimes.Length ?? 1) - 1);
    public float Duration => skeletal?.Duration ?? tan?.Duration ?? 0;
    public bool TruncatedClip => skeletal != null && skeletal.Frames < skeletal.DeclaredFrames;
    public int IncompatibleMorphFiles => incompatibleMorphs.Count;
    public int TriangleCount => parts.Sum(p => p.Surface.Indices.Length / 3) + attachments.Sum(a => a.Scene.TriangleCount);
    public int TexturedParts => parts.Count(p => p.Image != null);
    public int PartCount => parts.Count;

    public Scene(Catalog catalog, ModelDef definition, ClipRef? selected = null) : this(catalog, definition, selected, new HashSet<string>()) { }

    private Scene(Catalog catalog, ModelDef definition, ClipRef? selected, HashSet<string> parents)
    {
        this.catalog = catalog;
        Definition = definition;
        morphWeights = new Dictionary<string, float>(definition.DefaultMorphs);
        Clips = catalog.ClipsFor(definition).OrderBy(c => c.Alias).ThenBy(c => c.Path).ToArray();
        if (selected == null)
        {
            foreach (string? preferred in new[] { definition.InitialClip, "idle", "dm_idle", "idle1", "idle_1", "stand" })
            {
                if (preferred != null) selected = Clips.FirstOrDefault(c => c.Alias.Equals(preferred, StringComparison.OrdinalIgnoreCase));
                if (selected != null) break;
            }
            if (selected == null && definition.Meshes.Count == 0)
                selected = Clips.FirstOrDefault(c => ModelDef.PathHasVertexClip(c.Path));
        }
        SetClip(selected);
        if (!parents.Add(definition.Path)) return;
        foreach (var attachment in definition.Attachments.Distinct())
            if (!parents.Contains(attachment.Model) && catalog.Models.TryGetValue(attachment.Model, out var child))
                attachments.Add(new LinkedModel(attachment, new Scene(catalog, child, null, parents)));
        parents.Remove(definition.Path);
    }

    private Mesh GetMesh(string path)
    {
        if (!meshes.TryGetValue(path, out var mesh)) meshes[path] = mesh = Mesh.Read(catalog.Paks, path);
        return mesh;
    }

    public void SetClip(ClipRef? clip)
    {
        string? path = clip?.Path;
        if (parts.Count > 0 && path == clipPath) { CurrentClip = clip; return; }
        var vertexClip = path?.EndsWith(".tan") == true ? GetMesh(path) : null;
        var skelClip = path?.EndsWith(".ska") == true ? new SkeletalClip(catalog.Paks.Read(path)) : null;
        if (path?.EndsWith(".anm") == true) vertexClip = GetMesh(Path.ChangeExtension(path, ".tan"));
        var newTan = vertexClip ?? (Definition.Meshes.Count == 0
            ? Definition.Clips.Where(c => ModelDef.PathHasVertexClip(c.Path)).Select(c => GetMesh(Path.ChangeExtension(c.Path, ".tan"))).FirstOrDefault() : null);
        if (newTan == null && Definition.Meshes.FirstOrDefault(p => p.EndsWith(".tan")) is string tanPath) newTan = GetMesh(tanPath);

        bool rebuild = clipPath == null || parts.Count == 0 || !ReferenceEquals(tan, newTan);
        tan = newTan;
        skeletal = skelClip;
        clipPath = path;
        CurrentClip = clip;
        channels.Clear();
        if (!rebuild) return;

        parts.Clear();
        poses.Clear();
        morphFiles.Clear();
        sharedBones.Clear();
        incompatibleMorphs.Clear();
        baseSkeleton = null;
        if (tan != null)
            foreach (var surf in tan.Surfaces) AddPart(tan, surf, surf.Name);

        if (vertexClip == null || Definition.Meshes.Count == 0) AddSkeletalParts();

        // Retain only the current vertex clip and the meshes needed for this pose.
        var retained = Definition.Meshes.Concat(Definition.Replacements.Values.Select(r => r.Mesh)).ToHashSet();
        if (tan != null) retained.Add(tan.Path);
        foreach (string key in meshes.Keys.Where(k => !retained.Contains(k)).ToArray()) meshes.Remove(key);
    }

    private void AddSkeletalParts()
    {
        var addedReplacements = new HashSet<string>();
        foreach (string source in Definition.Meshes.Where(p => !p.EndsWith(".tan")))
        {
            var mesh = GetMesh(source);
            RegisterSkeleton(mesh, Definition.Morphs.GetValueOrDefault(source));
            foreach (var surface in mesh.Surfaces)
            {
                string key = surface.Name.ToLowerInvariant();
                if (Definition.Replacements.TryGetValue(key, out var replacement) && AddReplacement(key, replacement))
                    addedReplacements.Add(key);
                else AddPart(mesh, surface, surface.Name);
            }
        }
        foreach (var (name, replacement) in Definition.Replacements)
            if (!addedReplacements.Contains(name)) AddReplacement(name, replacement);
    }

    private bool AddReplacement(string name, Replacement replacement)
    {
        var mesh = GetMesh(replacement.Mesh);
        var surface = mesh.Surfaces.FirstOrDefault(s => s.Name.Equals(replacement.Surface, StringComparison.OrdinalIgnoreCase));
        if (surface == null) return false;
        RegisterSkeleton(mesh, replacement.Morph);
        AddPart(mesh, surface, name);
        return true;
    }

    private void RegisterSkeleton(Mesh mesh, string? morph)
    {
        if (mesh.Bones.Length > 0)
        {
            baseSkeleton ??= mesh.Path;
            poses.TryAdd(mesh.Path, new Pose[mesh.Bones.Length]);
        }
        if (morph != null && !morphFiles.ContainsKey(mesh.Path) && !incompatibleMorphs.Contains(morph))
        {
            var bytes = catalog.Paks.Read(morph);
            if (new BinaryAsset(bytes).I32(72) == mesh.Surfaces.Sum(s => s.UV.Length))
                morphFiles[mesh.Path] = new MorphFile(bytes);
            else incompatibleMorphs.Add(morph);
        }
    }

    private void AddPart(Mesh mesh, Surface surface, string name)
    {
        if (surface.Indices.Length == 0 || Definition.Skins.GetValueOrDefault(name.ToLowerInvariant())?.Hidden == true) return;
        parts.Add(new DrawPart(mesh, surface, catalog.SurfaceImage(Definition, mesh, surface.Name, name),
            new Vector3[surface.UV.Length], new Vector3[surface.UV.Length]));
    }

    public float MorphWeight(string name) => morphWeights.GetValueOrDefault(name);

    public void SetMorph(string name, float weight) => morphWeights[name] = weight;

    public Vector3 AnimationCenter(float time) => (skeletal?.BoundsCenter(time) ?? Vector3.Zero) * Definition.Scale;

    public (Vector3 Min, Vector3 Max) Bounds(float time)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        Visit(time, (pos, _, _, _, _, world) =>
        {
            foreach (Vector3 p in pos)
            {
                var point = Vector3.Transform(p, world);
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
            }
        });
        return float.IsFinite(min.X) ? (min, max) : (new Vector3(-1), new Vector3(1));
    }

    public delegate void Draw(Vector3[] points, Vector3[] normals, Vector2[] uv, int[] indices, string? image, Matrix4x4 world);

    public void Visit(float time, Draw draw) => Visit(time, draw, Matrix4x4.Identity, false);

    private void Visit(float time, Draw draw, Matrix4x4 root, bool calculateNormals)
    {
        var world = Matrix4x4.CreateScale(Definition.Scale) * root;
        if (baseSkeleton != null) UpdateSkeleton(meshes[baseSkeleton], time, null);
        foreach (var path in poses.Keys)
            if (path != baseSkeleton) UpdateSkeleton(meshes[path], time, baseSkeleton);
        var (a, b, fraction) = TanFrame(time);
        foreach (var part in parts)
        {
            if (part.Surface.Weights != null) SkinPart(part);
            else if (part.Surface.Frames is { Length: > 0 } frames)
            {
                var first = frames[Math.Min(a, frames.Length - 1)];
                var next = frames[Math.Min(b, frames.Length - 1)];
                for (int v = 0; v < part.Vertices.Length; v++) part.Vertices[v] = Vector3.Lerp(first[v], next[v], fraction);
            }
            if (calculateNormals) CalculateNormals(part);
            draw(part.Vertices, part.Normals, part.Surface.UV, part.Surface.Indices, part.Image, world);
        }
        foreach (var link in attachments)
        {
            if (TagPose(link.Attachment.Tag, a, b, fraction) is not Pose tag) continue;
            var angles = link.Attachment.Angles * (MathF.PI / 180);
            var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angles.Y)
                * Quaternion.CreateFromAxisAngle(Vector3.UnitY, angles.X) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, angles.Z);
            var local = tag.Then(new Pose(link.Attachment.Offset, rotation));
            var transform = Matrix4x4.CreateScale(link.Attachment.Scale) * Matrix4x4.CreateFromQuaternion(local.Rotation)
                * Matrix4x4.CreateTranslation(local.Position) * world;
            float childTime = link.Scene.Duration > 0 ? time % link.Scene.Duration : 0;
            link.Scene.Visit(childTime, draw, transform, calculateNormals);
        }
    }

    public void DrawAt(float time, Draw draw) => Visit(time, draw, Matrix4x4.Identity, true);

    private void UpdateSkeleton(Mesh mesh, float time, string? sharedSkeleton)
    {
        var output = poses[mesh.Path];
        if (!channels.TryGetValue(mesh.Path, out var map))
        {
            map = mesh.Bones.Select(b => skeletal?.Bones.GetValueOrDefault(b.Name, -1) ?? -1).ToArray();
            channels.Add(mesh.Path, map);
        }
        int[]? shared = null;
        if (sharedSkeleton != null && !sharedBones.TryGetValue(mesh.Path, out shared))
        {
            var baseBones = meshes[sharedSkeleton].Bones;
            shared = mesh.Bones.Select(b => Array.FindIndex(baseBones, parent => parent.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase))).ToArray();
            sharedBones.Add(mesh.Path, shared);
        }
        for (int i = 0; i < mesh.Bones.Length; i++)
        {
            var bone = mesh.Bones[i];
            if (shared != null && shared[i] >= 0)
            {
                output[i] = poses[sharedSkeleton!][shared[i]];
                continue;
            }
            var local = map[i] >= 0 ? skeletal!.Sample(map[i], time) : bone.Bind;
            output[i] = bone.Parent < 0 ? local : output[bone.Parent].Then(local);
        }
    }

    private void SkinPart(DrawPart part)
    {
        var transforms = poses[part.Mesh.Path];
        var morph = morphFiles.GetValueOrDefault(part.Mesh.Path);
        if (morph != null) morph.Update(morphWeights);
        for (int v = 0; v < part.Vertices.Length; v++)
        {
            var point = Vector3.Zero;
            float total = 0;
            foreach (var influence in part.Surface.Weights![v])
            {
                point += transforms[influence.Bone].Transform(influence.Point) * influence.Amount;
                total += influence.Amount;
            }
            part.Vertices[v] = (total > 0 ? point / total : point) + (morph?.Delta(part.Surface.FirstVertex + v) ?? Vector3.Zero);
        }
    }

    private static void CalculateNormals(DrawPart part)
    {
        Array.Clear(part.Normals);
        var indices = part.Surface.Indices;
        for (int i = 0; i < indices.Length; i += 3)
        {
            int a = indices[i], b = indices[i + 1], c = indices[i + 2];
            var normal = Vector3.Cross(part.Vertices[c] - part.Vertices[a], part.Vertices[b] - part.Vertices[a]);
            part.Normals[a] += normal; part.Normals[b] += normal; part.Normals[c] += normal;
        }
        for (int i = 0; i < part.Normals.Length; i++)
            if (part.Normals[i].LengthSquared() > 0) part.Normals[i] = Vector3.Normalize(part.Normals[i]);
    }

    private (int A, int B, float Fraction) TanFrame(float time)
    {
        if (tan == null || tan.FrameTimes.Length < 3) return (0, 0, 0);
        var times = tan.FrameTimes;
        int a = Array.BinarySearch(times, time);
        if (a < 0) a = ~a - 1;
        a = Math.Clamp(a, 0, times.Length - 2);
        return (a, Math.Min(a + 1, times.Length - 2), Math.Clamp((time - times[a]) / (times[a + 1] - times[a]), 0, 1));
    }

    private Pose? TagPose(string name, int a, int b, float fraction)
    {
        if (tan != null && tan.Tags.TryGetValue(name, out var frames) && frames.Length > a && frames.Length > b)
            return Pose.Between(frames[a], frames[b], fraction);
        foreach (var (path, transforms) in poses)
        {
            int bone = Array.FindIndex(meshes[path].Bones, b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (bone >= 0) return transforms[bone];
        }
        return null;
    }

}

sealed class MorphFile
{
    private readonly Dictionary<string, Dictionary<int, Vector3>> targets = new();
    private readonly int[] remap;
    private readonly Vector3[] deltas;
    private readonly Dictionary<string, float> previous = new();
    public IEnumerable<string> Names => targets.Keys;

    public MorphFile(byte[] bytes)
    {
        var b = new BinaryAsset(bytes);
        b.Check("MRPH", 2);
        int count = b.Count(72, 100000), targetCount = b.Count(76, 10000), map = b.I32(80), table = b.I32(84);
        remap = Enumerable.Range(0, count).Select(i => b.I32(map + i * 4)).ToArray();
        deltas = new Vector3[remap.Length];
        for (int i = 0; i < targetCount; i++)
        {
            int at = table + i * 72, n = b.Count(at + 64, 100000), offset = b.I32(at + 68);
            if (n == 0) continue;
            var target = new Dictionary<int, Vector3>();
            for (int v = 0; v < n; v++) target[b.I32(offset + v * 16)] = b.Vec(offset + v * 16 + 4);
            targets[b.Str(at, 64).ToLowerInvariant()] = target;
        }
    }

    public void Update(Dictionary<string, float> weights)
    {
        if (targets.Keys.All(k => previous.GetValueOrDefault(k) == weights.GetValueOrDefault(k))) return;
        Array.Clear(deltas);
        var active = new List<(Dictionary<int, Vector3> Target, float Weight)>();
        foreach (var (name, target) in targets)
        {
            float value = weights.GetValueOrDefault(name);
            previous[name] = value;
            if (value != 0) active.Add((target, value));
        }
        foreach (var entry in active)
            for (int i = 0; i < remap.Length; i++)
                if (entry.Target.TryGetValue(remap[i], out var delta)) deltas[i] += delta * entry.Weight;
    }

    public Vector3 Delta(int vertex) => deltas[vertex];
}

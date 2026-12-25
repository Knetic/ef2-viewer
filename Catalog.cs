using System.Globalization;
using System.Text.RegularExpressions;

namespace Ef2Viewer;

sealed record ClipRef(string Alias, string Path);
sealed record Skin(string? Image, bool Hidden);
sealed record Replacement(string Surface, string Mesh, string? Morph);
sealed record Attachment(string Model, string Tag, float Scale, System.Numerics.Vector3 Offset, System.Numerics.Vector3 Angles);

sealed class ModelDef
{
    public string Path { get; }
    public List<string> Meshes { get; } = new();
    public Dictionary<string, string> Morphs { get; } = new();
    public Dictionary<string, Replacement> Replacements { get; } = new();
    public Dictionary<string, Skin> Skins { get; } = new();
    public Dictionary<string, float> DefaultMorphs { get; } = new();
    public List<ClipRef> Clips { get; } = new();
    public List<Attachment> Attachments { get; } = new();
    public float Scale { get; set; } = 1;
    public string? InitialClip { get; set; }
    public bool HasGeometry => Meshes.Count > 0 || Replacements.Count > 0 || Clips.Any(c => PathHasVertexClip(c.Path));
    public static bool PathHasVertexClip(string path) => System.IO.Path.GetExtension(path) is ".tan" or ".anm";

    public ModelDef(string path) => Path = path;
}

sealed class Catalog
{
    private static readonly Regex Tokens = new(@"/\*.*?\*/|//[^\n]*|#[^\n]*|""([^""\n]*)""|[{}\n]|[^\s{}""\x00\x1a]+",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex TextureOp = new(@"^(?:map|clampmap|animmap)\s+", RegexOptions.IgnoreCase);
    private readonly Dictionary<string, Statement[]> documents = new();
    private readonly Dictionary<string, (string Path, int Priority)> shaderImages = new();
    private readonly ILookup<string, string> byFilename;
    private readonly ILookup<string, string> imagesByFolder;
    private readonly ILookup<string, string> clipsByFolder;
    private readonly Dictionary<string, string[]> meshBones = new();
    private readonly ILookup<string, (ModelDef Model, string Mesh)> declaredClips;
    public Paks Paks { get; }
    public Dictionary<string, ModelDef> Models { get; } = new();
    public string[] Meshes { get; }
    public string[] Animations { get; }
    public string[] VertexSources { get; }
    public string[] Textures { get; }

    private sealed record Statement(string Section, int Depth, string[] Words, string? AnimFolder);

    public Catalog(Paks paks)
    {
        Paks = paks;
        var paths = paks.Paths.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        byFilename = paths.ToLookup(p => Path.GetFileName(p)!);
        Textures = paths.Where(p => Path.GetExtension(p) is ".dds" or ".tga" or ".png" or ".jpg" or ".jpeg" or ".bmp").ToArray();
        imagesByFolder = Textures.ToLookup(Paks.Parent);
        Meshes = paths.Where(p => Path.GetExtension(p) is ".skb" or ".tan" or ".lwo").ToArray();
        Animations = paths.Where(p => p.EndsWith(".ska")).ToArray();
        VertexSources = paths.Where(p => p.EndsWith(".anm")).ToArray();
        clipsByFolder = Animations.ToLookup(Paks.Parent);
        foreach (string path in paths.Where(p => p.EndsWith(".shader"))) ReadTextureAliases(paks.Text(path));
        foreach (string path in paths.Where(p => p.EndsWith(".tik"))) documents[path] = Parse(paks.Text(path));
        foreach (var path in documents.Keys)
        {
            var def = new ModelDef(path);
            Apply(path, def, new ParseState(Paks.Parent(path)), new HashSet<string>());
            if (def.HasGeometry) Models.Add(path, def);
        }
        declaredClips = Models.Values.SelectMany(m => m.Clips.Where(c => c.Path.EndsWith(".ska"))
            .SelectMany(c => m.Meshes.Where(p => p.EndsWith(".skb")).Select(p => (c.Path, Model: m, Mesh: p))))
            .ToLookup(x => x.Path, x => (x.Model, x.Mesh));
    }

    private sealed class ParseState
    {
        public string ModelFolder;
        public string TextureFolder;
        public string? LastMesh;
        public ParseState(string folder) => ModelFolder = TextureFolder = folder;
    }

    private static Statement[] Parse(string text)
    {
        var statements = new List<Statement>();
        var words = new List<string>();
        int depth = 0;
        string section = "";
        string? animFolder = null;

        void Flush()
        {
            if (words.Count == 0) return;
            string key = words[0];
            if (depth == 0 && key is "setup" or "init" or "animations" or "expressions")
            {
                section = key;
                animFolder = key == "animations" && words.Count > 1 ? words[1] : null;
            }
            else if (depth <= 2)
                statements.Add(new Statement(section, depth, words.ToArray(), animFolder));
            words.Clear();
        }

        foreach (Match token in Tokens.Matches(text.Replace("\r\r\n", "\n").Replace("\r\n", "\n").Replace('\r', '\n')))
        {
            switch (token.Value)
            {
                case "\n": Flush(); break;
                case "{": Flush(); depth++; break;
                case "}":
                    Flush();
                    depth = Math.Max(0, depth - 1);
                    if (depth == 0) section = "";
                    break;
                default:
                    if (token.Value.StartsWith("/*") || token.Value.StartsWith("//") || token.Value.StartsWith('#')) break;
                    words.Add(Paks.Normalize(token.Groups[1].Success ? token.Groups[1].Value : token.Value));
                    break;
            }
        }
        Flush();
        return statements.ToArray();
    }

    private void Apply(string file, ModelDef def, ParseState state, HashSet<string> active)
    {
        if (!documents.TryGetValue(file, out var doc) || !active.Add(file)) return;
        string here = Paks.Parent(file);
        foreach (var statement in doc)
        {
            var w = statement.Words;
            if (w.Length < 2) continue;
            if (w[0] == "$include")
            {
                string? target = Resolve(w[1], here, "models");
                if (target != null) Apply(target, def, state, active);
                continue;
            }
            if (statement.Section == "setup" && statement.Depth == 1)
            {
                switch (w[0])
                {
                    case "path": state.TextureFolder = state.ModelFolder = w[1]; break;
                    case "texturepath": state.TextureFolder = w[1]; break;
                    case "scale": def.Scale = Positive(w[1]); break;
                    case "skelmodel":
                        string? mesh = Resolve(w[1], state.ModelFolder, here);
                        if (mesh != null && !def.Meshes.Contains(mesh)) def.Meshes.Add(mesh);
                        state.LastMesh = mesh;
                        break;
                    case "morphfile" when state.LastMesh != null:
                        string? morph = Resolve(w[1], state.ModelFolder, here);
                        if (morph != null) def.Morphs[state.LastMesh] = morph;
                        break;
                    case "replacesurface" when w.Length >= 4:
                        string? replacement = Resolve(w[3], state.ModelFolder, here);
                        if (replacement != null)
                            def.Replacements[w[1]] = new Replacement(w[2], replacement,
                                w.Length > 4 ? Resolve(w[4], state.ModelFolder, here) : null);
                        break;
                    case "surface" when w.Length >= 4 && w[2] == "shader":
                        string? image = FindImage(w[3], state.TextureFolder, state.ModelFolder, here);
                        def.Skins[w[1]] = new Skin(image, w.Contains("nodraw"));
                        break;
                }
            }
            else if (statement.Section == "animations" && statement.Depth == 1)
            {
                string? clipName = w.Skip(1).FirstOrDefault(x => Path.GetExtension(x) is ".ska" or ".tan" or ".anm");
                if (clipName == null) continue;
                string? clip = Resolve(clipName, statement.AnimFolder ?? state.ModelFolder, state.ModelFolder, here);
                if (clip != null)
                {
                    var entry = new ClipRef(w[0], clip);
                    if (!def.Clips.Contains(entry)) def.Clips.Add(entry);
                }
            }
            else if (statement.Section == "init" && statement.Depth <= 2)
            {
                switch (w[0])
                {
                    case "surface" when w.Length >= 3 && (w[2] == "+nodraw" || w[2] == "-nodraw"):
                        def.Skins[w[1]] = new Skin(def.Skins.GetValueOrDefault(w[1])?.Image, w[2] == "+nodraw");
                        break;
                    case "anim": def.InitialClip = w[1]; break;
                    case "morph" when w.Length >= 3 && float.TryParse(w[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float percent):
                        def.DefaultMorphs[w[1]] = percent / 100f;
                        break;
                    case "attachmodel" when w.Length >= 3:
                        string? child = Resolve(w[1], "models", here);
                        if (child != null && w[2] != "")
                            def.Attachments.Add(new Attachment(child, w[2], w.Length > 3 ? Positive(w[3]) : 1,
                                w.Length > 11 ? Vector(w[11]) : default, w.Length > 12 ? Vector(w[12]) : default));
                        break;
                }
            }
        }
        active.Remove(file);
    }

    private static float Positive(string value) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) && parsed is > 0 and < 1000 ? parsed : 1;

    private static System.Numerics.Vector3 Vector(string value)
    {
        var xyz = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        float At(int i) => i < xyz.Length && float.TryParse(xyz[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0;
        return new System.Numerics.Vector3(At(0), At(1), At(2));
    }

    private string? Resolve(string name, params string[] folders)
    {
        name = Paks.Normalize(name);
        if (Paks.Contains(name)) return name;
        foreach (string folder in folders)
        {
            string path = Paks.Join(folder, name);
            if (Paks.Contains(path)) return path;
        }
        if (name.Contains('/')) return null;
        var matches = byFilename[name];
        return matches.Count() == 1 ? matches.First() : null;
    }

    private string? DirectImage(string name, params string[] folders)
    {
        string stem = Path.ChangeExtension(name, null);
        foreach (var candidate in new[] { name, stem + ".dds", stem + ".tga", stem + ".jpg", stem + ".png" })
        {
            // Relative skins often have a common name, e.g. head.tga. Keep lookup local.
            if (!candidate.Contains('/') && folders.Length == 0) continue;
            if (Paks.Contains(candidate)) return candidate;
            foreach (string folder in folders)
            {
                string path = Paks.Join(folder, candidate);
                if (Paks.Contains(path)) return path;
            }
        }
        return null;
    }

    private string? FindImage(string name, params string[] folders)
    {
        string? direct = DirectImage(name, folders);
        if (direct != null) return direct;
        if (shaderImages.TryGetValue(name, out var image)) return image.Path;
        foreach (string folder in folders)
            if (shaderImages.TryGetValue(Paks.Join(folder, name), out image)) return image.Path;
        if (name.EndsWith("-worldmodel"))
        {
            string viewModel = name[..^"-worldmodel".Length] + "-viewmodel";
            if (shaderImages.TryGetValue(viewModel, out image)) return image.Path;
        }
        if (!name.Contains('/'))
        {
            string stem = Path.ChangeExtension(name, null);
            foreach (string extension in new[] { ".dds", ".tga" })
            {
                var matches = byFilename[stem + extension];
                if (matches.Count() == 1) return matches.First();
            }
        }
        return null;
    }

    // Read only the first usable image reference for previewing a material.
    private void ReadTextureAliases(string text)
    {
        string name = "";
        int depth = 0;
        foreach (string raw in Regex.Replace(text, @"/\*.*?\*/|//[^\r\n]*", "", RegexOptions.Singleline)
            .Replace("{", "\n{\n").Replace("}", "\n}\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line == "{") { depth++; continue; }
            if (line == "}") { depth = Math.Max(0, depth - 1); continue; }
            if (depth == 0) { name = Paks.Normalize(line); continue; }
            if (!TextureOp.IsMatch(line)) continue;
            var w = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            int start = w[0].Equals("animmap", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            foreach (string candidate in w.Skip(start))
            {
                string? image = DirectImage(Paks.Normalize(candidate.Trim('"')));
                if (image == null) continue;
                int priority = image.StartsWith("models/") ? 2 : image.StartsWith("textures/env/") ? 0 : 1;
                if (!shaderImages.TryGetValue(name, out var current) || priority > current.Priority)
                    shaderImages[name] = (image, priority);
                break;
            }
        }
    }

    public string? SurfaceImage(ModelDef def, Mesh mesh, string name, string displayName)
    {
        if (def.Skins.TryGetValue(displayName.ToLowerInvariant(), out var skin) && skin.Image != null) return skin.Image;
        string folder = Paks.Parent(mesh.Path);
        var image = FindImage(Paks.Normalize(name), folder) ?? FindImage(Path.GetFileNameWithoutExtension(mesh.Path), folder);
        if (image != null) return image;
        var locals = imagesByFolder[folder];
        return locals.Count() == 1 ? locals.First() : null;
    }

    public IEnumerable<ClipRef> ClipsFor(ModelDef def)
    {
        var referenced = def.Clips.Select(c => c.Path).ToHashSet();
        foreach (var clip in def.Clips) yield return clip;
        foreach (string mesh in def.Meshes.Where(p => p.EndsWith(".skb")))
            foreach (string path in clipsByFolder[Paks.Parent(mesh)])
                if (referenced.Add(path)) yield return new ClipRef(Path.GetFileNameWithoutExtension(path), path);
    }

    public (ModelDef Model, ClipRef Clip) FindAnimationModel(string animation)
    {
        var clip = new ClipRef(Path.GetFileNameWithoutExtension(animation), animation);
        var b = new BinaryAsset(Paks.Read(animation, 64 * 1024));
        var (_, _, names) = SkeletalClip.ReadHeader(b);
        var declared = declaredClips[animation];
        string folder = Paks.Parent(animation);
        var candidates = declared.Select(d => d.Mesh).Concat(Meshes.Where(m => m.EndsWith(".skb"))).Distinct();
        string? best = null;
        int bestScore = int.MinValue;
        foreach (string mesh in candidates)
        {
            if (!meshBones.TryGetValue(mesh, out var bones))
            {
                var data = new BinaryAsset(Paks.Read(mesh, 96 + 1024 * 72));
                int count = data.Count(76, 1024), table = data.I32(80);
                bones = Enumerable.Range(0, count).Select(i => data.Str(table + i * 72 + 8, 64)).ToArray();
                meshBones[mesh] = bones;
            }
            int matched = bones.Count(names.ContainsKey);
            if (matched == 0) continue;
            int score = matched * 10 - (bones.Length - matched) * 2 + (Paks.Parent(mesh) == folder ? 250 : 0)
                + (declared.Any(d => d.Mesh == mesh) ? 650 : 0);
            if (score > bestScore) { bestScore = score; best = mesh; }
        }
        if (best == null) throw new InvalidDataException("No matching skeleton was found for this clip.");
        var definition = declared.FirstOrDefault(d => d.Mesh == best).Model;
        return (definition ?? RawModel(best), clip);
    }

    public ModelDef RawModel(string mesh)
    {
        var def = new ModelDef(mesh);
        def.Meshes.Add(mesh);
        if (mesh.EndsWith(".tan")) def.Clips.Add(new ClipRef("Embedded frames", mesh));
        if (mesh.EndsWith(".skb"))
        {
            foreach (string candidate in new[] { Path.ChangeExtension(mesh, ".skm"), Path.ChangeExtension(mesh, null) + "-morph.skm" })
                if (Paks.Contains(candidate)) { def.Morphs[mesh] = candidate; break; }
        }
        return def;
    }
}

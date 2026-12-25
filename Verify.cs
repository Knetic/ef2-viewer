using System.Diagnostics;
using System.Numerics;

namespace Ef2Viewer;

static class Verify
{
    public static int Run(string? folder)
    {
        if (folder == null) { Console.Error.WriteLine("Pass the game folder after --verify."); return 1; }
        var timer = Stopwatch.StartNew();
        using var paks = new Paks(folder);
        var catalog = new Catalog(paks);
        Console.WriteLine($"{paks.ArchiveCount} archives; {catalog.Models.Count} model definitions; {catalog.Meshes.Length} meshes; " +
            $"{catalog.Animations.Length} skeletal animation files; {catalog.Textures.Length} textures.");
        int failures = 0, noGeometry = 0, missingClips = 0, shortClips = 0, incompatibleMorphs = 0;
        var emptyByFolder = new Dictionary<string, int>();
        var animatedModels = catalog.Models.Values.SelectMany(model => catalog.ClipsFor(model)
            .Where(clip => clip.Path.EndsWith(".ska")).Select(clip => (clip.Path, Model: model, Clip: clip)))
            .ToLookup(x => x.Path, x => (x.Model, x.Clip));
        void Check(string path, Action action)
        {
            try { action(); }
            catch (Exception e) { failures++; Console.Error.WriteLine($"{path}: {e.Message}"); }
        }

        foreach (string path in catalog.Meshes)
            Check(path, () =>
            {
                var scene = new Scene(catalog, catalog.RawModel(path));
                CheckPose(scene, 0);
                if (scene.FrameCount > 1) CheckPose(scene, scene.Duration / 2);
            });
        foreach (string path in catalog.Animations)
            Check(path, () =>
            {
                var clip = new SkeletalClip(paks.Read(path));
                if (clip.Frames < clip.DeclaredFrames)
                {
                    shortClips++;
                    Console.WriteLine($"{path}: {clip.Frames}/{clip.DeclaredFrames} complete frames");
                }
                foreach (int bone in clip.Bones.Values) _ = clip.Sample(bone, clip.Duration / 2);
                var (model, reference) = animatedModels[path].FirstOrDefault();
                if (model == null) (model, reference) = catalog.FindAnimationModel(path);
                var scene = new Scene(catalog, model, reference);
                CheckPose(scene, 0);
                CheckPose(scene, clip.Duration / 2);
                if (scene.TriangleCount == 0) missingClips++;
            });
        foreach (string path in catalog.VertexSources)
            Check(path, () =>
            {
                var scene = new Scene(catalog, catalog.RawModel(Path.ChangeExtension(path, ".tan")), new ClipRef("Compiled vertex animation", path));
                CheckPose(scene, scene.Duration / 2);
            });
        foreach (var (path, model) in catalog.Models)
            Check(path, () =>
            {
                var scene = new Scene(catalog, model);
                CheckPose(scene, 0);
                if (scene.IncompatibleMorphFiles > 0) incompatibleMorphs++;
                if (scene.TriangleCount == 0)
                {
                    noGeometry++;
                    string folder = path.Split('/')[1];
                    emptyByFolder[folder] = emptyByFolder.GetValueOrDefault(folder) + 1;
                }
                else if (scene.FrameCount > 1) CheckPose(scene, scene.Duration / 2);
                if (path is "models/char/hazardteam_munro.tik" or "models/actorweapons/fed-phaser.tik" or "models/enviro/attrexian_console-wall-door1.tik")
                {
                    if (scene.TriangleCount == 0 || scene.TexturedParts == 0) throw new InvalidDataException("Expected visible textured geometry.");
                    Console.WriteLine($"{path}: {scene.TriangleCount} triangles, {scene.TexturedParts}/{scene.PartCount} textured, {scene.Clips.Length} clips, {scene.CurrentClip?.Alias ?? "base pose"}");
                }
            });
        foreach (string path in catalog.Textures) Check(path, () => _ = Texture.Read(paks, path));
        Console.WriteLine("Empty preview folders: " + string.Join(", ", emptyByFolder.Select(kv => $"{kv.Key} ({kv.Value})")));
        Console.WriteLine($"{failures} failures; {noGeometry} definitions with no visible triangles; {missingClips} clip previews with no visible triangles; " +
            $"{shortClips} truncated clips; {incompatibleMorphs} definitions affected by incompatible morph data; {timer.Elapsed.TotalSeconds:0.0} s.");
        return failures == 0 ? 0 : 1;
    }

    private static void CheckPose(Scene scene, float time)
    {
        scene.Visit(time, (points, _, _, _, _, matrix) =>
        {
            foreach (var p in points)
            {
                var world = Vector3.Transform(p, matrix);
                if (!float.IsFinite(world.X) || !float.IsFinite(world.Y) || !float.IsFinite(world.Z))
                    throw new InvalidDataException("Non-finite posed vertex.");
            }
        });
    }
}

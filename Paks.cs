using System.IO.Compression;
using System.Text;
using Microsoft.Win32;

namespace Ef2Viewer;

sealed class Paks : IDisposable
{
    private readonly List<ZipArchive> archives = new();
    private readonly Dictionary<string, (ZipArchive Archive, ZipArchiveEntry Entry, string Name)> entries = new();
    public string DirectoryPath { get; }
    public IEnumerable<string> Paths => entries.Keys;
    public int ArchiveCount => archives.Count;

    public Paks(string folder)
    {
        var baseFolder = Path.Combine(folder, "base");
        DirectoryPath = Directory.Exists(baseFolder) ? baseFolder : folder;
        try
        {
            foreach (var file in Directory.EnumerateFiles(DirectoryPath)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".pk3" or ".pak")
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var archive = ZipFile.OpenRead(file);
                archives.Add(archive);
                foreach (var entry in archive.Entries)
                    if (entry.Name.Length > 0)
                        entries[Normalize(entry.FullName)] = (archive, entry, Path.GetFileName(file));
            }
            if (!entries.Keys.Any(p => p.EndsWith(".skb")))
                throw new InvalidDataException("No Elite Force II model archives were found in that folder.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static string? FindInstallation()
    {
        const string gog = @"SOFTWARE\GOG.com\Games\2125201406";
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\2125201406_is1";
        using var local = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var gogKey = local.OpenSubKey(gog);
        using var uninstallKey = local.OpenSubKey(uninstall);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var candidates = new[] { gogKey?.GetValue("path") as string, uninstallKey?.GetValue("InstallLocation") as string,
            Path.Combine(programFiles, "GOG Galaxy", "Games", "Star Trek Elite Force II"),
            @"C:\GOG Games\Star Trek Elite Force II" };
        return candidates.FirstOrDefault(p => p != null && File.Exists(Path.Combine(p, "base", "pak20.pk3")));
    }

    public static string Normalize(string path) => path.Replace('\\', '/').Trim('/').ToLowerInvariant();
    public static string Parent(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];
    public static string Join(string folder, string name) => Normalize(folder + "/" + name);
    public bool Contains(string path) => entries.ContainsKey(path);
    public string ArchiveName(string path) => entries[path].Name;

    public byte[] Read(string path, int limit = int.MaxValue)
    {
        var (archive, entry, _) = entries[path];
        lock (archive)
        {
            var length = Math.Min(entry.Length, limit);
            if (length > 128 * 1024 * 1024)
                throw new InvalidDataException("Archive entry is too large to preview.");
            var bytes = new byte[(int)length];
            using var stream = entry.Open();
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    public string Text(string path) => Encoding.Latin1.GetString(Read(path));

    public void Dispose()
    {
        foreach (var archive in archives)
            lock (archive)
                archive.Dispose();
    }
}

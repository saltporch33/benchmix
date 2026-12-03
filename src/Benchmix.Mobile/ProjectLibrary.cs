using Benchmix.Core.Persistence;

namespace Benchmix.Mobile;

/// <summary>
/// The projects kept on the phone (2026-12-02): one folder each, inside the app's own storage,
/// holding the project file, its dated versions, and the app's own copy of the song.
///
/// <para>
/// The song is copied in because a file picked from OneDrive is lent for reading, once: the copy is
/// what lets a project open again tomorrow, offline. The original is never written to.
/// </para>
/// </summary>
public sealed class ProjectLibrary
{
    private readonly string _root;

    public ProjectLibrary(string root)
    {
        _root = root;
        Directory.CreateDirectory(root);
    }

    public sealed record Entry(string Folder, string ProjectFile, string Name, DateTime Modified, long Bytes);

    /// <summary>Where a new project's files go: its folder, its project file, and where the song's copy belongs.</summary>
    public sealed record NewProject(string Folder, string ProjectFile, string SongFile);

    /// <summary>Every project, the one worked on last first.</summary>
    public IReadOnlyList<Entry> List()
    {
        var list = new List<Entry>();
        try
        {
            foreach (var folder in Directory.GetDirectories(_root))
            {
                var file = Directory.GetFiles(folder, "*" + ProjectStore.Extension).FirstOrDefault();
                if (file is null) continue;
                long bytes = 0;
                foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    try { bytes += new FileInfo(f).Length; } catch { }
                }
                list.Add(new Entry(folder, file, Path.GetFileNameWithoutExtension(file), File.GetLastWriteTime(file), bytes));
            }
        }
        catch { /* an unreadable library is an empty one */ }
        return list.OrderByDescending(e => e.Modified).ToList();
    }

    /// <summary>
    /// Makes the folder for a project named after a song, and says where to put the song's copy.
    /// Two projects from the same song get folders of their own.
    /// </summary>
    public NewProject Create(string songFileName, DateTime now)
    {
        string name = Safe(Path.GetFileNameWithoutExtension(songFileName));
        string extension = Path.GetExtension(songFileName);
        if (string.IsNullOrWhiteSpace(extension) || extension.Length > 6) extension = ".audio";
        string folder = Path.Combine(_root, $"{now:yyyyMMdd-HHmmss}-{name}");
        for (int n = 2; Directory.Exists(folder); n++) folder = Path.Combine(_root, $"{now:yyyyMMdd-HHmmss}-{name}-{n}");
        Directory.CreateDirectory(Path.Combine(folder, "Audio"));
        return new NewProject(folder, Path.Combine(folder, name + ProjectStore.Extension), Path.Combine(folder, "Audio", name + extension.ToLowerInvariant()));
    }

    /// <summary>Removes a project with its song copy and versions. The original song, wherever it came from, is untouched.</summary>
    public bool Delete(Entry entry)
    {
        try
        {
            string full = Path.GetFullPath(entry.Folder);
            if (!full.StartsWith(Path.GetFullPath(_root), StringComparison.Ordinal) || !Directory.Exists(full)) return false;
            Directory.Delete(full, recursive: true);
            return true;
        }
        catch { return false; }
    }

    /// <summary>A name that is safe as a file and a folder: no separators or control characters, never empty, at most 60 long.</summary>
    public static string Safe(string name)
    {
        var chars = name.Select(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '_' : c).ToArray();
        string cleaned = new string(chars).Trim().TrimEnd('.');
        if (cleaned.Length > 60) cleaned = cleaned[..60].Trim();
        return cleaned.Length == 0 ? "Song" : cleaned;
    }
}

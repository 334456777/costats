using Serilog;

namespace costats.Infrastructure;

/// <summary>
/// Deletes what earlier versions left in <c>%LOCALAPPDATA%\costats</c> and nothing reads any more:
/// the <c>snapshots</c> and <c>updates</c> folders, and every cache file this version does not use
/// (such as the English <c>claude-usage-claude.json</c> and <c>claude-oauth.json</c>).
/// Settings, logs and the CLI probe folder are left alone.
/// </summary>
public static class LegacyData
{
    private static readonly string[] ObsoleteFolders = ["snapshots", "updates"];

    public static string DefaultRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "costats");

    /// <summary>Removes obsolete data under <paramref name="root"/>, keeping the cache files in <paramref name="cacheFilesInUse"/>.</summary>
    public static void Remove(string root, IEnumerable<string> cacheFilesInUse)
    {
        var keep = new HashSet<string>(cacheFilesInUse.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);

        foreach (var name in ObsoleteFolders)
        {
            var folder = Path.Combine(root, name);
            Try(folder, () =>
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            });
        }

        var cache = Path.Combine(root, "cache");
        if (!Directory.Exists(cache)) return;
        foreach (var file in Directory.EnumerateFiles(cache))
        {
            if (!keep.Contains(Path.GetFullPath(file)))
            {
                Try(file, () => File.Delete(file));
            }
        }
    }

    private static void Try(string path, Action delete)
    {
        try
        {
            delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another copy may hold the file open; the next start tries again.
            Log.Debug(ex, "Could not remove old data at {Path}", path);
        }
    }
}

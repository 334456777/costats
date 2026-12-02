using costats.Infrastructure;
using costats.Infrastructure.Claude;

namespace costats.Tests;

public sealed class LegacyDataTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "costats-legacy-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void RemovesOldCachesAndFoldersButKeepsCurrentFilesAndSettings()
    {
        var cache = Path.Combine(_root, "cache");
        var kept = Path.Combine(cache, "claude-usage-zh.json");
        foreach (var path in new[]
                 {
                     kept,
                     Path.Combine(cache, "claude-usage-claude.json"),
                     Path.Combine(cache, "claude-oauth.json"),
                     Path.Combine(_root, "snapshots", "pulse.json"),
                     Path.Combine(_root, "updates", "state.json"),
                     Path.Combine(_root, "logs", "costats-20261202.log"),
                     Path.Combine(_root, "settings.json")
                 })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
        }

        LegacyData.Remove(_root, [kept]);

        Assert.Equal([kept], Directory.GetFiles(cache));
        Assert.False(Directory.Exists(Path.Combine(_root, "snapshots")));
        Assert.False(Directory.Exists(Path.Combine(_root, "updates")));
        Assert.True(File.Exists(Path.Combine(_root, "settings.json")));
        Assert.True(File.Exists(Path.Combine(_root, "logs", "costats-20261202.log")));
    }

    [Fact]
    public void MissingFolderIsFine()
    {
        LegacyData.Remove(_root, ClaudeSource.CacheFiles);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void CurrentCacheFilesLiveInTheCacheFolder()
    {
        Assert.All(ClaudeSource.CacheFiles, path =>
            Assert.Equal(Path.Combine(LegacyData.DefaultRoot, "cache"), Path.GetDirectoryName(path)));
    }
}

using costats.Application.Settings;
using costats.Infrastructure.Settings;

namespace costats.Tests;

public sealed class JsonSettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "costats-tests-" + Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task SavedSettingsLoadBack()
    {
        var store = new JsonSettingsStore(SettingsPath);

        await store.SaveAsync(new AppSettings { RefreshMinutes = 10, Theme = "Dark", ClaudeShowCredits = false }, CancellationToken.None);
        var loaded = await new JsonSettingsStore(SettingsPath).LoadAsync(CancellationToken.None);

        Assert.Equal(10, loaded.RefreshMinutes);
        Assert.Equal("Dark", loaded.Theme);
        Assert.False(loaded.ClaudeShowCredits);
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Fact]
    public async Task ConcurrentSavesDoNotCollideAndTheLastOneWins()
    {
        // The settings window saves on every toggle without waiting for the previous save.
        var store = new JsonSettingsStore(SettingsPath);
        var settings = new AppSettings();

        var saves = Enumerable.Range(1, 20).Select(minutes =>
        {
            settings.RefreshMinutes = minutes;
            return store.SaveAsync(settings, CancellationToken.None);
        }).ToList();
        await Task.WhenAll(saves);

        var loaded = await store.LoadAsync(CancellationToken.None);
        Assert.Equal(20, loaded.RefreshMinutes);
    }

    [Fact]
    public async Task CorruptFileIsBackedUpAndDefaultsLoad()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(SettingsPath, "{ not json");

        var loaded = await new JsonSettingsStore(SettingsPath).LoadAsync(CancellationToken.None);

        Assert.Equal(new AppSettings().RefreshMinutes, loaded.RefreshMinutes);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(Path.Combine(_dir, "settings.bad.json")));
    }
}

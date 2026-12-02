using System.Text.Json;
using costats.Application.Settings;

namespace costats.Infrastructure.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as <c>%LOCALAPPDATA%\costats\settings.json</c>.
/// Saves run one at a time and replace the file atomically, so quick successive changes in the
/// settings window never interleave and the last one always wins.
/// </summary>
public sealed class JsonSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <param name="path">The settings file; defaults to <c>%LOCALAPPDATA%\costats\settings.json</c>.</param>
    public JsonSettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "costats", "settings.json");
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return new AppSettings();
        }

        try
        {
            await using var stream = File.OpenRead(_path);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
            return settings ?? new AppSettings();
        }
        catch (JsonException)
        {
            BackupCorruptSettings();
            return new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AtomicFile.WriteAsync(
                _path,
                (stream, token) => JsonSerializer.SerializeAsync(stream, settings, SerializerOptions, token),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>Keeps an unreadable file as <c>settings.bad.json</c> before defaults overwrite it.</summary>
    private void BackupCorruptSettings()
    {
        try
        {
            File.Copy(_path, Path.Combine(Path.GetDirectoryName(_path)!, "settings.bad.json"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a backup the defaults still load.
        }
    }
}

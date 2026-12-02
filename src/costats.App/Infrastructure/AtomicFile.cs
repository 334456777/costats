namespace costats.Infrastructure;

/// <summary>
/// Replaces a file in one step: the content is written to a temporary file beside it, which then takes
/// the target's place. A crash mid-write leaves the previous file intact instead of a truncated one.
/// Callers serialize writes to the same path; the temporary file name is fixed so a leftover one is reused.
/// </summary>
internal static class AtomicFile
{
    public static void Write(string path, Action<Stream> write)
    {
        var temp = PrepareTemp(path);
        try
        {
            using (var stream = File.Create(temp))
            {
                write(stream);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public static async Task WriteAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        var temp = PrepareTemp(path);
        try
        {
            await using (var stream = File.Create(temp))
            {
                await write(stream, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static string PrepareTemp(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        return path + ".tmp";
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next write truncates and reuses it.
        }
    }
}

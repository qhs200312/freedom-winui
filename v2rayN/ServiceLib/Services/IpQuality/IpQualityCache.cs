namespace ServiceLib.Services.IpQuality;

/// <summary>IP keyed, bounded JSON cache. No node addresses or credentials are stored here.</summary>
public sealed class IpQualityCache
{
    private sealed record Entry(IpQualityResult Result, DateTimeOffset ExpiresAt);
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly object _sync = new();
    private readonly SemaphoreSlim _writer = new(1);
    private readonly string? _path;

    public IpQualityCache(string? path = null)
    {
        _path = path;
        if (path == null) return;
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: < 4 * 1024 * 1024 })
            {
                var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path));
                foreach (var entry in (entries ?? []).Where(e => e != null).Take(2048))
                {
                    if (entry.ExpiresAt > DateTimeOffset.UtcNow && entry.Result != null)
                        _entries[IpQualityParser.NormalizeIp(entry.Result.Ip)] = entry;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException) { }
    }

    public IpQualityResult? Get(string ip, DateTimeOffset now)
    {
        lock (_sync)
            return _entries.TryGetValue(ip, out var entry) && entry.ExpiresAt > now ? entry.Result : null;
    }

    public async Task PutAsync(IpQualityResult result, DateTimeOffset now)
    {
        lock (_sync)
        {
            foreach (var key in _entries.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToList())
                _entries.Remove(key);
            if (_entries.Count >= 2048)
                _entries.Remove(_entries.MinBy(p => p.Value.ExpiresAt).Key);
            // Unknown responses cool down; inferred and unconfirmed network data are successful fallbacks.
            _entries[result.Ip] = new(result, now + (result.Source.Length > 0 ? TimeSpan.FromDays(3) : TimeSpan.FromMinutes(5)));
        }
        if (_path == null) return;
        await _writer.WaitAsync().ConfigureAwait(false);
        var temp = _path + ".tmp";
        try
        {
            List<Entry> snapshot;
            lock (_sync) snapshot = _entries.Values.ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(snapshot)).ConfigureAwait(false);
            File.Move(temp, _path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logging.SaveLog("IpQuality cache", ex);
        }
        finally
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _writer.Release();
        }
    }
}

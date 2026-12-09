using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace VNotch.Services.Agents;

/// <summary>Writes agents.json atomically: debounced on change, and every 15 s so the app can tell V-Notch is alive.</summary>
internal sealed class AgentsSnapshotWriter : IDisposable
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);
    private readonly string _path;
    private readonly Func<AgentsSnapshot> _build;
    private readonly object _gate = new();
    private readonly Timer _debounce;
    private readonly Timer _heartbeat;
    private volatile bool _disposed;

    public AgentsSnapshotWriter(string path, Func<AgentsSnapshot> build)
    {
        _path = path;
        _build = build;
        _debounce = new Timer(_ => WriteQuietly());
        _heartbeat = new Timer(_ => WriteQuietly(), null, Heartbeat, Heartbeat);
    }

    /// <summary>The agents.json in the local app data folder; VNOTCH_AGENTS_SNAPSHOT moves it (tests).</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("VNOTCH_AGENTS_SNAPSHOT") is { Length: > 0 } path
            ? path
            : Path.Combine(AppPaths.LocalAppDataRoot, "agents.json");

    public static string Serialize(AgentsSnapshot snapshot) => JsonSerializer.Serialize(snapshot, Options);

    public void Poke()
    {
        if (!_disposed) _debounce.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Builds and replaces the file; the old file stays readable until the new one is complete.</summary>
    public void WriteNow()
    {
        lock (_gate)
        {
            string json = Serialize(_build());
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, json);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, _path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
                {
                    Thread.Sleep(15);   // a reader holds the old file for a moment
                }
            }
        }
    }

    private void WriteQuietly()
    {
        if (_disposed) return;
        try { WriteNow(); }
        catch (Exception ex) { Debug.WriteLine($"[Agents] snapshot write failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        _disposed = true;
        _debounce.Dispose();
        _heartbeat.Dispose();
    }
}

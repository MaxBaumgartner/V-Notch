using System.Buffers;
using System.IO;
using System.Text.Json;

namespace VNotch.Services.Orchestra;

/// <summary>Reads complete JSONL records without keeping a handle open across writes or replacements.</summary>
internal sealed class OrchestraJsonLines
{
    private const int MaxLineLength = 16 * 1024 * 1024;
    private long _position;
    private DateTime _created;
    private byte[] _tail = [];

    public void Read(string path, Action reset, Action<JsonElement, long> record, CancellationToken ct = default)
    {
        try
        {
            using var stream = Open(path);
            DateTime created = File.GetCreationTimeUtc(path);
            if (created != _created || stream.Length < _position || !HasPreviousTail(stream))
            {
                Clear(reset);
                _created = created;
            }
            stream.Position = _position;
            ReadRecords(stream, record, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { Clear(reset); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void ReadRecords(FileStream stream, Action<JsonElement, long> record, CancellationToken ct)
    {
        if (stream.Position == stream.Length) return;
        using var line = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        long start = _position;
        long offset = start;
        bool oversized = false;
        try
        {
            int count;
            while ((count = stream.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                var remaining = buffer.AsSpan(0, count);
                while (!remaining.IsEmpty)
                {
                    int newline = remaining.IndexOf((byte)'\n');
                    var segment = newline < 0 ? remaining : remaining[..newline];
                    oversized |= line.Length + segment.Length > MaxLineLength;
                    if (!oversized) line.Write(segment);
                    if (newline < 0) break;

                    long end = offset + count - remaining.Length + newline + 1;
                    if (!oversized && line.Length > 0) Parse(line, record, start);
                    _position = start = end;
                    line.SetLength(0);
                    oversized = false;
                    remaining = remaining[(newline + 1)..];
                }
                offset += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            RememberTail(stream);
        }
    }

    private static void Parse(MemoryStream line, Action<JsonElement, long> record, long start)
    {
        var bytes = line.GetBuffer().AsMemory(0, (int)line.Length);
        if (start == 0 && bytes.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bytes = bytes[3..];
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind == JsonValueKind.Object) record(document.RootElement, start);
        }
        catch (JsonException) { }
    }

    private void Clear(Action reset)
    {
        _position = 0;
        _tail = [];
        reset();
    }

    private bool HasPreviousTail(FileStream stream)
    {
        if (_tail.Length == 0) return true;
        Span<byte> actual = stackalloc byte[_tail.Length];
        stream.Position = _position - _tail.Length;
        return stream.ReadAtLeast(actual, actual.Length, false) == actual.Length &&
            actual.SequenceEqual(_tail);
    }

    private void RememberTail(FileStream stream)
    {
        int length = (int)Math.Min(_position, 64);
        stream.Position = _position - length;
        var tail = new byte[length];
        if (stream.ReadAtLeast(tail, length, false) == length) _tail = tail;
    }

    internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
}

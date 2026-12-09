using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VNotch.Services.Agents;

/// <summary>Model and effort of a Claude session, read from the tail of its transcript.</summary>
internal static partial class ClaudeModelReader
{
    private const int TailBytes = 256 * 1024;

    /// <summary>Model = the last assistant model in the transcript; effort = the last /effort command there, else
    /// effortLevel from settings.json. Missing or unreadable files give null parts.</summary>
    public static (string? Model, string? Effort) Read(string? transcriptPath, string? settingsPath)
    {
        string tail = ReadTail(transcriptPath);
        string? model = LastGroup(ModelPattern(), tail);
        string? effort = LastGroup(EffortPattern(), tail) ?? SettingsEffort(settingsPath);
        return (model, effort);
    }

    private static string ReadTail(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > TailBytes) stream.Seek(-TailBytes, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
    }

    private static string? SettingsEffort(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("effortLevel", out var level) && level.ValueKind == JsonValueKind.String
                ? level.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string? LastGroup(Regex pattern, string text)
    {
        string? last = null;
        foreach (Match match in pattern.Matches(text)) last = match.Groups[1].Value;
        return last;
    }

    [GeneratedRegex("\"model\"\\s*:\\s*\"(claude-[^\"]+)\"")]
    private static partial Regex ModelPattern();

    [GeneratedRegex(@"/effort</command-name>.{0,240}?<command-args>\s*(low|medium|high|xhigh|max)\s*</command-args>", RegexOptions.Singleline)]
    private static partial Regex EffortPattern();
}

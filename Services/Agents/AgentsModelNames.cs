using System.Globalization;
using System.Text.RegularExpressions;

namespace VNotch.Services.Agents;

/// <summary>Short display names: claude-opus-5-5 → Opus 5.5, gpt-6.2-sol → GPT-6.2 Sol.</summary>
internal static partial class AgentsModelNames
{
    public static string? Claude(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var match = ClaudeId().Match(id.Trim());
        return match.Success ? $"{Title(match.Groups["family"].Value)} {Version(match)}" : id.Trim();
    }

    public static string? Codex(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var match = GptId().Match(id.Trim());
        if (!match.Success) return id.Trim();
        string name = match.Groups["name"].Success ? " " + Title(match.Groups["name"].Value) : "";
        return $"GPT-{Version(match)}{name}";
    }

    private static string Version(Match match) =>
        match.Groups["minor"].Success ? $"{match.Groups["major"].Value}.{match.Groups["minor"].Value}" : match.Groups["major"].Value;

    private static string Title(string word) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(word.ToLowerInvariant());

    [GeneratedRegex(@"^claude-(?<family>[a-z]+)-(?<major>\d+)(?:-(?<minor>\d{1,2}))?(?:-\d{8})?(?:\[[^\]]*\])?$", RegexOptions.IgnoreCase)]
    private static partial Regex ClaudeId();

    [GeneratedRegex(@"^gpt-(?<major>\d+)(?:[.-](?<minor>\d+))?(?:-(?<name>[a-z]+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex GptId();
}

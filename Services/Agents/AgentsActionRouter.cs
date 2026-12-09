namespace VNotch.Services.Agents;

/// <summary>Result of an action the Agents app asked for; Error is shown in the app as is.</summary>
internal sealed record AgentsActionResult(int Status, string? Error)
{
    public static AgentsActionResult Ok { get; } = new(200, null);
}

/// <summary>Executes focus, transcript and stop for the Agents app.</summary>
internal interface IAgentsActions
{
    /// <summary>The secret the app reads from agents.json and sends back in X-Agents-Token.</summary>
    string Token { get; }

    Task<AgentsActionResult> RunAsync(string kind, string id);
}

internal static class AgentsActionRouter
{
    public const string Path = "/vnotch/agents/action";
}

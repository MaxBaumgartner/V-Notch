using VNotch.Services.ClaudeCode;

namespace VNotch.Services.Agents;

/// <summary>Remembers when Claude sessions worked during the last 24 hours, for the app's timeline.</summary>
internal sealed class ClaudeSpanRecorder
{
    private static readonly TimeSpan Keep = TimeSpan.FromHours(24);
    private readonly object _gate = new();
    private readonly List<AgentsSpan> _spans = [];

    public void Observe(IEnumerable<ClaudeSession> sessions, DateTimeOffset now)
    {
        var working = sessions.Where(session => session.Status == ClaudeSessionStatus.Working)
            .ToDictionary(session => session.Id, StringComparer.Ordinal);
        lock (_gate)
        {
            for (int i = 0; i < _spans.Count; i++)
                if (_spans[i].To == null && !working.ContainsKey(_spans[i].Id)) _spans[i] = _spans[i] with { To = now };
            foreach (var session in working.Values)
            {
                if (_spans.Any(span => span.Id == session.Id && span.To == null)) continue;
                var from = session.TurnStartedUtc is { } turn ? new DateTimeOffset(DateTime.SpecifyKind(turn, DateTimeKind.Utc)) : now;
                _spans.Add(new AgentsSpan(session.Id, from > now || from < now - Keep ? now : from, null));
            }
        }
    }

    public IReadOnlyList<AgentsSpan> Spans(DateTimeOffset now)
    {
        lock (_gate)
        {
            _spans.RemoveAll(span => span.To is { } end && end < now - Keep);
            return _spans.ToArray();
        }
    }
}

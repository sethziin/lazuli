namespace Lazuli.Diagnostics;

public sealed record DiagnosticLine(long Sequence, DateTimeOffset Time, string Level, string Text, bool Truncated);
public sealed record DiagnosticStatus(string AppVersion, string Channel, int AppProcessId, string SessionId,
    DateTimeOffset StartedAt, int RetainedLines, long LatestSequence);
public sealed record DiagnosticOutput(string SessionId, long FirstAvailableSequence, long LatestSequence,
    long NextCursor, bool HasMore, bool HistoryGap, DiagnosticLine[] Lines);

/// <summary>A bounded copy of messages already displayed by the application. No backend or target access.</summary>
public sealed class DiagnosticStore(string appVersion, string channel)
{
    public const int Capacity = 1000;
    public const int MaxTextLength = 2048;
    public const int MaxPageSize = 100;
    private readonly object _gate = new();
    private readonly Queue<DiagnosticLine> _lines = new();
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private long _sequence;

    public DiagnosticStatus Status
    {
        get
        {
            lock (_gate)
                return new(appVersion, channel, Environment.ProcessId, _sessionId, _startedAt, _lines.Count, _sequence);
        }
    }

    public void Append(string level, string text, DateTimeOffset time)
    {
        ArgumentNullException.ThrowIfNull(text);
        var truncated = text.Length > MaxTextLength;
        if (truncated)
        {
            var length = char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
            text = text[..length];
        }
        lock (_gate)
        {
            _lines.Enqueue(new(++_sequence, time, level, text, truncated));
            while (_lines.Count > Capacity) _lines.Dequeue();
        }
    }

    public DiagnosticOutput ReadOutput(long afterSequence = 0, int limit = MaxPageSize)
    {
        if (afterSequence < 0) throw new ArgumentOutOfRangeException(nameof(afterSequence));
        if (limit is < 1 or > MaxPageSize) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_gate)
        {
            if (afterSequence > _sequence)
                throw new ArgumentException("Cursor is ahead of this session. Start again with afterSequence=0.");
            var first = _lines.TryPeek(out var head) ? head.Sequence : _sequence + 1;
            var lines = _lines.Where(line => line.Sequence > afterSequence).Take(limit).ToArray();
            var next = lines.Length == 0 ? _sequence : lines[^1].Sequence;
            return new(_sessionId, first, _sequence, next, next < _sequence, afterSequence < first - 1, lines);
        }
    }

    public void ClearOutput()
    {
        lock (_gate) _lines.Clear();
    }
}

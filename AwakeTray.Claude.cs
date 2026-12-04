using System.Diagnostics;

internal sealed partial class AwakeTray
{
    private readonly Dictionary<string, PendingClaudeWork> pendingClaude = new(StringComparer.Ordinal);

    private void TrackPendingClaudeWork(HookSignal signal, Process? owner)
    {
        if (signal.Event == "SessionEnd")
        {
            RemovePendingClaudeWork(signal.Session);
            return;
        }

        if (signal.Pending is { } snapshot)
        {
            if (!pendingClaude.TryGetValue(signal.Session, out var work))
                pendingClaude[signal.Session] = work = new PendingClaudeWork();

            if (owner is not null)
            {
                work.Owner?.Dispose();
                work.Owner = owner;
            }
            if (snapshot.Background is not null)
                work.Background = new(snapshot.Background, StringComparer.Ordinal);
            if (snapshot.Monitors is not null)
            {
                // Monitor watches last at most 30 minutes. Refreshing a snapshot
                // must not extend the lifetime of the same watch.
                work.Monitors = snapshot.Monitors.Distinct(StringComparer.Ordinal).ToDictionary(
                    id => id,
                    id => work.Monitors.TryGetValue(id, out var since) ? since : Stopwatch.GetTimestamp(),
                    StringComparer.Ordinal);
            }
            if (snapshot.Scheduled is not null)
                work.Scheduled = new(snapshot.Scheduled, StringComparer.Ordinal);

            if (work.IsEmpty)
                RemovePendingClaudeWork(signal.Session);
        }
        else if (signal.CancelledId is { } id && pendingClaude.TryGetValue(signal.Session, out var work))
        {
            if (signal.Event == "CronDelete")
                work.Scheduled.Remove(id);
            else
            {
                work.Background.Remove(id);
                work.Monitors.Remove(id);
            }
            if (work.IsEmpty)
                RemovePendingClaudeWork(signal.Session);
        }
    }

    private void RemoveExitedClaudeWork()
    {
        foreach (var (session, work) in pendingClaude.ToArray())
        {
            foreach (var (id, since) in work.Monitors.ToArray())
            {
                if (Stopwatch.GetElapsedTime(since) >= TimeSpan.FromMinutes(30))
                    work.Monitors.Remove(id);
            }
            if (work.Owner?.HasExited == true || work.IsEmpty)
                RemovePendingClaudeWork(session);
        }
    }

    private void RemovePendingClaudeWork(string session)
    {
        if (pendingClaude.Remove(session, out var work))
            work.Owner?.Dispose();
    }

    private void ClearPendingClaudeWork()
    {
        foreach (var work in pendingClaude.Values)
            work.Owner?.Dispose();
        pendingClaude.Clear();
    }

    private string PendingStatus(IEnumerable<PendingClaudeWork> work)
    {
        var states = new List<string>();
        if (work.Any(item => item.Monitors.Count > 0))
            states.Add(text.ClaudeMonitoring);
        if (work.Any(item => item.Background.Count > 0))
            states.Add(text.ClaudeBackground);
        if (work.Any(item => item.Scheduled.Count > 0))
            states.Add(text.ClaudeScheduled);
        return string.Join(" · ", states);
    }

    private sealed class PendingClaudeWork
    {
        public Process? Owner { get; set; }
        public HashSet<string> Background { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> Monitors { get; set; } = new(StringComparer.Ordinal);
        public HashSet<string> Scheduled { get; set; } = new(StringComparer.Ordinal);
        public bool IsEmpty => Background.Count == 0 && Monitors.Count == 0 && Scheduled.Count == 0;
    }
}

internal sealed record ClaudePendingSnapshot(string[]? Background, string[]? Monitors, string[]? Scheduled)
{
    public bool IsValid => Valid(Background, 32) && Valid(Monitors, 32) && Valid(Scheduled, 50);

    private static bool Valid(string[]? items, int maximum) =>
        items is null || items.Length <= maximum && items.All(id => id?.Length is > 0 and <= 64);
}

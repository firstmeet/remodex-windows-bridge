namespace RemodexWindows.Models;

public sealed record CodexRuntimeSummary(
    string State,
    string Source,
    string Detail,
    string ActionHint);

namespace SerenaPool;

internal sealed record CallLog(DateTimeOffset At, string Workdir, long Lease, string Status,
    double ElapsedMs, int ReplCalls, Dictionary<string, int>? Tools, Guid? ResponseId);

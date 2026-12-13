namespace KeyPassXCCloudSync;

internal static class CloudScanSchedule
{
    internal static bool IsDue(string cloudId,DateTimeOffset? nextPollUtc,
        DateTimeOffset nowUtc,bool fullSafetyScan,IReadOnlySet<string>? forcedCloudIds)
        =>fullSafetyScan || forcedCloudIds?.Contains(cloudId)==true ||
            nextPollUtc is null || nextPollUtc<=nowUtc;

    // A suspended retry has no scheduled wakeup. Clamp before narrowing to int.
    internal static int PausedPollWaitSeconds(DateTimeOffset? due,DateTimeOffset now)
        =>due is null?1:due==DateTimeOffset.MaxValue?86400:
            (int)Math.Clamp(Math.Ceiling((due.Value-now).TotalSeconds),1,86400);
}

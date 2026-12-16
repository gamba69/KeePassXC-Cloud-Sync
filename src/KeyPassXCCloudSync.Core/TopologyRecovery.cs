namespace KeyPassXCCloudSync;

// Local control-plane recovery only. Never acknowledge an unobserved replica.
internal static class TopologyRecovery
{
    internal static bool HasError(AppState state)=>!string.IsNullOrWhiteSpace(state.TopologyError);
    internal static bool Due(AppState state,DateTimeOffset now)=>HasError(state) &&
        (state.TopologyRetryAfterUtc is null || state.TopologyRetryAfterUtc<=now);
    internal static void Delay(AppState state,int retrySeconds,DateTimeOffset now)
        =>state.TopologyRetryAfterUtc=now.AddSeconds(Math.Clamp(retrySeconds,60,3600));
    internal static void Record(AppState state,string message,int retrySeconds,DateTimeOffset now)
    {
        state.TopologyError=message;
        Delay(state,retrySeconds,now);
    }
    internal static bool CanClear(int configured,int observed,bool writesComplete)
        =>configured>0 && configured==observed && writesComplete;
    internal static void Clear(AppState state)
    {
        state.TopologyError=null;
        state.TopologyRetryAfterUtc=null;
    }
    internal static int WaitSeconds(AppState state,int fallback,DateTimeOffset now)
        =>!HasError(state)?fallback:Math.Min(fallback,state.TopologyRetryAfterUtc is { } next
            ?(int)Math.Clamp(Math.Ceiling((next-now).TotalSeconds),1,3600):1);
}

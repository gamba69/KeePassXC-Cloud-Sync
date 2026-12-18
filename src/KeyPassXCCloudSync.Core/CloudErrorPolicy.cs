using System.Net.Http;
using System.Net.Sockets;

namespace KeyPassXCCloudSync;

// Provider failures are not replication-integrity failures. Never convert a
// transport or credential rejection into SyncSafetyException.
internal enum CloudFailureKind { Safety, Authentication, Configuration, RateLimited, Transient, Unknown }

internal sealed class CloudTransportException(string code,CloudFailureKind kind,string message)
    : Exception(message)
{
    internal string Code {get;}=code;
    internal CloudFailureKind Kind {get;}=kind;
    internal TimeSpan? RetryAfter {get;init;}
    internal string? SuggestedAction {get;init;}
}

internal sealed record CloudFailure(CloudFailureKind Kind,string Code,string SafeMessage,
    TimeSpan? RetryAfter=null,string? SuggestedAction=null)
{
    // Unknown failures and ambiguous writes must fail closed until verified.
    internal bool BlocksPublication=>Kind is CloudFailureKind.Safety or CloudFailureKind.Unknown;
    internal bool WaitsForUser=>Kind is CloudFailureKind.Authentication or CloudFailureKind.Configuration;
}

// All retry metadata is LOCAL state, never written to topology.json, the
// remote device pointers or immutable KDBX history. SchemaVersion stays 2.
internal static class CloudErrorPolicy
{
    internal static bool IsSafetyProblem(ReplicaStatus? status)
        =>status is not null && (status.SafetyBlocked || status.ProblemCode is
            "SAFETY" or "UNKNOWN" or "SAFETY_FAILURE" or "WRITE_OUTCOME_UNKNOWN" or
            "INVALID_RESPONSE" or "CONCURRENT_WRITE" or "TLS_FAILURE" or "LOCAL_IO_FAILURE" or
            "AUTH_REFRESH_FAILED" or "PROTON_VOLUME_FAILED" or "CLI_FAILED" or "PROTON_INTEGRITY" or "PROTON_TLS");

    internal static CloudFailure Classify(string provider,Exception error)
    {
        if(error is CloudTransportException typed)
            return new(typed.Kind,typed.Code,typed.Message,typed.RetryAfter,typed.SuggestedAction);
        if(error is KeePassXC.CloudTransport.CloudOperationException managed)
            return Classify(provider,CloudStoreFactory.Convert(managed));
        if(error is SyncSafetyException)
            return new(CloudFailureKind.Safety,"SAFETY",error.Message);
        // Fallback for host/test exceptions outside the managed provider boundary.
        if(error is HttpRequestException http && http.StatusCode is { } status)
        {
            var n=(int)status;
            if(n is 401 or 403)
                return new(CloudFailureKind.Authentication,"AUTH_REQUIRED",
                    provider+": access denied (HTTP "+n+")");
            if(n==429)
                return new(CloudFailureKind.RateLimited,"RATE_LIMIT",
                    provider+": rate limited (HTTP 429)");
            if(n is 409 or 412 or 423)
                return new(CloudFailureKind.Safety,"SAFETY",
                    provider+": concurrent write or locked object (HTTP "+n+")");
            if(n is 408 or 425 || n>=500 && n<=599)
                return new(CloudFailureKind.Transient,"TEMPORARY",
                    provider+": remote service unavailable (HTTP "+n+")");
            if(n is 400 or 404 or 405)
                return new(CloudFailureKind.Configuration,"CONFIGURATION",
                    provider+": endpoint or request rejected (HTTP "+n+")");
            return new(CloudFailureKind.Unknown,"UNKNOWN",
                provider+": request failed (HTTP "+n+")");
        }
        if(error is UnauthorizedAccessException)
            return new(CloudFailureKind.Configuration,"PERMISSION",
                provider+": local access or credential permission denied");
        // The synthetic filesystem stores model a cloud outage by placing a
        // regular file where the remote root directory should exist. Treat its
        // IOException as an unavailable TEST transport, not as damaged KDBX.
        // Do not generalize this to production providers: local I/O failures
        // may indicate unsafe staging or a genuine on-disk integrity problem.
        if(error is IOException &&
           (provider is "FileSystemTest" or "FileSystemTestNoCas"))
            return new(CloudFailureKind.Transient,"TEMPORARY",
                provider+": isolated test transport unavailable");
        if(error is TimeoutException or TaskCanceledException or SocketException ||
           error is HttpRequestException)
            return new(CloudFailureKind.Transient,"TEMPORARY",
                provider+": temporary transport or CLI failure ("+error.GetType().Name+")");
        return new(CloudFailureKind.Unknown,"UNKNOWN",
            provider+": "+error.GetType().Name);
    }

    internal static bool MayAutoScan(AppState state,string cloudName,string cloudId,
        IReadOnlySet<string>? requested)
    {
        if(requested?.Contains(cloudId)==true)return true;
        return !state.Clouds.TryGetValue(cloudName,out var status) ||
            (!status.RetryPaused && (status.ActivationDeferredUntilUtc is null ||
                status.ActivationDeferredUntilUtc<=DateTimeOffset.UtcNow));
    }

    // A user-confirmed partial activation may postpone only unverified replicas.
    // The ordinary engine must still scan them before publishing any content.
    internal static void DeferUnverifiedActivation(AppState state,IReadOnlyList<CloudOptions> clouds,
        IReadOnlySet<string> excluded,DateTimeOffset now)
    {
        foreach(var cloud in clouds.Where(c=>excluded.Contains(c.CloudId)))
        {
            if(!state.Clouds.TryGetValue(cloud.Name,out var status))
                state.Clouds[cloud.Name]=status=new ReplicaStatus();
            if(IsSafetyProblem(status))
                throw new SyncSafetyException("Cannot defer a cloud with a known safety failure: "+cloud.Name);
            if(status.RetryPaused)continue;
            status.State="OFFLINE";
            status.ProblemCode="TEMPORARY";
            status.Error="Activation preflight did not verify this replica";
            status.SuggestedAction=null;
            status.RecoveryPending=true;
            status.ActivationDeferredUntilUtc=now.AddMinutes(2);
            state.NextCloudPollUtc[cloud.CloudId]=status.ActivationDeferredUntilUtc.Value;
        }
    }

    internal static TimeSpan Backoff(int attempts,int retrySeconds,CloudFailureKind kind)
    {
        var baseline=Math.Max(5,retrySeconds);
        if(kind==CloudFailureKind.RateLimited)baseline=Math.Max(baseline,60);
        var seconds=(long)baseline << Math.Min(10,Math.Max(0,attempts-1));
        return TimeSpan.FromSeconds(Math.Min(3600L,seconds));
    }

    internal static bool RecordFailure(AppState state,CloudOptions cloud,ReplicaStatus status,
        Exception error,int retrySeconds,DateTimeOffset now)
    {
        var classified=Classify(cloud.Provider,error);
        status.SafetyBlocked=IsSafetyProblem(status) || classified.BlocksPublication;
        if(status.SafetyBlocked)status.RecoveryPending=true;
        // A resource-lock deadline is not a network outage or verified replica.
        status.State=classified.Code=="RESOURCE_WAIT_TIMEOUT"?"WAIT_RESOURCE":classified.Kind switch
        {
            CloudFailureKind.Authentication=>"AUTH_ERROR",
            CloudFailureKind.Transient or CloudFailureKind.RateLimited=>"OFFLINE",
            _=>"ERROR"
        };
        status.Error=classified.SafeMessage;
        status.ProblemCode=classified.Code;
        status.SuggestedAction=classified.SuggestedAction;
        status.LastCheckedUtc=now;
        status.FailureSinceUtc??=now;
        status.ConsecutiveFailures=status.ConsecutiveFailures>=1024?1024:
            Math.Max(0,status.ConsecutiveFailures)+1;
        status.RetryPaused=classified.WaitsForUser;
        status.ActivationDeferredUntilUtc=null;
        var delay=Backoff(status.ConsecutiveFailures,retrySeconds,classified.Kind);
        if(classified.RetryAfter is { } serverDelay && serverDelay>delay)delay=serverDelay;
        state.NextCloudPollUtc[cloud.CloudId]=status.RetryPaused || delay>DateTimeOffset.MaxValue-now
            ?DateTimeOffset.MaxValue:now+delay;
        return status.SafetyBlocked;
    }

    internal static void RecordMissingCredentials(AppState state,CloudOptions cloud,
        ReplicaStatus status,DateTimeOffset now)
    {
        status.SafetyBlocked=IsSafetyProblem(status);
        if(status.SafetyBlocked)status.RecoveryPending=true;
        status.State="NEEDS_AUTH";
        status.Error="Cloud credentials are not configured";
        status.ProblemCode="AUTH_REQUIRED";
        status.SuggestedAction=null;
        status.FailureSinceUtc??=now;
        status.LastCheckedUtc=now;
        status.RetryPaused=true;
        status.ActivationDeferredUntilUtc=null;
        state.NextCloudPollUtc[cloud.CloudId]=DateTimeOffset.MaxValue;
    }

    internal static void RecordSuccess(ReplicaStatus status,bool verifiedReplica=true)
    {
        if(!verifiedReplica && IsSafetyProblem(status))
        {
            status.SafetyBlocked=true;status.RecoveryPending=true;
            status.RetryPaused=false;status.ActivationDeferredUntilUtc=null;
            return;
        }
        status.SafetyBlocked=false;
        status.Error=null;
        status.ProblemCode=null;
        status.SuggestedAction=null;
        status.FailureSinceUtc=null;
        status.ConsecutiveFailures=0;
        status.RetryPaused=false;
        status.RecoveryPending=status.SafetyBlocked;
        status.ActivationDeferredUntilUtc=null;
    }

    // Saving repaired OS-backed credentials does not automatically unpause an
    // old NEEDS_AUTH/AUTH_ERROR state. Proton is deliberately excluded: merely
    // locating the CLI does not prove that its external session is authorized.
    internal static bool ResumeAfterCredentialEdit(AppState state,CloudOptions cloud,
        bool credentialsPresent,DateTimeOffset now)
    {
        if(!credentialsPresent || cloud.Provider=="ProtonDrive" ||
           !state.Clouds.TryGetValue(cloud.Name,out var status) ||
           status.State is not ("NEEDS_AUTH" or "AUTH_ERROR"))return false;
        ResumeAfterLogin(state,cloud.Name,cloud.CloudId,now);
        return true;
    }

    // A successful login changes only the LOCAL scheduling state. The cursor,
    // DAG and backups survive; the next cycle is a mandatory full safety sweep.
    internal static void ResumeAfterLogin(AppState state,string cloudName,string cloudId,
        DateTimeOffset now)
    {
        if(!state.Clouds.TryGetValue(cloudName,out var status))
            state.Clouds[cloudName]=status=new ReplicaStatus();
        RecordSuccess(status,verifiedReplica:false);
        status.State="UNKNOWN";
        status.RecoveryPending=true;
        state.NextCloudPollUtc[cloudId]=now;
    }
}

using System.Net;
using System.Text.Json;
using KeyPassXCCloudSync;
using CloudApi = KeePassXC.CloudTransport;

// Deterministic fault matrix: fake exceptions and local state only. No live
// credentials, cloud accounts, KeePassXC secrets or platform-specific APIs.
static void Verify(string label,bool condition)
    =>TestReporter.Check("CloudResilienceTests",label,condition);
static CloudFailure Failure(string provider,Exception ex)
    =>CloudErrorPolicy.Classify(provider,ex);
static HttpRequestException Http(int status)=>new("synthetic status",null,(HttpStatusCode)status);

foreach(var (code,kind,action,expectedPublicationBlocked) in new[]
{
    ("DNS_FAILURE",CloudApi.CloudFailureKind.Transient,CloudApi.CloudRecoveryAction.CheckNetwork,false),
    ("AUTH_REFRESH_FAILED",CloudApi.CloudFailureKind.Unknown,CloudApi.CloudRecoveryAction.InspectDiagnostics,true),
    ("AUTH_REQUIRED",CloudApi.CloudFailureKind.Authentication,CloudApi.CloudRecoveryAction.Authenticate,false),
    ("TLS_FAILURE",CloudApi.CloudFailureKind.Safety,CloudApi.CloudRecoveryAction.CheckConfiguration,true),
    ("CLI_FAILED",CloudApi.CloudFailureKind.Unknown,CloudApi.CloudRecoveryAction.InspectDiagnostics,true),
    ("CLI_MISSING",CloudApi.CloudFailureKind.Configuration,CloudApi.CloudRecoveryAction.UpdateDependency,false),
    ("CONCURRENT_WRITE",CloudApi.CloudFailureKind.ConcurrentWrite,CloudApi.CloudRecoveryAction.ResolveConflict,true)
})
{
    var error=new CloudApi.CloudOperationException(new(code,kind,action,"safe diagnostic"));
    var mapped=Failure("ProtonDrive",error);
    Verify("Managed issue: "+code,mapped.Code==code && mapped.SafeMessage=="safe diagnostic" &&
        mapped.SuggestedAction==action.ToString() && mapped.BlocksPublication==expectedPublicationBlocked);
}
var ambiguous=new CloudApi.CloudOperationException(new("WRITE_OUTCOME_UNKNOWN",CloudApi.CloudFailureKind.Transient,
    CloudApi.CloudRecoveryAction.VerifyWriteOutcome,"write uncertain",WriteOutcomeUnknown:true));
Verify("ambiguous write fails closed regardless of underlying category",Failure("ProtonDrive",ambiguous).BlocksPublication);
var blockedCloud=TestCloud("ProtonDrive","Uncertain");
var blockedState=new AppState();var blockedStatus=new ReplicaStatus();
blockedState.Clouds[blockedCloud.Name]=blockedStatus;
var nowBlocked=DateTimeOffset.UtcNow;
CloudErrorPolicy.RecordFailure(blockedState,blockedCloud,blockedStatus,ambiguous,60,nowBlocked);
CloudErrorPolicy.RecordFailure(blockedState,blockedCloud,blockedStatus,Http(503),60,nowBlocked);
Verify("transient error does not erase uncertain write",blockedStatus.SafetyBlocked && blockedStatus.RecoveryPending);
CloudErrorPolicy.ResumeAfterLogin(blockedState,blockedCloud.Name,blockedCloud.CloudId,nowBlocked);
Verify("successful login is not replica verification",blockedStatus.SafetyBlocked);
CloudErrorPolicy.RecordSuccess(blockedStatus);
Verify("successful replica verification clears safety marker",!blockedStatus.SafetyBlocked);
var limited=new CloudApi.CloudOperationException(new("RATE_LIMITED",CloudApi.CloudFailureKind.RateLimited,
    CloudApi.CloudRecoveryAction.Wait,"rate limited",RetryAfter:TimeSpan.FromMinutes(17)));
CloudErrorPolicy.RecordFailure(blockedState,blockedCloud,blockedStatus,limited,5,nowBlocked);
Verify("server retry delay retained",blockedState.NextCloudPollUtc[blockedCloud.CloudId]>=nowBlocked.AddMinutes(17));
var topologyRetry=new AppState{TopologyError="old failure"};
var retryNow=DateTimeOffset.UtcNow;
Verify("persisted topology error without deadline retries",TopologyRecovery.Due(topologyRetry,retryNow));
TopologyRecovery.Record(topologyRetry,"new failure",5,retryNow);
Verify("topology retry is throttled",!TopologyRecovery.Due(topologyRetry,retryNow.AddSeconds(59)) &&
    TopologyRecovery.Due(topologyRetry,retryNow.AddSeconds(60)));
Verify("topology retry does not accept partial observations or writes",
    !TopologyRecovery.CanClear(4,3,true) && !TopologyRecovery.CanClear(4,4,false) &&
    TopologyRecovery.CanClear(4,4,true));
TopologyRecovery.Clear(topologyRetry);
Verify("verified topology clears error and deadline",topologyRetry.TopologyError is null &&
    topologyRetry.TopologyRetryAfterUtc is null);

var retentionCloud=TestCloud("WebDAV","Retention fixture");
var retentionState=new AppState{Result="SYNCED",LocalVersionId="retained-head"};
retentionState.Clouds[retentionCloud.Name]=new ReplicaStatus{State="SYNCED",CurrentVersionId=retentionState.LocalVersionId};
Verify("retention maintenance allowed only for a confirmed replica",
    V2Engine.CleanupWindowDue([retentionCloud],retentionState,retryNow));
retentionState.V2Cursors[retentionCloud.CloudId]=new V2CloudCursor{LastCleanupUtc=retryNow};
Verify("retention maintenance is limited to daily cycles",
    !V2Engine.CleanupWindowDue([retentionCloud],retentionState,retryNow.AddHours(23)) &&
    V2Engine.CleanupWindowDue([retentionCloud],retentionState,retryNow.AddHours(24)));
retentionState.TopologyError="unresolved";
Verify("retention maintenance blocked by topology error",
    !V2Engine.CleanupWindowDue([retentionCloud],retentionState,retryNow.AddHours(24)));
retentionState.TopologyError=null;
retentionState.Clouds[retentionCloud.Name].State="BEHIND";
Verify("retention maintenance blocked by unconfirmed replica",
    !V2Engine.CleanupWindowDue([retentionCloud],retentionState,retryNow.AddHours(24)));

foreach(var (provider,code,expected) in new (string,int,CloudFailureKind)[]
{
    ("GoogleDrive",401,CloudFailureKind.Authentication),
    ("WebDAV",401,CloudFailureKind.Authentication),
    ("WebDAV",403,CloudFailureKind.Authentication),
    ("S3",403,CloudFailureKind.Authentication),
    ("CloudflareR2",403,CloudFailureKind.Authentication),
    ("GoogleDrive",429,CloudFailureKind.RateLimited),
    ("S3",408,CloudFailureKind.Transient),
    ("CloudflareR2",500,CloudFailureKind.Transient),
    ("WebDAV",503,CloudFailureKind.Transient),
    ("S3",400,CloudFailureKind.Configuration),
    ("WebDAV",404,CloudFailureKind.Configuration),
    ("S3",409,CloudFailureKind.Safety),
    ("WebDAV",412,CloudFailureKind.Safety),
    ("WebDAV",423,CloudFailureKind.Safety)
})
    Verify(provider+" HTTP "+code+" classification",
        Failure(provider,Http(code)).Kind==expected);

foreach(var (provider,error,expected) in new (string,Exception,CloudFailureKind)[]
{
    ("GoogleDrive",new TimeoutException(),CloudFailureKind.Transient),
    ("GoogleDrive",new HttpRequestException(),CloudFailureKind.Transient),
    ("WebDAV",new System.Net.Sockets.SocketException(),CloudFailureKind.Transient),
    ("ProtonDrive",new IOException("Proton Drive CLI exit 1"),CloudFailureKind.Unknown),
    ("ProtonDrive",new FileNotFoundException(),CloudFailureKind.Unknown),
    ("FileSystemTest",new IOException("synthetic blocked root"),CloudFailureKind.Transient),
    ("FileSystemTestNoCas",new IOException("synthetic blocked root"),CloudFailureKind.Transient),
    ("WebDAV",new IOException("unclassified local staging failure"),CloudFailureKind.Unknown),
    ("ProtonDrive",new SyncSafetyException("Corrupt version graph"),CloudFailureKind.Safety),
    ("S3",new SyncSafetyException("Different VaultId"),CloudFailureKind.Safety),
    ("GoogleDrive",new CloudTransportException("OAUTH_INVALID_GRANT",CloudFailureKind.Authentication,"expired"),CloudFailureKind.Authentication)
})
    Verify(provider+" "+error.GetType().Name+" classification",
        Failure(provider,error).Kind==expected);

Verify("isolated filesystem outage never blocks peer publication",
    !Failure("FileSystemTest",new IOException("blocked root")).BlocksPublication &&
    !Failure("FileSystemTestNoCas",new IOException("blocked root")).BlocksPublication);
Verify("unclassified production local I/O remains fail closed",
    Failure("S3",new IOException("unclassified local write")).BlocksPublication);

// Exercise the public managed connection using a fake HTTP handler only.
var oauthOptions=new CloudApi.CloudConnectionOptions
{
    Provider=CloudApi.CloudProvider.GoogleDrive,GoogleClientId="synthetic-client",
    GoogleRefreshTokenTarget="test/refresh",GoogleExpectedAccount="test@example.invalid"
};
foreach(var (code,body,kind) in new[]
{
    (HttpStatusCode.BadRequest,"""{"error":"invalid_grant"}""",CloudFailureKind.Authentication),
    (HttpStatusCode.BadRequest,"""{"error":"invalid_client"}""",CloudFailureKind.Configuration),
    (HttpStatusCode.TooManyRequests,"{}",CloudFailureKind.RateLimited),
    (HttpStatusCode.ServiceUnavailable,"{}",CloudFailureKind.Transient)
})
{
    await using var connection=CloudApi.CloudTransportFactory.Create(oauthOptions,
        new CloudApi.CloudTransportServices{Secrets=new OAuthSecrets(),HttpHandler=new OAuthHttpHandler(code,body)},
        new CloudApi.CloudExecutionPolicy{MaxReadAttempts=1});
    var status=await connection.CheckAsync();
    Verify("Managed OAuth exchange rejects "+code,status.Issue is not null);
    var mapped=CloudStoreFactory.Convert(new CloudApi.CloudOperationException(status.Issue!));
    Verify("Managed OAuth classification "+code,mapped.Kind==kind);
    Verify("Managed OAuth diagnostics do not expose token",!mapped.Message.Contains("SYNTHETIC_ONLY",StringComparison.Ordinal));
}
await using(var connection=CloudApi.CloudTransportFactory.Create(oauthOptions,
    new CloudApi.CloudTransportServices{Secrets=new OAuthSecrets(),HttpHandler=new OAuthHttpHandler(HttpStatusCode.OK,
        """{"access_token":"FAKE","expires_in":3600}""")}))
{
    var status=await connection.CheckAsync();
    Verify("Managed OAuth refresh verifies account",status.Availability==CloudApi.CloudAvailability.Available &&
        status.Authentication==CloudApi.CloudAuthenticationState.Authenticated);
}
Verify("Package concurrent writes block publication",
    CloudStoreFactory.Convert(new CloudApi.CloudTransportException(
        "CONCURRENT_WRITE",CloudApi.CloudFailureKind.ConcurrentWrite,"modified"))
        .Kind==CloudFailureKind.Safety);
Verify("Package unknown failures remain unsafe",
    CloudStoreFactory.Convert(new CloudApi.CloudTransportException(
        "UNKNOWN",CloudApi.CloudFailureKind.Unknown,"unknown"))
        .Kind==CloudFailureKind.Unknown);

Verify("startup preflight tolerates invalid OAuth token",
    PreflightAvailability.IsTemporary(TestCloud("GoogleDrive","OAuth"),expiredOauth()));
Verify("startup preflight tolerates provider rate limit",
    PreflightAvailability.IsTemporary(TestCloud("CloudflareR2","R2"),Http(429)));
Verify("startup preflight refuses corrupt remote metadata",
    !PreflightAvailability.IsTemporary(TestCloud("WebDAV","Damaged"),
        new SyncSafetyException("Damaged remote topology")));
Verify("unknown transport errors fail closed",
    Failure("GoogleDrive",new InvalidOperationException("unexpected JSON structure")).BlocksPublication);
Verify("unclassified startup failures fail closed",
    !PreflightAvailability.IsTemporary(TestCloud("GoogleDrive","Unknown"),
        new InvalidOperationException("unclassified data")));
Verify("local access failures are configuration not global safety",
    Failure("S3",new UnauthorizedAccessException()).Kind==CloudFailureKind.Configuration);

// A paused retry is not evidence of a verified replica. Only an existing
// authorization/configuration pause can avoid network I/O during activation.
Verify("preflight skips paused authorization",
    PreflightAvailability.ShouldSkipPaused(new ReplicaStatus{State="AUTH_ERROR",RetryPaused=true,ProblemCode="AUTH_REQUIRED"}));
Verify("preflight skips missing credentials",
    PreflightAvailability.ShouldSkipPaused(new ReplicaStatus{State="NEEDS_AUTH",RetryPaused=true,ProblemCode="AUTH_REQUIRED"}));
Verify("preflight skips paused configuration failure",
    PreflightAvailability.ShouldSkipPaused(new ReplicaStatus{State="ERROR",RetryPaused=true,ProblemCode="CONFIGURATION"}));
Verify("preflight rechecks recovered authorization",
    !PreflightAvailability.ShouldSkipPaused(new ReplicaStatus{State="UNKNOWN",RetryPaused=false,RecoveryPending=true}));
Verify("preflight does not hide a safety or unknown failure",
    !PreflightAvailability.ShouldSkipPaused(new ReplicaStatus{State="ERROR",RetryPaused=true,ProblemCode="SAFETY"}) &&
    !PreflightAvailability.ShouldSkipPaused(new ReplicaStatus{State="ERROR",RetryPaused=true,ProblemCode="UNKNOWN"}));
Verify("preflight checks ordinary offline and new replicas",
    !PreflightAvailability.ShouldSkipPaused(new ReplicaStatus{State="OFFLINE",RetryPaused=false}) &&
    !PreflightAvailability.ShouldSkipPaused(null));

// Content reuse is scoped to a single activation and requires a strong ETag.
var activationCache=new PreflightContentCache();
var strongObject=new PreflightObject("versions/a.json",DateTimeOffset.UtcNow,4,"\"v1\"",true);
var weakObject=strongObject with {Strong=false};
activationCache.SaveJson("a",strongObject,[1,2,3,4]);
Verify("activation cache reuses only matching strong content revision",
    activationCache.TryJson("a",strongObject,out var cachedJson) && cachedJson!.SequenceEqual(new byte[]{1,2,3,4}) &&
    !activationCache.TryJson("a",weakObject,out _) &&
    !activationCache.TryJson("b",strongObject,out _) &&
    !activationCache.TryJson("a",strongObject with {Revision="\"v2\""},out _));
activationCache.SaveHash("a",weakObject,"untrusted");
Verify("weak validator cannot cache KDBX hash",!activationCache.TryHash("a",weakObject,out _));
Verify("fresh inventory detects changed, missing and added metadata",
    PreflightReadSession.SameInventory([strongObject],[strongObject]) &&
    !PreflightReadSession.SameInventory([strongObject],[strongObject with {Revision="\"v2\""}]) &&
    !PreflightReadSession.SameInventory([strongObject],[]) &&
    !PreflightReadSession.SameInventory([],[strongObject]));
var slowCloud=TestCloud("ProtonDrive","Deferred");
var deferState=new AppState();
var excludedIds=new HashSet<string>(StringComparer.Ordinal){slowCloud.CloudId};
var deferNow=DateTimeOffset.UtcNow;
CloudErrorPolicy.DeferUnverifiedActivation(deferState,[slowCloud],excludedIds,deferNow);
Verify("deferred activation does not acknowledge content and allows explicit retry",
    deferState.Clouds[slowCloud.Name] is {RecoveryPending:true,RetryPaused:false,CurrentVersionId:null} &&
    !CloudErrorPolicy.MayAutoScan(deferState,slowCloud.Name,slowCloud.CloudId,null) &&
    CloudErrorPolicy.MayAutoScan(deferState,slowCloud.Name,slowCloud.CloudId,excludedIds));
CloudErrorPolicy.ResumeAfterLogin(deferState,slowCloud.Name,slowCloud.CloudId,deferNow);
Verify("credential repair releases activation deferral and requires recovery scan",
    deferState.Clouds[slowCloud.Name] is {ActivationDeferredUntilUtc:null,RecoveryPending:true} &&
    CloudErrorPolicy.MayAutoScan(deferState,slowCloud.Name,slowCloud.CloudId,null));
var pausedCloud=TestCloud("WebDAV","PausedActivation");
var pausedStatus=new ReplicaStatus{State="AUTH_ERROR",RetryPaused=true,ProblemCode="AUTH_REQUIRED"};
deferState.Clouds[pausedCloud.Name]=pausedStatus;
CloudErrorPolicy.DeferUnverifiedActivation(deferState,[pausedCloud],
    new HashSet<string>(StringComparer.Ordinal){pausedCloud.CloudId},deferNow);
Verify("partial activation preserves authorization pause",pausedStatus is {RetryPaused:true,ActivationDeferredUntilUtc:null});
Verify("per-cloud activation budget leaves time for overall completion",
    PreflightAvailability.CloudBudget(slowCloud)<=TimeSpan.FromSeconds(90));
var unsafeDeferral=false;
deferState.Clouds[slowCloud.Name].ProblemCode="SAFETY";
try{CloudErrorPolicy.DeferUnverifiedActivation(deferState,[slowCloud],excludedIds,deferNow);}
catch(SyncSafetyException){unsafeDeferral=true;}
Verify("known integrity failure cannot be deferred",unsafeDeferral);

// Manual review is not a safe automatic activation. Require actual distinct
// preserved heads, a local head, all providers verified and an acyclic graph.
var reviewRemote=Guid.NewGuid().ToString("N");
var reviewMissing=Guid.NewGuid().ToString("N");
var reviewLocal=ActivationConflictPlan.PendingLocalId;
var reviewNodes=new Dictionary<string,SyncPreflight.Node>(StringComparer.Ordinal)
{
    [reviewRemote]=new([reviewMissing],new string('a',64)),
    [reviewLocal]=new([],new string('b',64))
};
string[] reviewHeads=[reviewRemote,reviewLocal];
Verify("unproven local and cloud ancestry remains blocked for automatic activation",
    SyncPreflight.ClassifyCandidates(reviewHeads,reviewNodes)==PreflightOutcome.Undetermined);
Verify("verified uncertain branches can be prepared for manual review",
    ActivationConflictPlan.CanPrepare(reviewHeads,reviewLocal,reviewNodes,0,false) &&
    SyncPreflight.ValidReviewGraph(reviewHeads,reviewNodes));
Verify("manual review refuses incomplete cloud checks",
    !ActivationConflictPlan.CanPrepare(reviewHeads,reviewLocal,reviewNodes,1,false));
Verify("manual review refuses unregistered external branches",
    !ActivationConflictPlan.CanPrepare([reviewLocal,"external:x"],reviewLocal,reviewNodes,0,false));
Verify("manual review refuses known cycles",
    !ActivationConflictPlan.CanPrepare(reviewHeads,reviewLocal,reviewNodes,0,true) &&
    !SyncPreflight.ValidReviewGraph(reviewHeads,new Dictionary<string,SyncPreflight.Node>(StringComparer.Ordinal)
        {[reviewRemote]=new([reviewLocal],new string('a',64)),[reviewLocal]=new([reviewRemote],new string('b',64))}));
Verify("manual review rejects a graph with an unrepresented head",
    !SyncPreflight.ValidReviewGraph(reviewHeads,new Dictionary<string,SyncPreflight.Node>(reviewNodes,StringComparer.Ordinal)
        {[Guid.NewGuid().ToString("N")]=new([],new string('c',64))}));

var reviewTestRoot=Path.Combine(Path.GetTempPath(),"kps-activation-review-"+Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(reviewTestRoot);
    var cfgReview=new AppOptions
    {
        ConfigPath=Path.Combine(reviewTestRoot,"test.ini"),LocalFile=Path.Combine(reviewTestRoot,"local.kdbx"),
        StateFile=Path.Combine(reviewTestRoot,"state.json"),DataDirectory=reviewTestRoot,Clouds=[],
        TrayEnabled=false,SyncEnabled=false,PollSeconds=60,StatsPublishMinutes=60,DebounceMs=0,StableMs=0,
        RetrySeconds=60,NotifyAfterMinutes=5,BackupCopies=10,BackupDays=30,BackupOnStartup=false,
        StartupBackupKeep=3,LogLevel="Info",LogSizeMB=1,LogFiles=1
    };
    V2TestFixtures.FileBytes(cfgReview.LocalFile,"local pending changes");
    var localBeforeReview=Hashes.Sha256(cfgReview.LocalFile);
    var reviewState=new AppState{VaultId=Guid.NewGuid().ToString("N"),LocalVersionId=Guid.NewGuid().ToString("N")};
    SyncStorage.SaveState(cfgReview.StateFile,reviewState);
    var cloudBackup=Path.Combine(reviewTestRoot,"backup",reviewRemote+".kdbx");
    V2TestFixtures.FileBytes(cloudBackup,"remote verified changes");
    var reviewVersion=new VersionInfo{VersionId=reviewRemote,VaultId=reviewState.VaultId!,
        Sha256=Hashes.Sha256(cloudBackup),Size=new FileInfo(cloudBackup).Length,
        Parents=[reviewMissing],BackupName=reviewRemote+".kdbx",InstallationId=reviewState.InstallationId,
        Source="local",CreatedUtc=DateTimeOffset.UtcNow};
    var reviewPlan=new ActivationConflictPlan(reviewState.VaultId!,reviewState.LocalVersionId,reviewLocal,
        localBeforeReview,[reviewVersion],[new(reviewLocal,localBeforeReview,[]),new(reviewRemote,reviewVersion.Sha256,[])]);
    var extraHistory=Path.Combine(reviewTestRoot,"history",Guid.NewGuid().ToString("N")+".json");
    SyncStorage.SaveJsonAtomic(extraHistory,reviewVersion,SyncJson.Default.VersionInfo);
    bool changedHistoryBlocked=false;
    try{await reviewPlan.PrepareAsync(cfgReview,CancellationToken.None);}
    catch(SyncSafetyException){changedHistoryBlocked=true;}
    Verify("review snapshot refuses newly added local history without enabling sync",
        changedHistoryBlocked && !SyncStorage.LoadState(cfgReview.StateFile).ActivationReviewPending &&
        Hashes.Sha256(cfgReview.LocalFile)==localBeforeReview);
    File.Delete(extraHistory);
    await reviewPlan.PrepareAsync(cfgReview,CancellationToken.None);
    var stagedReview=SyncStorage.LoadState(cfgReview.StateFile);
    Verify("manual review preserves both originals without replacing local working KDBX",
        stagedReview.ActivationReviewPending && stagedReview.Conflict && stagedReview.ConflictVersionIds.Length==2 &&
        Hashes.Sha256(cfgReview.LocalFile)==localBeforeReview &&
        ActiveConflictFiles.Read(reviewTestRoot,stagedReview).All(x=>x.Ready));
    var originalLocalId=stagedReview.LocalVersionId!;
    var originalLocal=Path.Combine(reviewTestRoot,"conflicts",originalLocalId+".kdbx");
    Verify("manual review registers exact original bytes",Hashes.Sha256(originalLocal)==localBeforeReview &&
        Hashes.Sha256(Path.Combine(reviewTestRoot,"conflicts",reviewRemote+".kdbx"))==reviewVersion.Sha256);
    var mergedCandidate=Path.Combine(reviewTestRoot,"merged.kdbx");
    V2TestFixtures.FileBytes(mergedCandidate,"manually merged result");
    V2TestFixtures.FileBytes(cfgReview.LocalFile,"new local edit during manual review");
    var laterEdit=Hashes.Sha256(cfgReview.LocalFile);
    bool blockedReview=false;
    try{await new V2Engine(cfgReview,new SyncLog(cfgReview)).AcceptMergeAsync(mergedCandidate,true,CancellationToken.None);}
    catch(SyncSafetyException){blockedReview=true;}
    Verify("new local edits cannot be overwritten by a stale review",
        blockedReview && Hashes.Sha256(cfgReview.LocalFile)==laterEdit &&
        SyncStorage.LoadState(cfgReview.StateFile).ActivationReviewPending);
    File.Copy(originalLocal,cfgReview.LocalFile,true);
    await new V2Engine(cfgReview,new SyncLog(cfgReview)).AcceptMergeAsync(mergedCandidate,true,CancellationToken.None);
    var mergedReview=SyncStorage.LoadState(cfgReview.StateFile);
    var mergedMetadata=JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(reviewTestRoot,"history",
        mergedReview.LocalVersionId+".json")),SyncJson.Default.VersionInfo)!;
    Verify("confirmed merge clears review but retains both parent versions",
        !mergedReview.ActivationReviewPending && !mergedReview.Conflict &&
        mergedMetadata.Parents.Contains(originalLocalId) && mergedMetadata.Parents.Contains(reviewRemote) &&
        Hashes.Sha256(cfgReview.LocalFile)==Hashes.Sha256(mergedCandidate) && File.Exists(originalLocal));
}
finally{Directory.Delete(reviewTestRoot,true);}

// A reverse walk through a deliberately pruned ancestor must not veto
// a positively proven current head. These synthetic graphs exercise the
// same classifier used by the read-only preflight, without real vaults.
static Dictionary<string,SyncPreflight.Node> PreflightGraph(params (string Id,string[] Parents)[] versions)
    =>versions.ToDictionary(v=>v.Id,v=>new SyncPreflight.Node(v.Parents,"same-hash"),StringComparer.Ordinal);

var prunedChain=PreflightGraph(("A",["pruned"]),("B",["A"]),("C",["B"]));
Verify("preflight permits proven head with pruned older ancestry",
    SyncPreflight.ClassifyCandidates(["A","B","C","B"],prunedChain)==PreflightOutcome.NoConflict);
Verify("preflight proven head is independent of candidate order",
    SyncPreflight.ClassifyCandidates(["C","A","B"],prunedChain)==PreflightOutcome.NoConflict);
Verify("preflight permits one verified candidate after pruning",
    SyncPreflight.ClassifyCandidates(["A"],prunedChain)==PreflightOutcome.NoConflict);
Verify("preflight permits a merged head despite unknown relations between its ancestors",
    SyncPreflight.ClassifyCandidates(["A","B","M"],
        PreflightGraph(("A",["pruned"]),("B",["pruned"]),("M",["A","B"])))==PreflightOutcome.NoConflict);
Verify("preflight refuses to infer ancestry across a missing intermediate",
    SyncPreflight.ClassifyCandidates(["A","C"],
        PreflightGraph(("A",[]),("C",["missing"])))==PreflightOutcome.Undetermined);
Verify("preflight preserves ambiguity for two unresolved pruned branches",
    SyncPreflight.ClassifyCandidates(["A","B"],
        PreflightGraph(("A",["pruned"]),("B",["pruned"])))==PreflightOutcome.Undetermined);
Verify("preflight preserves a proven conflict even with identical hashes",
    SyncPreflight.ClassifyCandidates(["A","B"],
        PreflightGraph(("A",[]),("B",[])))==PreflightOutcome.Conflict);
Verify("preflight refuses a known cycle even when there is a single candidate head",
    SyncPreflight.ClassifyCandidates(["H"],
        PreflightGraph(("A",["B"]),("B",["A"]),("H",["A"])))==PreflightOutcome.Undetermined);
Verify("preflight refuses an absent candidate",
    SyncPreflight.ClassifyCandidates(["missing"],prunedChain)==PreflightOutcome.Undetermined);


foreach(var provider in new[]{"GoogleDrive","ProtonDrive","WebDAV","S3","CloudflareR2"})
{
    var safety=Failure(provider,new SyncSafetyException("Different vault identities"));
    Verify(provider+" refuses foreign vault",safety.BlocksPublication);
    var auth=Failure(provider,Http(401));
    Verify(provider+" authorization never stops other clouds",!auth.BlocksPublication && auth.WaitsForUser);
    var disconnected=Failure(provider,new TimeoutException());
    Verify(provider+" offline never stops other clouds",!disconnected.BlocksPublication && !disconnected.WaitsForUser);
}

var utc=new DateTimeOffset(2026,11,14,12,0,0,TimeSpan.Zero);
foreach(var (n,minimum,maximum) in new[]{(1,60,60),(2,120,120),(3,240,240),(1000,3600,3600)})
{
    var duration=CloudErrorPolicy.Backoff(n,60,CloudFailureKind.Transient);
    Verify("exponential retry attempt "+n,duration.TotalSeconds>=minimum && duration.TotalSeconds<=maximum);
}
Verify("retry floor",CloudErrorPolicy.Backoff(1,1,CloudFailureKind.Transient)==TimeSpan.FromSeconds(5));
Verify("rate limit floor",CloudErrorPolicy.Backoff(1,1,CloudFailureKind.RateLimited)==TimeSpan.FromSeconds(60));
Verify("retry is capped",CloudErrorPolicy.Backoff(1024,3600,CloudFailureKind.Transient)==TimeSpan.FromHours(1));

// Exercise durable state changes through the exact production policy.
var state=new AppState();
var replica=new ReplicaStatus();
var cloud=TestCloud("GoogleDrive","Google");
state.Clouds[cloud.Name]=replica;
var expired=expiredOauth();
Verify("first invalid grant is not global safety",!CloudErrorPolicy.RecordFailure(state,cloud,replica,expired,60,utc));
Verify("invalid grant pauses polling",replica.State=="AUTH_ERROR" && replica.RetryPaused &&
    state.NextCloudPollUtc[cloud.CloudId]==DateTimeOffset.MaxValue && replica.ConsecutiveFailures==1);
Verify("paused provider excluded from automatic full sweep",
    !CloudErrorPolicy.MayAutoScan(state,cloud.Name,cloud.CloudId,null));
Verify("manual request overrides paused provider",
    CloudErrorPolicy.MayAutoScan(state,cloud.Name,cloud.CloudId,new HashSet<string>{cloud.CloudId}));
var secondary=TestCloud("WebDAV","Other");
Verify("peer remains eligible for scan",CloudErrorPolicy.MayAutoScan(state,secondary.Name,secondary.CloudId,null));
var unconfigured=new AppState();
var missingStatus=new ReplicaStatus();
CloudErrorPolicy.RecordMissingCredentials(unconfigured,secondary,missingStatus,utc);
Verify("missing credentials are terminal without a request",missingStatus.State=="NEEDS_AUTH" &&
    missingStatus.RetryPaused && unconfigured.NextCloudPollUtc[secondary.CloudId]==DateTimeOffset.MaxValue);
Verify("manual check is allowed after credentials are repaired",CloudErrorPolicy.MayAutoScan(
    unconfigured,secondary.Name,secondary.CloudId,new HashSet<string>{secondary.CloudId}));

// The JSON schema is 2 and existing version/pointer identities are untouched.
state.VaultId=Guid.NewGuid().ToString("N");
state.LocalVersionId=Guid.NewGuid().ToString("N");
state.V2Cursors[cloud.CloudId]=new V2CloudCursor{WorkingRevision="opaque-old-etag"};
var serialized=JsonSerializer.Serialize(state,SyncJson.Default.AppState);
var roundTrip=JsonSerializer.Deserialize(serialized,SyncJson.Default.AppState)!;
Verify("local retry state survives restart",roundTrip.Clouds[cloud.Name].RetryPaused &&
    roundTrip.Clouds[cloud.Name].ConsecutiveFailures==1);
Verify("schema 2 and history cursor remain unchanged",roundTrip.SchemaVersion==2 &&
    roundTrip.VaultId==state.VaultId && roundTrip.LocalVersionId==state.LocalVersionId &&
    roundTrip.V2Cursors[cloud.CloudId].WorkingRevision=="opaque-old-etag");
CloudErrorPolicy.ResumeAfterLogin(roundTrip,cloud.Name,cloud.CloudId,utc.AddHours(2));
Verify("login clears pause and immediately schedules retry",!roundTrip.Clouds[cloud.Name].RetryPaused &&
    roundTrip.Clouds[cloud.Name].State=="UNKNOWN" &&
    roundTrip.NextCloudPollUtc[cloud.CloudId]==utc.AddHours(2));
Verify("login forces full safety reconciliation",roundTrip.Clouds[cloud.Name].RecoveryPending &&
    roundTrip.V2Cursors[cloud.CloudId].WorkingRevision=="opaque-old-etag");
var credentialsChanged=new AppState();
var blocked=new ReplicaStatus();
credentialsChanged.Clouds[cloud.Name]=blocked;
CloudErrorPolicy.RecordFailure(credentialsChanged,cloud,blocked,expired,60,utc);
Verify("credential edit without saved credential keeps the error",
    !CloudErrorPolicy.ResumeAfterCredentialEdit(credentialsChanged,cloud,false,utc.AddMinutes(1)) &&
    blocked.State=="AUTH_ERROR" && blocked.RetryPaused);
Verify("Google credential edit clears stale auth pause without discarding identity",
    CloudErrorPolicy.ResumeAfterCredentialEdit(credentialsChanged,cloud,true,utc.AddMinutes(2)) &&
    blocked.State=="UNKNOWN" && blocked.RecoveryPending && !blocked.RetryPaused &&
    credentialsChanged.NextCloudPollUtc[cloud.CloudId]==utc.AddMinutes(2));
Verify("credential-edit retry does not clear non-auth failures",
    !CloudErrorPolicy.ResumeAfterCredentialEdit(credentialsChanged,cloud,true,utc.AddMinutes(3)));
var protonCloud=TestCloud("ProtonDrive","Proton");
var protonStatus=new ReplicaStatus{State="NEEDS_AUTH",RetryPaused=true};
credentialsChanged.Clouds[protonCloud.Name]=protonStatus;
Verify("a Proton CLI executable alone cannot prove a logged-in session",
    !CloudErrorPolicy.ResumeAfterCredentialEdit(credentialsChanged,protonCloud,true,utc.AddMinutes(4)) &&
    protonStatus.State=="NEEDS_AUTH" && protonStatus.RetryPaused);
CloudErrorPolicy.RecordSuccess(roundTrip.Clouds[cloud.Name]);
Verify("verified scan clears all failure state",!roundTrip.Clouds[cloud.Name].RecoveryPending &&
    roundTrip.Clouds[cloud.Name].ConsecutiveFailures==0 &&
    roundTrip.Clouds[cloud.Name].FailureSinceUtc is null);

var temporary=new AppState();
var web=TestCloud("WebDAV","Web");
var webStatus=new ReplicaStatus();
temporary.Clouds[web.Name]=webStatus;
CloudErrorPolicy.RecordFailure(temporary,web,webStatus,Http(503),60,utc);
var firstRetry=temporary.NextCloudPollUtc[web.CloudId];
CloudErrorPolicy.RecordFailure(temporary,web,webStatus,Http(503),60,utc.AddMinutes(1));
Verify("second temporary failure increases deadline",temporary.NextCloudPollUtc[web.CloudId]>firstRetry);
Verify("transient does not pause",!webStatus.RetryPaused && webStatus.ConsecutiveFailures==2);
Verify("temporary transport outage is a warning state",webStatus.State=="OFFLINE");
var resourceState=new AppState();
var resourceStatus=new ReplicaStatus{State="SYNCED"};
resourceState.Clouds[protonCloud.Name]=resourceStatus;
var resourceIssue=new KeePassXC.CloudTransport.CloudIssue("RESOURCE_WAIT_TIMEOUT",
    KeePassXC.CloudTransport.CloudFailureKind.Transient,KeePassXC.CloudTransport.CloudRecoveryAction.Wait,
    "The logical deadline expired while waiting for a shared resource",Retryable:true);
var resourceFailure=new KeePassXC.CloudTransport.CloudOperationException(resourceIssue);
Verify("resource wait maps to an independent retryable state",
    !CloudErrorPolicy.RecordFailure(resourceState,protonCloud,resourceStatus,resourceFailure,60,utc) &&
    resourceStatus.State=="WAIT_RESOURCE" && resourceStatus.ProblemCode=="RESOURCE_WAIT_TIMEOUT" &&
    !resourceStatus.RetryPaused && resourceState.NextCloudPollUtc[protonCloud.CloudId]>utc);
resourceStatus.SafetyBlocked=true;
Verify("resource wait cannot remove an existing publication safety block",
    CloudErrorPolicy.RecordFailure(resourceState,protonCloud,resourceStatus,resourceFailure,60,utc) &&
    resourceStatus.SafetyBlocked && resourceStatus.RecoveryPending);

CloudErrorPolicy.RecordSuccess(webStatus);
Verify("success resets backoff",webStatus.ConsecutiveFailures==0 && webStatus.ProblemCode is null);
webStatus.ConsecutiveFailures=int.MaxValue;
CloudErrorPolicy.RecordFailure(temporary,web,webStatus,Http(503),60,utc);
Verify("corrupted persisted retry count is safely clamped",webStatus.ConsecutiveFailures==1024);
CloudErrorPolicy.RecordSuccess(webStatus);


// Test the real scheduler contract without a cloud: a permanent deadline must
// not spin, while manual wakeups still run and another cloud progresses.
var due=new System.Collections.Concurrent.ConcurrentDictionary<string,DateTimeOffset>();
due["google"]=DateTimeOffset.MaxValue;
due["webdav"]=DateTimeOffset.UtcNow;
int googleRuns=0,webRuns=0;
var webReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var googleReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using(var scheduler=new IndependentCloudScheduler(new[]{"google","webdav"},
    id=>due[id],(id,ct)=>
    {
        if(id=="google") {Interlocked.Increment(ref googleRuns);googleReady.TrySetResult();}
        else {Interlocked.Increment(ref webRuns);webReady.TrySetResult();}
        due[id]=DateTimeOffset.MaxValue;
        return Task.CompletedTask;
    },TimeSpan.FromSeconds(1),CancellationToken.None))
{
    await webReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Verify("healthy peer runs while OAuth peer paused",webRuns==1 && googleRuns==0);
    await Task.Delay(150);
    Verify("permanent failure does not hot-spin",googleRuns==0);
    Verify("manual request reaches paused cloud",scheduler.Request("google"));
    await googleReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Verify("manual wakeup runs exactly once",googleRuns==1);
}

Console.WriteLine("[SUMMARY] CloudResilienceTests completed.");

static CloudTransportException expiredOauth()
    =>CloudStoreFactory.Convert(new CloudApi.CloudOperationException(new("AUTH_REQUIRED",
        CloudApi.CloudFailureKind.Authentication,CloudApi.CloudRecoveryAction.Authenticate,"sign in again")));

static CloudOptions TestCloud(string provider,string name)
{
    // All members of this record are intentionally supplied as synthetic
    // placeholders; no real provider access is attempted by this test.
    return new CloudOptions(name,provider,"test","","","","","","","",
        "",30,10,"auto",60,Guid.NewGuid().ToString("N"),false);
}

internal sealed class OAuthSecrets : CloudApi.ICloudSecretStore
{
    public (string User,string Password) Read(string target)
    {
        if(target!="test/refresh")throw new InvalidOperationException("Unexpected test credential target");
        return ("synthetic-client","SYNTHETIC_ONLY");
    }
    public void Write(string target,string user,string secret)
        =>throw new InvalidOperationException("No credential writes allowed in refresh tests");
}
internal sealed class OAuthHttpHandler(HttpStatusCode status,string responseBody) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if(request.Method==HttpMethod.Get &&
           request.RequestUri?.AbsoluteUri=="https://www.googleapis.com/drive/v3/about?fields=user(emailAddress)")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
                Content=new StringContent("""{"user":{"emailAddress":"test@example.invalid"}}""")});
        if(request.Method==HttpMethod.Get && request.RequestUri?.Host=="www.googleapis.com" &&
            request.RequestUri.AbsolutePath=="/drive/v3/files")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("""{"files":[]}""")});
        if(request.Method!=HttpMethod.Post ||
           request.RequestUri?.AbsoluteUri!="https://oauth2.googleapis.com/token")
            throw new InvalidOperationException("OAuth test sent a request to an unexpected endpoint");
        return Task.FromResult(new HttpResponseMessage(status){
            Content=new StringContent(responseBody,System.Text.Encoding.UTF8,"application/json")});
    }
}

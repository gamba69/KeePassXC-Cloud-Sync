using KeePassXC.CloudTransport;
using PackageFailure = KeePassXC.CloudTransport.CloudFailureKind;
using PackageException = KeePassXC.CloudTransport.CloudTransportException;
using PackageOperationException = KeePassXC.CloudTransport.CloudOperationException;

namespace KeyPassXCCloudSync;

// The application owns replication and its wire protocol; this adapter owns only
// compatibility with the package's object operations and host service contracts.
internal static class CloudStoreFactory
{
    internal static CloudConnectionOptions Options(AppOptions settings, CloudOptions cloud)
    {
        var c=settings.AsTransportConfig(cloud);
        var provider=cloud.Provider switch
        {
            "GoogleDrive" => CloudProvider.GoogleDrive,
            "ProtonDrive" => CloudProvider.ProtonDrive,
            "WebDAV" => CloudProvider.WebDav,
            "S3" => CloudProvider.S3,
            "CloudflareR2" => CloudProvider.CloudflareR2,
            _ => throw new NotSupportedException("Not a production cloud provider: "+cloud.Provider)
        };
        if(provider==CloudProvider.GoogleDrive && string.IsNullOrWhiteSpace(c.GoogleAccountLabel))
            throw new CloudTransportException("GOOGLE_ACCOUNT_REQUIRED",CloudFailureKind.Configuration,
                "Set the expected Google account address before signing in");
        return new CloudConnectionOptions
        {
            Provider=provider,
            // The existing v2 engine already includes RemoteDirectory in each key.
            // Adding that prefix here would change the remote protocol location.
            RemotePrefix="",
            Endpoint=provider is CloudProvider.S3 or CloudProvider.CloudflareR2 or CloudProvider.WebDav
                ?c.WebDavUrl:null,
            Bucket=provider is CloudProvider.S3 or CloudProvider.CloudflareR2 ?c.ProtonRootPath:null,
            S3Region=c.S3Region,
            CredentialTarget=c.WebDavCredentialTarget,
            Timeout=TimeSpan.FromSeconds(c.OperationTimeoutSec),
            GoogleClientId=c.GoogleClientId,
            GoogleClientSecret=string.Equals(c.GoogleClientId,GoogleOAuthClientDefaults.ClientId,
                StringComparison.Ordinal)?GoogleOAuthClientDefaults.ClientSecret:null,
            GoogleClientSecretTarget=string.IsNullOrWhiteSpace(c.GoogleClientSecretCredential)
                ?null:c.GoogleClientSecretCredential,
            GoogleRefreshTokenTarget=c.GoogleRefreshCredential,
            GoogleExpectedAccount=string.IsNullOrWhiteSpace(c.GoogleAccountLabel)
                ?null:c.GoogleAccountLabel,
            // Managed observations own their cache; no cross-operation TTL cache.
            GoogleFolderCacheSeconds=0,
            ProtonCliExecutable=string.IsNullOrWhiteSpace(c.ProtonExecutable)?null:c.ProtonExecutable,
            ProtonAllowSharedSession=provider==CloudProvider.ProtonDrive,
            ProtonDataDirectory=provider==CloudProvider.ProtonDrive?ProtonDataDirectory(settings,cloud):null
        };
    }

    internal static string ProtonDataDirectory(AppOptions settings,CloudOptions cloud)
    {
        if(!Guid.TryParseExact(cloud.CloudId,"N",out var id))
            throw new SyncSafetyException("Invalid cloud identifier for local CLI data directory");
        return Path.GetFullPath(Path.Combine(settings.DataDirectory,"transport","proton",id.ToString("N")));
    }

    internal static CloudTransportServices Services(Action<string>? progress=null,
        IPlatformProcessLauncher? processes=null,IPlatformCliRunner? cli=null)
    {
        var host=PlatformServices.Current;
        return new CloudTransportServices
        {
            Secrets=new SecretBridge(host.Secrets),
            Browser=new BrowserBridge(host.Browser),
            // Production always uses the package's runner, session lock and log classifier.
            // Explicit injection is only for deterministic isolated tests.
            Cli=cli is null?null:new CliBridge(cli),
            ProtonLogin=processes is null?null:new ProtonLoginBridge(processes),
            Events=progress is null?null:message=>progress(message.Stage)
        };
    }

    internal static CloudConnection Connect(AppOptions settings,CloudOptions cloud,Action<string>? progress=null,
        Action<CloudOperationUpdate>? updates=null)
        =>CloudTransportFactory.Create(Options(settings,cloud),Services(progress) with {OperationUpdates=updates});

    internal static IRemoteStore Create(AppOptions settings,CloudOptions cloud,Action<string>? progress=null,
        Action<CloudOperationUpdate>? updates=null)
    {
        var transport=Connect(settings,cloud,progress,updates);
        // Do not emulate server CAS with client-side preflight checks.
        return transport.Capabilities.AtomicServerCompareAndSwap
            ?new ConditionalCloudStoreAdapter(transport)
            :new CloudStoreAdapter(transport);
    }

    internal static async Task<string> LoginGoogleAsync(AppOptions settings,CloudOptions cloud,
        string language,bool darkTheme,CancellationToken ct)
    {
        var options=Options(settings,cloud);
        var services=Services() with
        {
            GoogleOAuthCallbackPages=GoogleOAuthCallbackPage.Create(language,darkTheme)
        };
        await using var connection=CloudTransportFactory.Create(options,services);
        var status=await connection.LoginAsync(ct).ConfigureAwait(false);
        RequireAuthenticated(status);
        // 2.x verifies the expected address but intentionally returns only status.
        return options.GoogleExpectedAccount!;
    }

    internal static async Task<bool> LoginProtonAsync(AppOptions settings,CloudOptions cloud,CancellationToken ct)
    {
        await using var connection=Connect(settings,cloud);
        return await ConfirmLoginAsync(connection,ct).ConfigureAwait(false);
    }

    internal static async Task<bool> LoginProtonAsync(string executable,int seconds,
        IPlatformProcessLauncher processes,IPlatformCliRunner cli,CancellationToken ct)
    {
        var options=new CloudConnectionOptions
        {
            Provider=CloudProvider.ProtonDrive,ProtonCliExecutable=executable,
            ProtonAllowSharedSession=true,Timeout=TimeSpan.FromSeconds(seconds),RemotePrefix=""
        };
        await using var connection=CloudTransportFactory.Create(options,Services(null,processes,cli));
        return await ConfirmLoginAsync(connection,ct).ConfigureAwait(false);
    }

    private static async Task<bool> ConfirmLoginAsync(CloudConnection connection,CancellationToken ct)
    {
        var status=await connection.LoginAsync(ct).ConfigureAwait(false);
        if(status.Authentication==CloudAuthenticationState.AuthenticationRequired)return false;
        RequireAuthenticated(status);
        return true;
    }

    private static void RequireAuthenticated(CloudConnectionStatus status)
    {
        if(status.Issue is { } issue)throw Convert(new PackageOperationException(issue));
        if(status.Availability!=CloudAvailability.Available ||
           status.Authentication!=CloudAuthenticationState.Authenticated)
            throw new CloudTransportException("AUTH_REQUIRED",CloudFailureKind.Authentication,
                "Cloud authentication was not confirmed");
    }

    internal static async Task<CloudDiagnosticReport> DiagnoseAsync(AppOptions settings,CloudOptions cloud,
        CancellationToken ct,Action<CloudOperationUpdate>? progress=null)
    {
        // Unlike the protocol adapter, a diagnostic is rooted at the configured folder.
        // Detailed diagnostics retain partial step results, including cancellation
        // while waiting for the connection queue or shared Proton session.
        await using var connection=CloudTransportFactory.Create(
            Options(settings,cloud) with {RemotePrefix=cloud.RemoteDirectory},
            Services() with {OperationUpdates=progress});
        return await connection.DiagnoseDetailedAsync(extended:true,ct:ct).ConfigureAwait(false);
    }

    internal static CloudFailureKind MapKind(PackageFailure kind)=>kind switch
    {
        PackageFailure.Authentication=>CloudFailureKind.Authentication,
        PackageFailure.Configuration or PackageFailure.AccessDenied or PackageFailure.Quota=>CloudFailureKind.Configuration,
        PackageFailure.RateLimited=>CloudFailureKind.RateLimited,
        PackageFailure.Transient=>CloudFailureKind.Transient,
        PackageFailure.ConcurrentWrite or PackageFailure.Safety=>CloudFailureKind.Safety,
        _=>CloudFailureKind.Unknown
    };

    internal static CloudTransportException Convert(PackageOperationException e)
    {
        var issue=e.Issue;
        return new(issue.Code,issue.WriteOutcomeUnknown?CloudFailureKind.Safety:MapKind(issue.Kind),
            issue.Message+(issue.CauseCode is {Length:>0} cause?" ["+cause+"]":""))
        {
            RetryAfter=issue.RetryAfter,
            SuggestedAction=issue.Action==CloudRecoveryAction.None?null:issue.Action.ToString()
        };
    }
    internal static CloudTransportException Convert(PackageException e)
        =>new(e.Code,MapKind(e.Kind),e.Message){RetryAfter=e.RetryAfter};

    internal static SyncSafetyException Convert(CloudSafetyException e)
        =>new(e.Message);

    internal static bool ValidBucket(string name)
        =>name.Length is >=3 and <=63 && name[0] is not ('.' or '-') &&
          name[^1] is not ('.' or '-') &&
          !name.Contains("..",StringComparison.Ordinal) &&
          !name.Contains(".-",StringComparison.Ordinal) &&
          !name.Contains("-.",StringComparison.Ordinal) &&
          name.All(c=>char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-');

    internal static bool ValidRegion(string region)
        =>region.Length is >0 and <=64 &&
          region.All(c=>char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c=='-');

    private sealed class SecretBridge(ISecretStore store):ICloudSecretStore
    {
        public (string User,string Password) Read(string target)
        {
            try{return store.Read(target);}
            catch(SyncSafetyException)
            {
                throw new PackageException("CREDENTIALS_MISSING",PackageFailure.Configuration,
                    "Cloud credential is missing or invalid in the Windows credential store");
            }
        }
        public void Write(string target,string user,string secret)=>store.Write(target,user,secret);
    }
    private sealed class BrowserBridge(IExternalBrowser browser):ICloudBrowserLauncher
    {public void Open(string url)=>browser.Open(url);}
    private sealed class CliBridge(IPlatformCliRunner runner):ICloudCliRunner
    {
        public async Task<string> RunAsync(string executable,TimeSpan timeout,CancellationToken ct,
            params string[] args)
        {
            try{return await runner.RunProtonAsync(executable,
                Math.Clamp((int)Math.Ceiling(timeout.TotalSeconds),1,3600),ct,args);}
            catch(CloudTransportException e)
            {
                throw new PackageException(e.Code,e.Kind switch
                {
                    CloudFailureKind.Authentication=>PackageFailure.Authentication,
                    CloudFailureKind.Configuration=>PackageFailure.Configuration,
                    CloudFailureKind.RateLimited=>PackageFailure.RateLimited,
                    CloudFailureKind.Transient=>PackageFailure.Transient,
                    CloudFailureKind.Safety=>PackageFailure.Safety,
                    _=>PackageFailure.Unknown
                },e.Message,e);
            }
        }
    }
    private sealed class ProtonLoginBridge(IPlatformProcessLauncher launcher):IProtonLoginLauncher
    {public Task<bool> StartLoginAsync(string executable,CancellationToken ct)
        =>launcher.StartProtonLoginAsync(executable,ct);}
}

internal class CloudStoreAdapter(CloudConnection transport):IRemoteStore
{
    protected readonly CloudConnection Transport=transport;
    internal string PhysicalMetricsLine()
    {
        var metrics=Transport.Metrics;
        var execution=Transport.ExecutionMetrics;
        return $", HTTP={metrics.HttpRequests}, CLI={metrics.CliInvocations}, cache hits={metrics.CacheHits}, retries={execution.Retries}";
    }

    protected static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try{return await action().ConfigureAwait(false);}
        catch(PackageOperationException e){throw CloudStoreFactory.Convert(e);}
        catch(PackageException e){throw CloudStoreFactory.Convert(e);}
        catch(CloudSafetyException e){throw CloudStoreFactory.Convert(e);}
    }
    protected static async Task Guard(Func<Task> action)
    {
        try{await action().ConfigureAwait(false);}
        catch(PackageOperationException e){throw CloudStoreFactory.Convert(e);}
        catch(PackageException e){throw CloudStoreFactory.Convert(e);}
        catch(CloudSafetyException e){throw CloudStoreFactory.Convert(e);}
    }
    public Task<bool> DownloadAsync(string path,string destination,CancellationToken ct)
        =>Guard(()=>Transport.DownloadAsync(path,destination,ct));
    public Task UploadAsync(string source,string path,WriteMode mode,CancellationToken ct)
        =>Guard(()=>Transport.UploadAsync(source,path,
            mode==WriteMode.CreateNew?CloudWriteMode.CreateNew:CloudWriteMode.Replace,ct));
    public Task<IReadOnlyList<RemoteFile>> ListAsync(string directory,CancellationToken ct)
        =>Guard(async()=> (IReadOnlyList<RemoteFile>)(await Transport.ListAsync(directory,ct))
            .Select(x=>new RemoteFile(x.Path,x.ModifiedUtc)).ToArray());
    public Task DeleteAsync(string path,CancellationToken ct)
        =>Guard(()=>Transport.DeleteAsync(path,ct));
    public Task EnsureDirectoryAsync(string directory,CancellationToken ct)
        =>Guard(()=>Transport.EnsureDirectoryAsync(directory,ct));
    public async Task DeleteTestDirectoryAsync(string directory,CancellationToken ct)
    {
        if(!IntegrationIsolation.IsTestRunRoot(directory))
            throw new SyncSafetyException("Refusing to delete a non-isolated test directory");
        // S3 prefixes are virtual. Delete only known v2 children inside the
        // unique run prefix, without touching an adjacent production object.
        if(Transport.Provider is CloudProvider.S3 or CloudProvider.CloudflareR2)
        {
            foreach(var prefix in new[]{directory+"/versions",directory+"/devices",
                         directory+"/stats",directory})
                foreach(var item in await ListAsync(prefix,ct))
                {
                    if(!item.Path.StartsWith(prefix+"/",StringComparison.Ordinal) ||
                       item.Path[(prefix.Length+1)..].Contains('/'))
                        throw new SyncSafetyException("Test cleanup escaped its isolated prefix");
                    await DeleteAsync(item.Path,ct);
                }
            return;
        }
        if(Transport.Provider==CloudProvider.ProtonDrive)
            throw new NotSupportedException("CloudTransport does not expose verified recursive Proton test-folder cleanup");
        // Google Drive and WebDAV delete an isolated directory recursively.
        await DeleteAsync(directory,ct);
    }
    // IRemoteStore is application-owned and synchronous only for disposal. All
    // I/O is awaited before ownership is released; the package closes asynchronously.
    public void Dispose()=>Transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
}

internal sealed class ConditionalCloudStoreAdapter(CloudConnection transport):CloudStoreAdapter(transport),IConditionalWriteStore
{
    public Task<string?> ReadTokenAsync(string path,CancellationToken ct)
        =>Guard(async()=>
        {
            if(Transport.Provider!=CloudProvider.WebDav)
                return await Transport.ReadRevisionAsync(path,ct).ConfigureAwait(false);
            // Preserve the explicit weak-WebDAV read fallback. Do not interpret
            // a generic safety exception as proof that an ETag is merely weak.
            var info=await Transport.GetInfoAsync(path,ct).ConfigureAwait(false);
            if(info is null)return null;
            if(!Transport.IsStrongRevision(info.Revision))
                throw new SyncSafetyException("WebDAV did not provide a strong ETag");
            return info.Revision;
        });
    public Task UploadConditionalAsync(string source,string path,string? token,CancellationToken ct)
        =>Guard(()=>Transport.UploadConditionalAsync(source,path,token,ct));
}

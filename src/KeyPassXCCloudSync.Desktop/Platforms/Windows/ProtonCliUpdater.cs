using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using KeePassXC.CloudTransport;
using PackageException=KeePassXC.CloudTransport.CloudTransportException;
using PackageFailureKind=KeePassXC.CloudTransport.CloudFailureKind;

namespace KeyPassXCCloudSync;

internal sealed record ProtonCliRelease(Version Version,Uri Download,string Sha512);
internal sealed record ProtonCliStatus(string State="idle",string Current="",string Latest="",string Path="",string Error="",
    string Stage="",string ErrorCode="");

// The proton.me index is the only release and digest authority. Nothing is
// downloaded from GitHub mirrors or inferred from an untrusted version string.
internal static class ProtonCliUpdater
{
    internal static readonly Uri Index=new("https://proton.me/download/drive/cli/index.html");
    private static readonly SemaphoreSlim Operations=new(1,1);
    internal static ProtonCliStatus Status {get;private set;}=new();
    internal static event Action? Changed;

    internal static ProtonCliRelease ParseIndex(string html,Architecture architecture)
    {
        var arch=architecture switch
        {
            Architecture.X64=>"windows-x64",
            Architecture.Arm64=>"windows-arm64",
            _=>throw new PlatformNotSupportedException("Proton CLI has no supported Windows build for this CPU")
        };
        // Parse a *single* table row so a checksum for another architecture
        // can never be accidentally associated with the selected executable.
        var heading=Regex.Replace(html,@"<[^>]*>"," ");
        var match=Regex.Match(WebUtility.HtmlDecode(heading),
            @"Proton\s+Drive\s+CLI\s+(?<version>\d+\.\d+\.\d+)",RegexOptions.IgnoreCase);
        if(!match.Success || !Version.TryParse(match.Groups["version"].Value,out var version))
            throw new InvalidDataException("Proton release index has no valid version");
        foreach(Match row in Regex.Matches(html,@"<tr\b[^>]*>.*?</tr>",
            RegexOptions.IgnoreCase|RegexOptions.Singleline))
        {
            var rowText=WebUtility.HtmlDecode(Regex.Replace(row.Value,@"<[^>]*>"," "));
            if(!rowText.Contains("windows/"+ (architecture==Architecture.Arm64?"arm64":"x64"),
                StringComparison.OrdinalIgnoreCase))continue;
            var link=Regex.Match(row.Value,@"href\s*=\s*['""](?<href>[^'""]+)['""]",
                RegexOptions.IgnoreCase);
            var digest=Regex.Match(rowText,@"(?<![0-9a-f])(?<hash>[0-9a-f]{128})(?![0-9a-f])",
                RegexOptions.IgnoreCase);
            if(!link.Success || !digest.Success)break;
            var uri=new Uri(Index,WebUtility.HtmlDecode(link.Groups["href"].Value));
            var expected=$"/download/drive/cli/{version}/{arch}/proton-drive.exe";
            if(uri.Scheme!=Uri.UriSchemeHttps || uri.Host!="proton.me" || uri.Port!=443 ||
               uri.AbsolutePath!=expected || uri.Query.Length>0 || uri.Fragment.Length>0 ||
               uri.UserInfo.Length>0)
                throw new InvalidDataException("Unexpected Proton CLI download address");
            return new ProtonCliRelease(version,uri,digest.Groups["hash"].Value.ToUpperInvariant());
        }
        throw new InvalidDataException("Proton index has no matching Windows download and SHA-512");
    }

    private static HttpClient Client(TimeSpan timeout)=>new(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}){Timeout=timeout};

    internal static async Task<ProtonCliRelease> LatestAsync(CancellationToken ct)
    {
        using var client=Client(TimeSpan.FromSeconds(35));
        using var response=await client.GetAsync(Index,HttpCompletionOption.ResponseHeadersRead,ct);
        response.EnsureSuccessStatusCode();
        if(response.Content.Headers.ContentLength is > 1_000_000)
            throw new InvalidDataException("Proton release index exceeds expected size");
        var html=await response.Content.ReadAsStringAsync(ct);
        if(html.Length>1_000_000)throw new InvalidDataException("Proton release index is too large");
        return ParseIndex(html,RuntimeInformation.ProcessArchitecture);
    }

    internal static async Task<Version?> ReadVersionAsync(string path,CancellationToken ct)
    {
        if(!File.Exists(path))return null;
        var info=await ProtonCliRuntime.InspectAsync(path,ct);
        if(!info.Compatible)throw new PackageException("CLI_UNSUPPORTED_VERSION",PackageFailureKind.Configuration,
            "Unsupported Proton CLI version: "+info.Version);
        return Version.Parse(info.Version);
    }

    private static IEnumerable<string> CandidatePaths(string? configPath)
    {
        var paths=new List<string>();
        // Explicit per-cloud paths take precedence: the automatic locator may
        // point to a different executable (or a different Proton account).
        if(!string.IsNullOrWhiteSpace(configPath) && File.Exists(configPath))
        {
            try
            {
                var cfg=AppOptions.Load(configPath);
                foreach(var cloud in cfg.Clouds.Where(c=>c.Provider=="ProtonDrive"))
                {
                    var path=PlatformServices.Current.Paths.ResolveProtonExecutable(
                        cloud.ProtonAutoExecutable?"":cloud.Executable,configPath);
                    if(path.Length>0 && File.Exists(path))paths.Add(path);
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or
                ArgumentException or FormatException or SyncSafetyException)
            { /* A broken INI cannot prevent an automatic local CLI check. */ }
        }
        var automatic=PlatformServices.Current.Paths.ResolveProtonExecutable("",configPath);
        if(automatic.Length>0 && File.Exists(automatic))paths.Add(automatic);
        return paths.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    internal static async Task CheckAsync(string? configPath,CancellationToken ct=default)
    {
        if(!await Operations.WaitAsync(0,ct))return;
        try
        {
            var paths=CandidatePaths(configPath).ToArray();
            if(paths.Length==0)
            {
                Status=new("missing");return;
            }
            Status=new("checking",Path:paths[0],Stage:"release-index");
            Changed?.Invoke();
            var remote=await LatestAsync(ct);
            ProtonCliStatus? firstCurrent=null,firstExternal=null;
            foreach(var path in paths)
            {
                Status=new("checking",Latest:remote.Version.ToString(),Path:path,Stage:"installed-version");
                Changed?.Invoke();
                var local=await ReadVersionAsync(path,ct)??throw new PackageException("CLI_MISSING",
                    PackageFailureKind.Configuration,"Selected Proton CLI executable no longer exists");
                var external=!string.Equals(path,ProtonCliLocator.ManagedPath,StringComparison.OrdinalIgnoreCase) &&
                    IsExplicitExternal(configPath,path);
                var state=new ProtonCliStatus(remote.Version>local?(external?"external":"available"):"current",
                    local.ToString(),remote.Version.ToString(),path);
                if(state.State=="available") {Status=state;return;}
                if(state.State=="external")firstExternal??=state;
                else firstCurrent??=state;
            }
            Status=firstExternal??firstCurrent??new("missing");
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {Status=Status with {State="cancelled"};throw;}
        catch(Exception ex){Status=CheckFailure(Status,ex);}
        finally{Operations.Release();Changed?.Invoke();}
    }

    // Keep the exact stage, executable and known version information. A CLI
    // parser failure is not evidence that the installed binary is too old.
    internal static ProtonCliStatus CheckFailure(ProtonCliStatus current,Exception error)
    {
        var code=error switch
        {
            PackageException {Code:"CLI_INCOMPATIBLE"} typed when
                typed.Message=="CLI version output was not recognized"=>"CLI_VERSION_UNRECOGNIZED",
            PackageException typed=>typed.Code,
            TimeoutException or OperationCanceledException=>"OPERATION_TIMEOUT",
            HttpRequestException=>"HTTP_TRANSPORT_FAILURE",
            InvalidDataException when current.Stage=="release-index"=>"CLI_RELEASE_INDEX_INVALID",
            _=>"CLI_CHECK_FAILED"
        };
        return current with {State="error",Error=error.Message,ErrorCode=code};
    }

    // The shared runtime owns the verified download, lock, installation and rollback.
    internal static async Task<string> InstallAsync(string? configPath,bool forceLocal,
        Func<bool> protonIdle,IProgress<UpdateOperationProgress>? progress,CancellationToken ct)
    {
        await Operations.WaitAsync(ct);
        try
        {
            progress?.Report(new("checking-proton"));
            var release=await LatestAsync(ct);
            var target=ProtonCliLocator.ManagedPath;
            if(!forceLocal && Status.Path.Length>0 &&
                !string.Equals(Status.Path,target,StringComparison.OrdinalIgnoreCase) &&
                IsExplicitExternal(configPath,Status.Path))
                throw new InvalidOperationException("Update the explicitly selected Proton CLI manually or select automatic discovery");
            var current=await ReadVersionAsync(target,ct);
            if(current is null || current<release.Version)
            {
                progress?.Report(new("waiting-proton"));
                var started=DateTimeOffset.UtcNow;
                while(!protonIdle())
                {
                    ct.ThrowIfCancellationRequested();
                    if(DateTimeOffset.UtcNow-started>TimeSpan.FromMinutes(3))
                        throw new TimeoutException("Proton synchronization is still running; retry after it finishes");
                    await Task.Delay(250,ct);
                }
                // The library does not expose byte-level installation progress.
                progress?.Report(new("downloading-proton"));
                var installed=await ProtonCliRuntime.InstallAsync(release.Version.ToString(),release.Sha512,ct);
                current=Version.Parse(installed.Version);
            }
            Status=new("current",current.ToString(),release.Version.ToString(),target);
            Changed?.Invoke();
            return target;
        }
        finally{Operations.Release();}
    }

    private static bool IsExplicitExternal(string? configPath,string path)
        =>!string.IsNullOrWhiteSpace(configPath) && File.Exists(configPath) &&
            AppOptions.Load(configPath).Clouds.Any(c=>c.Provider=="ProtonDrive" && !c.ProtonAutoExecutable &&
                string.Equals(PlatformServices.Current.Paths.ResolveProtonExecutable(c.Executable,configPath),
                    path,StringComparison.OrdinalIgnoreCase));
}

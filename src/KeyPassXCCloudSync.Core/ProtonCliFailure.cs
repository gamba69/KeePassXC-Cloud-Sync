namespace KeyPassXCCloudSync;

// Only allowlisted diagnostic categories leave the subprocess adapter.
// CLI output can contain tokens, account names and private filenames.
internal static class ProtonCliFailure
{
    internal static string Operation(IReadOnlyList<string> args)
    {
        if(args.Count>=2 && args[0]=="filesystem" && args[1] is
            "list" or "download" or "upload" or "mkdir" or "delete" or "remove" or "move" or "rename")
            return "filesystem "+args[1];
        return "command";
    }
    internal static CloudTransportException Exit(int exitCode,string diagnostic,IReadOnlyList<string> args)
    {
        var text=diagnostic.ToLowerInvariant();
        bool Has(params string[] phrases)=>phrases.Any(p=>text.Contains(p,StringComparison.Ordinal));
        var context="Proton Drive CLI ("+Operation(args)+", exit "+exitCode+"): ";
        // Ambiguous or contradictory diagnostics must not become a network bypass.
        if(Has("integrity check failed","hash mismatch","checksum mismatch","corrupt",
            "invalid metadata","decryption failed","signature verification failed"))
            return new("PROTON_INTEGRITY",CloudFailureKind.Safety,context+"integrity or metadata failure");
        if(Has("not logged in","login required","session expired","authentication required",
            "invalid_grant","refresh token expired"))
            return new("PROTON_AUTH",CloudFailureKind.Authentication,context+"session requires login");
        if(Has("certificate verification failed","certificate verify failed","certificate validation failed",
            "untrusted certificate","certificate has expired"))
            return new("PROTON_TLS",CloudFailureKind.Unknown,context+"TLS certificate verification failed");
        if(Has("too many requests","http 429","status code: 429","status code 429"))
            return new("RATE_LIMIT",CloudFailureKind.RateLimited,context+"rate limited (HTTP 429)");
        if(Has("connection refused","connection reset by peer","network is unreachable",
            "network unreachable","no route to host","temporary failure in name resolution",
            "could not resolve host","name or service not known","dns lookup failed",
            "connection timed out","connect timeout","connection error","network is down"))
            return new("PROTON_NETWORK",CloudFailureKind.Transient,context+"network connection failed");
        if(Has("http 500","http 502","http 503","http 504","status code: 503",
            "service temporarily unavailable","gateway timeout","bad gateway"))
            return new("PROTON_SERVICE",CloudFailureKind.Transient,context+"remote service unavailable");
        return new("CLI_FAILED",CloudFailureKind.Unknown,context+
            (string.IsNullOrWhiteSpace(diagnostic)?"no stderr diagnostic":"unrecognized stderr diagnostic")+
            "; consult Proton CLI logs");
    }
    internal static CloudTransportException Timeout(int seconds,IReadOnlyList<string> args)
        =>new("CLI_TIMEOUT",CloudFailureKind.Transient,
            "Proton Drive CLI ("+Operation(args)+"): operation timed out after "+seconds+" s");
    internal static CloudTransportException Launch(int code)
        =>code is 2 or 3
            ?new("PROTON_CLI_MISSING",CloudFailureKind.Configuration,"Proton Drive CLI executable not found (Windows "+code+")")
            :code is 5 or 193 or 216 or 740
                ?new("PROTON_CLI_START",CloudFailureKind.Configuration,"Proton Drive CLI cannot start (Windows "+code+")")
                :new("PROTON_CLI_START",CloudFailureKind.Unknown,"Proton Drive CLI launch failed (Windows "+code+")");
}

namespace KeyPassXCCloudSync;

// Windows-only executable discovery. An explicitly selected path never falls
// back silently to another binary, even if the selected file is missing.
internal static class ProtonCliLocator
{
    private const string CliFileName="proton-drive.exe";
    internal static string ManagedPath => KeePassXC.CloudTransport.ProtonCliRuntime.ManagedExecutable;

    // managedPathOverride exists only to make precedence tests independent of
    // the actual Windows user's LocalAppData folder.
    internal static string Resolve(string? configured,string applicationDirectory,
        string? configPath,string? pathEnvironment,string? managedPathOverride=null)
    {
        if(!string.IsNullOrWhiteSpace(configured))
        {
            var value=configured.Trim().Trim('"');
            var baseDirectory=string.IsNullOrWhiteSpace(configPath)?applicationDirectory:
                Path.GetDirectoryName(Path.GetFullPath(configPath))!;
            return Path.GetFullPath(Path.IsPathFullyQualified(value)
                ?value:Path.Combine(baseDirectory,value));
        }

        // Prefer the shared library-managed installation for automatic selection.
        var managed=managedPathOverride??ManagedPath;
        if(File.Exists(managed))return managed;
        // Existing portable installations remain usable until explicitly updated.
        // A separate configuration directory can also be a portable install root.
        var directories=new List<string>{applicationDirectory};
        if(!string.IsNullOrWhiteSpace(configPath))
        {
            var configDirectory=Path.GetDirectoryName(Path.GetFullPath(configPath))!;
            if(!directories.Contains(configDirectory,StringComparer.OrdinalIgnoreCase))
                directories.Add(configDirectory);
        }
        foreach(var directory in directories)
            foreach(var relative in new[]{CliFileName,Path.Combine("tools",CliFileName)})
            {
                var candidate=Path.GetFullPath(Path.Combine(directory,relative));
                if(File.Exists(candidate))return candidate;
            }

        if(managedPathOverride is null)
        {
            var previous=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "KeyPassXCCloudSync","tools",CliFileName);
            if(File.Exists(previous))return previous;
        }

        // Finally: look for a system/PATH executable.
        // Ignore empty, relative and malformed entries to prevent accidental
        // execution of a binary from the current working directory.
        foreach(var raw in (pathEnvironment??string.Empty).Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries))
        {
            var directory=Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
            if(string.IsNullOrWhiteSpace(directory))continue;
            try
            {
                if(!Path.IsPathFullyQualified(directory))continue;
                var candidate=Path.GetFullPath(Path.Combine(directory,CliFileName));
                if(File.Exists(candidate))return candidate;
            }
            catch(ArgumentException) { /* Ignore invalid PATH entries. */ }
            catch(NotSupportedException) { /* Ignore unsupported PATH entries. */ }
        }
        return string.Empty;
    }
}

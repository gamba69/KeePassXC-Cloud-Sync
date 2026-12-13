using System.Text.Json;

namespace KeyPassXCCloudSync;

// Local-only preparation of a manual merge. A plan is produced only by a
// completed preflight and is never an authorization to publish or install KDBX.
internal sealed record ActivationConflictSource(CloudOptions Cloud,string Path);
internal sealed record ActivationConflictBranch(string Id,string Sha,ActivationConflictSource[] Sources);
internal sealed record ActivationConflictPlan(string VaultId,string? PreviousLocalId,string LocalId,
    string LocalSha,VersionInfo[] Metadata,ActivationConflictBranch[] Branches)
{
    internal const string PendingLocalId="local:pending";

    internal static bool CanPrepare(string[] heads,string localId,
        IReadOnlyDictionary<string,SyncPreflight.Node> nodes,int unavailable,bool cyclic)
        =>unavailable==0 && !cyclic && heads.Length>=2 && heads.Contains(localId,StringComparer.Ordinal) &&
            heads.All(id=>nodes.ContainsKey(id) && (id==PendingLocalId || Guid.TryParseExact(id,"N",out _))) &&
            heads.Select(id=>nodes[id].Sha).Distinct(StringComparer.Ordinal).Count()>=2;

    private static void VerifyFile(string path,string sha,long? size=null)
    {
        if(!File.Exists(path) || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0 ||
           (size is not null && new FileInfo(path).Length!=size.Value) || Hashes.Sha256(path)!=sha)
            throw new SyncSafetyException("Conflict copy does not match verified KDBX: "+Path.GetFileName(path));
        KdbxInspector.VerifyPublicHeader(path);
    }

    internal static bool LocalUnchanged(AppOptions cfg,AppState state)
        =>state.LocalSha256 is { } sha && File.Exists(cfg.LocalFile) && Hashes.Sha256(cfg.LocalFile)==sha;

    private static string SafeDirectory(string root,string name)
    {
        var path=Path.Combine(root,name);
        Directory.CreateDirectory(path);
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new SyncSafetyException("Conflict directory must not be a link: "+name);
        return path;
    }

    // Caller owns EngineHost.Gate. No remote writes, no working-file replacement,
    // no cursor acknowledgements. Publish the conflict state only after every
    // required immutable copy and its metadata have been verified and persisted.
    internal async Task PrepareAsync(AppOptions cfg,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(cfg.SyncEnabled)throw new SyncSafetyException("Stop synchronization before preparing a conflict.");
        var state=SyncStorage.LoadState(cfg.StateFile);
        if(state.TopologyDisabled || (state.VaultId is not null && state.VaultId!=VaultId) ||
           state.LocalVersionId!=PreviousLocalId || File.Exists(Path.Combine(cfg.DataDirectory,"v2-local-install.json")))
            throw new SyncSafetyException("Local state changed after conflict inspection.");
        if(!Guid.TryParseExact(VaultId,"N",out _) || !Hashes.Valid(LocalSha) ||
           (PreviousLocalId is not null && !Guid.TryParseExact(PreviousLocalId,"N",out _)))
            throw new SyncSafetyException("Invalid conflict identity.");
        VerifyFile(cfg.LocalFile,LocalSha);
        Directory.CreateDirectory(cfg.DataDirectory);
        var history=SafeDirectory(cfg.DataDirectory,"history");
        var backup=SafeDirectory(cfg.DataDirectory,"backup");
        var conflicts=SafeDirectory(cfg.DataDirectory,"conflicts");
        var stage=SafeDirectory(cfg.DataDirectory,"activation-review-"+Guid.NewGuid().ToString("N"));
        var created=new List<string>();
        var committed=false;
        try
        {
            var localSnapshot=Path.Combine(stage,"local.kdbx");
            File.Copy(cfg.LocalFile,localSnapshot,false);
            VerifyFile(localSnapshot,LocalSha);
            var versions=Metadata.ToDictionary(v=>v.VersionId,StringComparer.Ordinal);
            // A confirmed inspection is a snapshot. New local history must not
            // silently enter a review prepared from an older snapshot.
            foreach(var existing in Directory.EnumerateFiles(history,"*.json"))
            {
                if(!versions.ContainsKey(Path.GetFileNameWithoutExtension(existing)))
                    throw new SyncSafetyException("Local history changed after conflict inspection.");
            }
            var localId=LocalId;
            if(localId==PendingLocalId)
            {
                var version=SyncStorage.NewVersion(VaultId,state.InstallationId,LocalSha,
                    new FileInfo(localSnapshot).Length,PreviousLocalId is null?[]:[PreviousLocalId],"local","v2");
                version.BackupName=version.VersionId+".kdbx";
                versions.Add(version.VersionId,version);
                localId=version.VersionId;
            }
            var heads=Branches.Select(b=>b.Id==PendingLocalId?localId:b.Id).ToArray();
            if(heads.Length<2 || heads.Distinct(StringComparer.Ordinal).Count()!=heads.Length ||
               !heads.Contains(localId,StringComparer.Ordinal))throw new SyncSafetyException("Invalid conflict heads.");
            foreach(var v in versions.Values)
            {
                if(!Guid.TryParseExact(v.VersionId,"N",out _) || v.VaultId!=VaultId ||
                   !Hashes.Valid(v.Sha256) || v.Size<1 || v.BackupName!=v.VersionId+".kdbx" ||
                   v.Parents.Any(p=>!Guid.TryParseExact(p,"N",out _)))
                    throw new SyncSafetyException("Invalid conflict metadata.");
            }
            // Only the verified reachable graph may be registered. All local
            // history heads must already be included in this plan's ancestry.
            var graph=versions.ToDictionary(x=>x.Key,x=>new SyncPreflight.Node(x.Value.Parents,x.Value.Sha256),StringComparer.Ordinal);
            if(!SyncPreflight.ValidReviewGraph(heads,graph))throw new SyncSafetyException("Invalid conflict graph.");
            var engine=new V2Engine(cfg,new SyncLog(cfg));
            foreach(var branch in Branches)
            {
                ct.ThrowIfCancellationRequested();
                var id=branch.Id==PendingLocalId?localId:branch.Id;
                var v=versions[id];
                if(v.Sha256!=branch.Sha)throw new SyncSafetyException("Conflict metadata hash mismatch.");
                var source=Path.Combine(stage,id+".kdbx");
                if(id==localId)File.Copy(localSnapshot,source,false);
                else
                {
                    var existing=Path.Combine(backup,v.BackupName);
                    var priorConflict=Path.Combine(conflicts,v.BackupName);
                    if(File.Exists(existing)){VerifyFile(existing,v.Sha256,v.Size);File.Copy(existing,source,false);}
                    else if(File.Exists(priorConflict)){VerifyFile(priorConflict,v.Sha256,v.Size);File.Copy(priorConflict,source,false);}
                    else
                    {
                        bool found=false;
                        foreach(var remote in branch.Sources)
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                using var store=engine.CreateStore(remote.Cloud);
                                if(await store.DownloadAsync(remote.Path,source,ct))
                                {
                                    VerifyFile(source,v.Sha256,v.Size);found=true;break;
                                }
                            }
                            catch(Exception ex) when(PreflightAvailability.IsTemporary(remote.Cloud,ex) && ex is not OperationCanceledException)
                            { /* Try another verified source, never accept partial bytes. */ }
                            if(File.Exists(source))File.Delete(source);
                        }
                        if(!found)throw new SyncSafetyException("No verified conflict content for version: "+id);
                    }
                }
                VerifyFile(source,v.Sha256,v.Size);
            }
            // Check the working file again before committing any local metadata.
            VerifyFile(cfg.LocalFile,LocalSha);
            ct.ThrowIfCancellationRequested();
            foreach(var v in versions.Values)
            {
                var target=Path.Combine(history,v.VersionId+".json");
                var json=JsonSerializer.Serialize(v,SyncJson.Default.VersionInfo);
                if(File.Exists(target))
                {
                    if((File.GetAttributes(target)&FileAttributes.ReparsePoint)!=0)
                        throw new SyncSafetyException("Existing local metadata is a link: "+v.VersionId);
                    var existing=JsonSerializer.Deserialize(File.ReadAllText(target),SyncJson.Default.VersionInfo);
                    if(existing is null || JsonSerializer.Serialize(existing,SyncJson.Default.VersionInfo)!=json)
                        throw new SyncSafetyException("Existing local metadata differs: "+v.VersionId);
                }
                else
                {
                    var staged=Path.Combine(stage,v.VersionId+".json");
                    SyncStorage.SaveJsonAtomic(staged,v,SyncJson.Default.VersionInfo);
                    File.Move(staged,target,false);created.Add(target);
                }
            }
            foreach(var id in heads)
            {
                var v=versions[id];
                var source=Path.Combine(stage,id+".kdbx");
                foreach(var folder in new[]{backup,conflicts})
                {
                    var target=Path.Combine(folder,v.BackupName);
                    if(File.Exists(target)){VerifyFile(target,v.Sha256,v.Size);continue;}
                    // Stage and flush on the same volume before publishing the copy.
                    var temporary=Path.Combine(stage,Guid.NewGuid().ToString("N")+".tmp");
                    File.Copy(source,temporary,false);
                    using(var stream=new FileStream(temporary,FileMode.Open,FileAccess.ReadWrite,FileShare.None))stream.Flush(true);
                    VerifyFile(temporary,v.Sha256,v.Size);
                    File.Move(temporary,target,false);created.Add(target);
                }
            }
            VerifyFile(cfg.LocalFile,LocalSha);
            ct.ThrowIfCancellationRequested();
            state.VaultId=VaultId;state.LocalVersionId=localId;state.LocalSha256=LocalSha;
            state.Conflict=true;state.ConflictVersionIds=heads;state.ActivationReviewPending=true;
            state.Result="CONFLICT";state.Error="Independent versions: manual KeePassXC Merge required";
            SyncStorage.SaveState(cfg.StateFile,state);committed=true;
        }
        finally
        {
            if(!committed)foreach(var path in created.AsEnumerable().Reverse())
                try{File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}
            try{Directory.Delete(stage,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
}

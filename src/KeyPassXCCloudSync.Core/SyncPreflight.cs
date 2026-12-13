using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KeyPassXCCloudSync;

// Explicit, read-only startup examination. This is NOT a distributed lock: any
// result describes the instant of inspection, never a guarantee about the future.
// Unknown ancestry inside a verified replica is never displayed as safe.
// Unreachable replicas are explicitly reported as unverified, not conflict-free.
internal enum PreflightOutcome { NoConflict, Conflict, Undetermined }
internal sealed record PreflightReport(PreflightOutcome Outcome,string Detail,string Snapshot,
    int VerifiedClouds=0,int UnavailableClouds=0,IReadOnlyList<string>? UnavailableCloudIds=null)
{
    internal ActivationConflictPlan? Review {get;init;}
    internal string? Summary {get;init;}
}

// Only a demonstrably unavailable transport may be excluded from an activation
// preflight. Invalid identities, version graphs, revisions or topology documents
// remain fatal; they are not an excuse to skip a replica and publish elsewhere.
internal static class PreflightAvailability
{
    // RetryPaused is set only for authentication/configuration failures by
    // CloudErrorPolicy. Do not turn an integrity failure into an unavailable cloud.
    internal static bool ShouldSkipPaused(ReplicaStatus? status)
        =>status is {RetryPaused:true} &&
            status.State is ("NEEDS_AUTH" or "AUTH_ERROR" or "ERROR") &&
            status.ProblemCode is not ("SAFETY" or "UNKNOWN");

    internal static TimeSpan CloudBudget(CloudOptions cloud)
        =>TimeSpan.FromSeconds(Math.Clamp((long)Math.Max(15,cloud.TimeoutSeconds)*6,15,90));

    internal static bool IsTemporary(CloudOptions cloud,Exception error)
    {
        // A replica whose bytes or ancestry cannot be trusted must NEVER be
        // treated as merely unreachable during startup validation.
        if(error is SyncSafetyException)return false;
        if(error is CloudTransportException or HttpRequestException or TimeoutException or
           System.Net.Sockets.SocketException)
            return !CloudErrorPolicy.Classify(cloud.Provider,error).BlocksPublication;
        // The official Proton CLI emits a sanitized process failure; unrelated
        // local filesystem exceptions are not automatically transport errors.
        return cloud.Provider=="ProtonDrive" && error is IOException &&
            error.Message.StartsWith("Proton Drive CLI",StringComparison.Ordinal);
    }
}
internal static class SyncPreflight
{
    internal sealed record Node(string[] Parents,string Sha);
    private sealed record CloudInspection(
        CloudOptions Cloud,TopologyDocument? RemoteTopology,string? TopologyToken,
        string Sha,string? WorkingRevision,List<VersionInfo> Versions,
        List<V2DevicePointer> Pointers,List<string> Fingerprints,
        List<string> Lines,HashSet<string> Announced,string? Unavailable=null)
    {
        internal static CloudInspection Skipped(CloudOptions cloud,string reason)=>
            new(cloud,null,null,"",null,[],[],[],[],[],reason);
    }
    private static string Temp()=>Path.Combine(Path.GetTempPath(),"kps-preflight-"+Guid.NewGuid().ToString("N")+".tmp");
    private static async Task<T?> ReadJson<T>(IRemoteStore store,string key,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,CancellationToken ct) where T:class
    {
        var path=Temp();
        try
        {
            if(!await store.DownloadAsync(key,path,ct))return null;
            return JsonSerializer.Deserialize(File.ReadAllText(path),type)
                ??throw new SyncSafetyException("Пустой удалённый JSON: "+key);
        }
        finally{if(File.Exists(path))File.Delete(path);}
    }
    private static bool? IsAncestor(string older,string newer,Dictionary<string,Node> nodes)
    {
        if(older==newer)return true;
        var todo=new Stack<string>();todo.Push(newer);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        bool missing=false;
        while(todo.TryPop(out var current))
        {
            if(!seen.Add(current))continue;
            if(!nodes.TryGetValue(current,out var node)){missing=true;continue;}
            foreach(var parent in node.Parents)
            {
                if(parent==older)return true;
                todo.Push(parent);
            }
        }
        return missing?(bool?)null:false;
    }
    // Pruning may remove old ancestors, but must not hide a cycle in the
    // portion of the graph that is still available to this preflight.
    private static bool HasKnownCycle(string[] candidates,Dictionary<string,Node> nodes)
    {
        var completed=new HashSet<string>(StringComparer.Ordinal);
        var active=new HashSet<string>(StringComparer.Ordinal);
        var todo=new Stack<(string Id,bool Exit)>();
        foreach(var candidate in candidates)
        {
            todo.Push((candidate,false));
            while(todo.TryPop(out var item))
            {
                if(item.Exit)
                {
                    active.Remove(item.Id);
                    completed.Add(item.Id);
                    continue;
                }
                if(completed.Contains(item.Id) || !nodes.TryGetValue(item.Id,out var node))continue;
                if(!active.Add(item.Id))return true;
                todo.Push((item.Id,true));
                foreach(var parent in node.Parents)todo.Push((parent,false));
            }
        }
        return false;
    }

    internal static PreflightOutcome ClassifyCandidates(IEnumerable<string> candidates,Dictionary<string,Node> nodes)
    {
        var unique=candidates.Distinct(StringComparer.Ordinal).ToArray();
        if(unique.Length==0 || unique.Any(id=>!nodes.ContainsKey(id)) || HasKnownCycle(unique,nodes))
            return PreflightOutcome.Undetermined;
        var tips=new HashSet<string>(unique,StringComparer.Ordinal);
        bool uncertain=false;
        foreach(var a in unique)
            foreach(var b in unique)
            {
                if(a==b)continue;
                var result=IsAncestor(a,b,nodes);
                if(result==true)tips.Remove(a);
                if(result is null)uncertain=true;
            }
        // The reverse search through a pruned ancestor may be unknown.
        // That cannot invalidate a positive path from the sole head to
        // every candidate, including candidates on already merged branches.
        if(tips.Count==1)
        {
            var head=tips.Single();
            return unique.All(id=>IsAncestor(id,head,nodes)==true)
                ?PreflightOutcome.NoConflict:PreflightOutcome.Undetermined;
        }
        return tips.Count==0 || uncertain?PreflightOutcome.Undetermined:PreflightOutcome.Conflict;
    }

    internal static bool ValidReviewGraph(string[] heads,Dictionary<string,Node> nodes)
        =>heads.Length>=2 && heads.All(nodes.ContainsKey) &&
            !HasKnownCycle(nodes.Keys.ToArray(),nodes) &&
            nodes.Keys.All(id=>heads.Any(head=>IsAncestor(id,head,nodes)==true)) &&
            heads.All(id=>!heads.Any(other=>other!=id && IsAncestor(id,other,nodes)==true));

    internal static async Task<PreflightReport> CheckAsync(AppOptions cfg,CancellationToken ct,
        IProgress<(string CloudId,string Stage)>? progress=null,PreflightContentCache? cache=null,
        IReadOnlySet<string>? approvedExclusions=null)
    {
        var contentCache=cache??new PreflightContentCache();
        var lines=new List<string>();
        string localHash="";
        try
        {
            if(!File.Exists(cfg.LocalFile))lines.Add("Локальная KDBX отсутствует: потребуется загрузка из облака.");
            else
            {
                KdbxInspector.VerifyPublicHeader(cfg.LocalFile);
                var initial=new FileInfo(cfg.LocalFile);
                var beforeLen=initial.Length;var beforeStamp=initial.LastWriteTimeUtc.Ticks;
                localHash=Hashes.Sha256(cfg.LocalFile);
                var final=new FileInfo(cfg.LocalFile);
                if(final.Length!=beforeLen || final.LastWriteTimeUtc.Ticks!=beforeStamp)
                    throw new SyncSafetyException("Локальная KDBX менялась во время проверки.");
                lines.Add("Локальная KDBX найдена; контрольная сумма проверена.");
            }
            if(cfg.Clouds.Count==0)throw new SyncSafetyException("Не настроено ни одного облака.");
            var state=SyncStorage.LoadState(cfg.StateFile);
            if(state.TopologyDisabled)throw new SyncSafetyException("Этот компьютер исключён из топологии.");
            if(File.Exists(Path.Combine(cfg.DataDirectory,"v2-local-install.json")))
                throw new SyncSafetyException("Найден незавершённый локальный журнал замены KDBX. Требуется восстановление.");
            var nodes=new Dictionary<string,Node>(StringComparer.Ordinal);
            var localHistoryIds=new HashSet<string>(StringComparer.Ordinal);
            var seenVaultIds=new HashSet<string>(StringComparer.Ordinal);
            var knownByHash=new Dictionary<string,string>(StringComparer.Ordinal);
            var candidates=new List<string>();
            var reviewMetadata=new Dictionary<string,VersionInfo>(StringComparer.Ordinal);
            bool reviewMetadataConsistent=true;
            var candidateSources=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
            void AddCandidate(string id,string source)
            {
                candidates.Add(id);
                if(!candidateSources.TryGetValue(id,out var sources))
                    candidateSources[id]=sources=new HashSet<string>(StringComparer.Ordinal);
                sources.Add(source);
            }
            var fingerprint=new List<string>{cfg.LocalFile,cfg.StateFile,localHash,state.LocalVersionId??"",state.VaultId??""};
            void AddVersion(VersionInfo v)
            {
                if(!Guid.TryParseExact(v.VersionId,"N",out _) || !Hashes.Valid(v.Sha256) ||
                    v.Size<1 || !Guid.TryParseExact(v.VaultId,"N",out _) ||
                    v.Parents.Contains(v.VersionId) ||
                    v.Parents.Distinct(StringComparer.Ordinal).Count()!=v.Parents.Length ||
                    v.BackupName!=v.VersionId+".kdbx")
                    throw new SyncSafetyException("Некорректная история версий: "+v.VersionId);
                seenVaultIds.Add(v.VaultId);
                if(state.VaultId is not null && v.VaultId!=state.VaultId)
                    throw new SyncSafetyException("Чужая база (VaultId) в истории версий.");
                if(nodes.TryGetValue(v.VersionId,out var existing))
                {
                    if(existing.Sha!=v.Sha256 || !existing.Parents.SequenceEqual(v.Parents))
                        throw new SyncSafetyException("Несогласованные метаданные версии: "+v.VersionId);
                    if(JsonSerializer.Serialize(reviewMetadata[v.VersionId],SyncJson.Default.VersionInfo)!=
                        JsonSerializer.Serialize(v,SyncJson.Default.VersionInfo))reviewMetadataConsistent=false;
                    return;
                }
                nodes.Add(v.VersionId,new Node(v.Parents,v.Sha256));
                reviewMetadata.Add(v.VersionId,v);
            }
            var history=Path.Combine(cfg.DataDirectory,"history");
            if(Directory.Exists(history))
                foreach(var file in Directory.EnumerateFiles(history,"*.json"))
                {
                    var v=JsonSerializer.Deserialize(File.ReadAllText(file),SyncJson.Default.VersionInfo)
                        ??throw new SyncSafetyException("Повреждена локальная история: "+file);
                    if(Path.GetFileNameWithoutExtension(file)!=v.VersionId)
                        throw new SyncSafetyException("Имя локального файла истории не совпадает с ID.");
                    AddVersion(v);
                    localHistoryIds.Add(v.VersionId);
                    fingerprint.Add("local-history|"+v.VersionId+"|"+
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                            JsonSerializer.Serialize(v,SyncJson.Default.VersionInfo)))));
                }
            var topology=TopologyCoordinator.Load(cfg);
            if(topology is not null)
                fingerprint.Add("local-topology|"+Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(topology,TopologyJson.Default.TopologyDocument)))));
            var allowed=topology?.Computers.Where(c=>c.Active).Select(c=>c.Id)
                .ToHashSet(StringComparer.Ordinal);
            string? remoteTopologyId=null;
            string? remoteTopologyChange=null;
            bool missingRemoteTopology=false;
            bool foundRemoteTopology=false;
            var rawWorking=new List<(CloudOptions Cloud,string Sha,string? Revision)>();
            var announcedByCloud=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
            var pointers=new List<V2DevicePointer>();
            async Task<CloudInspection> InspectCloud(CloudOptions cloud,CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                state.Clouds.TryGetValue(cloud.Name,out var status);
                if(approvedExclusions?.Contains(cloud.CloudId)==true)
                {
                    if(status?.ProblemCode is "SAFETY" or "UNKNOWN")
                        throw new SyncSafetyException("Непроверенное облако имеет ошибку безопасности: "+cloud.Name);
                    progress?.Report((cloud.CloudId,"Не проверено"));
                    return CloudInspection.Skipped(cloud,"Не входит в подтверждённый набор облаков; требуется отдельная проверка.");
                }
                if(PreflightAvailability.ShouldSkipPaused(status))
                {
                    progress?.Report((cloud.CloudId,"Приостановлен"));
                    return CloudInspection.Skipped(cloud,
                        "Автоматический опрос приостановлен. Восстановите авторизацию или исправьте настройки подключения.");
                }
                try
                {
                    var result=await InspectCloudCore(cloud,token);
                    if(result.Unavailable is not null && status?.ProblemCode is ("SAFETY" or "UNKNOWN"))
                        throw new SyncSafetyException("Не удалось повторно проверить облако с ошибкой безопасности: "+cloud.Name);
                    progress?.Report((cloud.CloudId,result.Unavailable is null?"Проверено":"Не проверено"));
                    return result;
                }
                catch(OperationCanceledException){throw;}
                catch
                {
                    progress?.Report((cloud.CloudId,"Ошибка проверки"));
                    throw;
                }
            }
            async Task<CloudInspection> InspectCloudCore(CloudOptions cloud,CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report((cloud.CloudId,"Проверка топологии…"));
                using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(PreflightAvailability.CloudBudget(cloud));
                try
                {
                var cloudToken=budget.Token;
                var engine=new V2Engine(cfg,new SyncLog(cfg));
                var cloudFingerprints=new List<string>();
                var cloudLines=new List<string>();
                var cloudVersions=new List<VersionInfo>();
                var cloudPointers=new List<V2DevicePointer>();
                var announced=new HashSet<string>(StringComparer.Ordinal);
                TopologyDocument? remoteDocument=null;
                string cloudSha="";
                string? cloudWorkingRevision=null;
                if(!TopologyCoordinator.IsAuthorized(cloud))
                    return CloudInspection.Skipped(cloud,"Требуется авторизация");
                using var store=new PreflightReadSession(cfg,cloud,engine,contentCache);
                var prefix=cloud.RemoteDirectory;
                var topologyPath=prefix+"/topology.json";
                var working=prefix+"/database.kdbx";
                string[] rootPaths=[topologyPath,working];
                var root=await store.ReadRootAsync(rootPaths,cloudToken);
                var topologyItem=root[topologyPath];
                var topologyToken=topologyItem?.Token;
                cloudFingerprints.Add("topology-revision|"+cloud.CloudId+"|"+topologyToken);
                if(topologyItem is not null)
                {
                    var currentTopology=(await store.ReadManyJsonAsync([topologyItem],
                        TopologyJson.Default.TopologyDocument,cloudToken))[0];
                    if(currentTopology.SchemaVersion!=1 ||
                       !Guid.TryParseExact(currentTopology.TopologyId,"N",out _) ||
                       !Guid.TryParseExact(currentTopology.ChangeId,"N",out _) ||
                       currentTopology.Revision<1)
                        throw new SyncSafetyException("Повреждена топология в облаке «"+cloud.Name+"».");
                    remoteDocument=currentTopology;
                    if(topology is not null &&
                       (currentTopology.TopologyId!=topology.TopologyId ||
                        currentTopology.ChangeId!=topology.ChangeId))
                        throw new SyncSafetyException("Локальная топология отстаёт от «"+cloud.Name+
                            "». Дождитесь обновления в холостом режиме.");
                    cloudFingerprints.Add("topology-content|"+cloud.CloudId+"|"+
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                            JsonSerializer.Serialize(currentTopology,TopologyJson.Default.TopologyDocument)))));
                }
                var checkLegacy=!state.V2Cursors.TryGetValue(cloud.CloudId,out var savedCursor) ||
                    savedCursor.LastDeviceDiscoveryUtc is null;
                async Task CheckLegacyAsync()
                {
                    if(!checkLegacy)return;
                    var incompatible=Temp();
                    try
                    {
                        if(await store.DownloadAsync(prefix+"/state/database.json",incompatible,cloudToken))
                            throw new SyncSafetyException("В облаке «"+cloud.Name+"» находится устаревший несовместимый формат.");
                    }
                    finally{if(File.Exists(incompatible))File.Delete(incompatible);}
                }
                await CheckLegacyAsync();
                progress?.Report((cloud.CloudId,"Проверка KDBX…"));
                var sha=await store.ReadWorkingHashAsync(root[working],working,cloudToken);
                cloudSha=sha;
                cloudWorkingRevision=root[working]?.Token;
                cloudFingerprints.Add(cloud.CloudId+"|"+cloud.Provider+"|"+cloud.RemoteDirectory+"|"+cloudWorkingRevision+"|"+sha);
                cloudLines.Add(cloud.Name+": "+(sha.Length>0
                    ?localHash.Length==0?"KDBX найдена. Локальная KDBX отсутствует."
                        :sha==localHash?"KDBX совпадает с локальной по SHA-256."
                        :"KDBX отличается от локальной по SHA-256."
                    :"рабочей KDBX пока нет."));

                static bool VersionJson(string path)=>path.EndsWith(".json",StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out _);
                bool ActivePointer(string path)=>VersionJson(path) &&
                    (allowed is null || allowed.Contains(Path.GetFileNameWithoutExtension(path)));
                progress?.Report((cloud.CloudId,"Проверка истории версий…"));
                var versionListing=await store.ListAsync(prefix+"/versions",VersionJson,false,cloudToken);
                var versions=await store.ReadManyJsonAsync(versionListing,SyncJson.Default.VersionInfo,cloudToken);
                for(var i=0;i<versions.Length;i++)
                {
                    var v=versions[i];
                    if(v.VersionId!=Path.GetFileNameWithoutExtension(versionListing[i].Path))
                        throw new SyncSafetyException("Несовпадение ID метаданных.");
                    cloudVersions.Add(v);
                    cloudFingerprints.Add(cloud.CloudId+"|metadata|"+v.VersionId+"|"+
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                            JsonSerializer.Serialize(v,SyncJson.Default.VersionInfo)))));
                }
                progress?.Report((cloud.CloudId,"Проверка указателей компьютеров…"));
                var files=await store.ListAsync(prefix+"/devices",ActivePointer,true,cloudToken);
                var devicePointers=await store.ReadManyJsonAsync(files,SyncJson.Default.V2DevicePointer,cloudToken);
                for(var i=0;i<files.Length;i++)
                {
                    var file=files[i];
                    var id=Path.GetFileNameWithoutExtension(file.Path);
                    var pointerRevision=file.Token;
                    var pointer=devicePointers[i];
                    if(pointer.SchemaVersion!=2 || pointer.InstallationId!=id ||
                        !Guid.TryParseExact(pointer.VaultId,"N",out _) ||
                        !Guid.TryParseExact(pointer.VersionId,"N",out _))
                        throw new SyncSafetyException("Некорректный указатель компьютера в «"+cloud.Name+"».");
                    if(state.VaultId is not null && state.VaultId!=pointer.VaultId)
                        throw new SyncSafetyException("В облаке обнаружена другая база (VaultId).");
                    cloudPointers.Add(pointer);
                    if(savedCursor is null || !savedCursor.DeviceRevisions.TryGetValue(id,out var priorRev) ||
                        priorRev!=pointerRevision)
                        announced.Add(pointer.VersionId);
                    cloudFingerprints.Add(cloud.CloudId+"|"+pointer.InstallationId+"|"+pointer.VersionId+"|"+
                        pointer.VaultId+"|"+pointer.TopologyRevision+"|"+pointerRevision+"|"+
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                            JsonSerializer.Serialize(pointer,SyncJson.Default.V2DevicePointer)))));
                }
                // New observations, not a cached repeat. Detect changed, added and
                // removed relevant objects, and keep all graph validation below.
                progress?.Report((cloud.CloudId,"Повторная сверка каталогов…"));
                store.Refresh();
                var freshRoot=await store.ReadRootAsync(rootPaths,cloudToken);
                var freshVersions=await store.ListAsync(prefix+"/versions",VersionJson,false,cloudToken);
                var freshPointers=await store.ListAsync(prefix+"/devices",ActivePointer,true,cloudToken);
                if(rootPaths.Any(path=>root[path]!=freshRoot[path]) ||
                    !PreflightReadSession.SameInventory(versionListing,freshVersions) ||
                    !PreflightReadSession.SameInventory(files,freshPointers))
                    throw new SyncSafetyException("Инвентарь облака изменился во время проверки: "+cloud.Name);
                await CheckLegacyAsync();
                cloudToken.ThrowIfCancellationRequested();
                store.CommitVerifiedContent();
                var metrics=store.MetricsLine();
                if(metrics.Length>0)cloudLines.Add(metrics);
                return new CloudInspection(cloud,remoteDocument,topologyToken,cloudSha,cloudWorkingRevision,
                    cloudVersions,cloudPointers,cloudFingerprints,cloudLines,announced);
                }
                catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
                catch(OperationCanceledException) when(budget.IsCancellationRequested)
                {return CloudInspection.Skipped(cloud,"Тайм-аут проверки");}
                catch(Exception error) when(PreflightAvailability.IsTemporary(cloud,error))
                {return CloudInspection.Skipped(cloud,error.GetType().Name+": "+error.Message);}
            }
            var inspected=await ParallelCloudRunner.RunAsync(cfg.Clouds,InspectCloud,ct);
            ct.ThrowIfCancellationRequested();
            int verifiedClouds=0;
            var skippedClouds=new List<string>();
            foreach(var observation in inspected)
            {
                if(observation.Unavailable is not null)
                {
                    skippedClouds.Add(observation.Cloud.Name+": "+observation.Unavailable);
                    // Do not hash volatile network exception text into the
                    // double-check snapshot. Presence/absence is the safety
                    // boundary; an actual recovery changes the snapshot.
                    fingerprint.Add("unverified-cloud|"+observation.Cloud.CloudId);
                    continue;
                }
                verifiedClouds++;
                if(observation.TopologyToken is null)missingRemoteTopology=true;
                else foundRemoteTopology=true;
                if(observation.RemoteTopology is not null)
                {
                    if(remoteTopologyId is not null &&
                       (observation.RemoteTopology.TopologyId!=remoteTopologyId ||
                        observation.RemoteTopology.ChangeId!=remoteTopologyChange))
                        throw new SyncSafetyException("Облака имеют несовпадающие версии topology.json. " +
                            "Нельзя надёжно начать синхронизацию KDBX.");
                    remoteTopologyId=observation.RemoteTopology.TopologyId;
                    remoteTopologyChange=observation.RemoteTopology.ChangeId;
                }
                fingerprint.AddRange(observation.Fingerprints);
                lines.AddRange(observation.Lines);
                rawWorking.Add((observation.Cloud,observation.Sha,observation.WorkingRevision));
                announcedByCloud[observation.Cloud.CloudId]=observation.Announced;
                foreach(var version in observation.Versions)AddVersion(version);
                foreach(var pointer in observation.Pointers)
                {
                    seenVaultIds.Add(pointer.VaultId);
                    pointers.Add(pointer);
                }
            }
            if(verifiedClouds==0)
                throw new SyncSafetyException("Ни одно облако не удалось проверить. " +
                    "Включение без подтверждённой реплики запрещено. " + string.Join("; ",skippedClouds));
            if((foundRemoteTopology && missingRemoteTopology) ||
               (topology is not null && missingRemoteTopology))
                throw new SyncSafetyException("Не во всех облаках доступна согласованная topology.json. " +
                    "Дождитесь обмена топологией, прежде чем включать KDBX.");
            if(seenVaultIds.Count>1)
                throw new SyncSafetyException("В подключениях обнаружены разные VaultId: смешивание баз запрещено.");
            // The real engine always loads the full LOCAL history, including unresolved
            // independent heads. It would be unsafe to ignore one just because no
            // current device pointer names it.
            var localParents=localHistoryIds.SelectMany(id=>nodes[id].Parents)
                .ToHashSet(StringComparer.Ordinal);
            foreach(var localId in localHistoryIds)
                if(!localParents.Contains(localId))AddCandidate(localId,"Локальная история");
            foreach(var pointer in pointers)
            {
                if(!nodes.ContainsKey(pointer.VersionId))
                    throw new SyncSafetyException("Версия указателя компьютера недоступна в истории: "+pointer.VersionId);
                foreach(var observation in inspected.Where(o=>o.Pointers.Any(p=>p.VersionId==pointer.VersionId)))
                    AddCandidate(pointer.VersionId,observation.Cloud.Name+" / указатель компьютера");
            }
            // The actual sync engine loads LOCAL metadata plus metadata reachable
            // from active device pointers. An orphan file in versions/ must not
            // falsely prove that a different working KDBX is a safe descendant.
            var reachable=new HashSet<string>(StringComparer.Ordinal);
            var visit=new Stack<string>(localHistoryIds.Concat(pointers.Select(x=>x.VersionId)));
            while(visit.TryPop(out var versionId))
            {
                if(!reachable.Add(versionId) || !nodes.TryGetValue(versionId,out var version))continue;
                foreach(var parent in version.Parents)visit.Push(parent);
            }
            foreach(var id in reachable.OrderBy(x=>x,StringComparer.Ordinal))
                if(nodes.TryGetValue(id,out var version))knownByHash.TryAdd(version.Sha,id);
            foreach(var (cloud,sha,revision) in rawWorking)
            {
                state.V2Cursors.TryGetValue(cloud.CloudId,out var cursor);
                if(sha.Length==0)
                {
                    if(cursor is not null && cursor.WorkingRevision==revision && cursor.WorkingVersionId is not null)
                        throw new SyncSafetyException("Несовпадение рабочего файла и локального курсора облака «"+cloud.Name+"».");
                    continue;
                }
                // With unchanged remote revision the sync engine trusts its local
                // cursor, not a fresh hash-to-ID guess. An inconsistent cursor is
                // UNKNOWN, never an accidentally safe result.
                if(cursor is not null && cursor.WorkingRevision==revision)
                {
                    if(cursor.WorkingVersionId is null ||
                        !nodes.TryGetValue(cursor.WorkingVersionId,out var current) || current.Sha!=sha)
                        throw new SyncSafetyException("Не удалось подтвердить курсор неизменённого облака «"+cloud.Name+"».");
                    AddCandidate(cursor.WorkingVersionId,cloud.Name+" / KDBX");
                    continue;
                }
                var hasKnown=knownByHash.TryGetValue(sha,out var id);
                var independent= !hasKnown || (cursor?.WorkingRevision is not null &&
                    cursor.WorkingVersionId!=id && !announcedByCloud[cloud.CloudId].Contains(id!));
                if(independent)
                {
                    // External direct edits / reversions create a NEW child of
                    // the last cloud version, even if its bytes match an ancestor.
                    id="external:"+cloud.CloudId;
                    var parent=cursor?.WorkingVersionId;
                    nodes[id]=new Node(parent is null?[]:[parent],sha);
                    knownByHash.TryAdd(sha,id);
                }
                AddCandidate(id!,cloud.Name+" / KDBX");
            }
            if(localHash.Length>0)
            {
                if(state.LocalVersionId is not null && state.LocalSha256==localHash)
                {
                    if(!nodes.TryGetValue(state.LocalVersionId,out var localKnown) || localKnown.Sha!=localHash)
                        throw new SyncSafetyException("Нет подтверждённой локальной истории последней версии KDBX.");
                    AddCandidate(state.LocalVersionId,"Локальная KDBX");
                }
                else
                {
                    // An edited KDBX is a NEW child of its last local version,
                    // even when it reuses the exact bytes of an older revision.
                    // A brand-new installation may adopt one matching remote node.
                    var matches=nodes.Where(x=>(reachable.Contains(x.Key) || x.Key.StartsWith("external:",StringComparison.Ordinal))
                        && x.Value.Sha==localHash).Select(x=>x.Key).ToArray();
                    if(state.LocalVersionId is null && matches.Length==1)
                        AddCandidate(matches[0],"Локальная KDBX");
                    else
                    {
                        const string localId="local:pending";
                        var parent=state.LocalVersionId;
                        nodes[localId]=new Node(parent is null?[]:[parent],localHash);
                        AddCandidate(localId,"Локальная KDBX");
                    }
                }
            }
            if(candidates.Count==0)throw new SyncSafetyException("Ни локальной KDBX, ни доступной версии в облаках нет.");
            var outcome=ClassifyCandidates(candidates,nodes);
            ActivationConflictPlan? review=null;
            if(outcome!=PreflightOutcome.NoConflict)
            {
                var unique=candidates.Distinct(StringComparer.Ordinal).ToArray();
                var heads=unique.Where(a=>!unique.Any(b=>a!=b && IsAncestor(a,b,nodes)==true))
                    .OrderBy(id=>id,StringComparer.Ordinal).ToArray();
                var diagnosticIds=heads.Length>1?heads:unique;
                lines.Add("Активные версии, требующие сверки:\n- "+string.Join("\n- ",
                    diagnosticIds.Select(id=>id+": "+string.Join(", ",candidateSources[id].OrderBy(x=>x,StringComparer.Ordinal)))));
                // Preserve verified branches only. Do not conflate a malformed
                // graph or an unavailable cloud with an ordinary manual review.
                var localId=unique.SingleOrDefault(id=>candidateSources[id].Contains("Локальная KDBX"));
                if(reviewMetadataConsistent && localId is not null && localHash.Length>0 &&
                   seenVaultIds.Count==1 && (state.LocalVersionId is null || Guid.TryParseExact(state.LocalVersionId,"N",out _)) &&
                   ActivationConflictPlan.CanPrepare(heads,localId,nodes,skippedClouds.Count,
                       HasKnownCycle(nodes.Keys.ToArray(),nodes)))
                {
                    var required=new HashSet<string>(StringComparer.Ordinal);
                    var pending=new Stack<string>(heads);
                    while(pending.TryPop(out var id))
                    {
                        if(!nodes.TryGetValue(id,out var node) || !required.Add(id))continue;
                        foreach(var parent in node.Parents)pending.Push(parent);
                    }
                    var graph=nodes.Where(x=>required.Contains(x.Key)).ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal);
                    var metadata=reviewMetadata.Values.Where(v=>required.Contains(v.VersionId))
                        .OrderBy(v=>v.VersionId,StringComparer.Ordinal).ToArray();
                    if(unique.All(required.Contains) && ValidReviewGraph(heads,graph) &&
                       graph.Keys.All(id=>id==ActivationConflictPlan.PendingLocalId || reviewMetadata.ContainsKey(id)) &&
                       metadata.All(v=>v.Parents.All(parent=>Guid.TryParseExact(parent,"N",out _))))
                    {
                        var branches=heads.Select(id=>new ActivationConflictBranch(id,nodes[id].Sha,
                            inspected.Where(o=>o.Unavailable is null && o.Sha==nodes[id].Sha)
                                .Select(o=>new ActivationConflictSource(o.Cloud,o.Cloud.RemoteDirectory+"/database.kdbx"))
                                .Concat(inspected.Where(o=>o.Versions.Any(v=>v.VersionId==id))
                                    .Select(o=>new ActivationConflictSource(o.Cloud,o.Cloud.RemoteDirectory+"/versions/"+id+".kdbx")))
                                .ToArray())).ToArray();
                        review=new ActivationConflictPlan(seenVaultIds.Single(),state.LocalVersionId,localId,localHash,metadata,branches);
                    }
                }
            }
            var digest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",fingerprint))));
            var headline=outcome switch
            {
                PreflightOutcome.NoConflict=>"КОНФЛИКТА СРЕДИ ПРОВЕРЕННЫХ РЕПЛИК НЕ ОБНАРУЖЕНО: подтверждена единственная актуальная версия, включающая историю всех активных версий.",
                PreflightOutcome.Conflict=>"КОНФЛИКТ ОБНАРУЖЕН: существуют независимые версии KDBX. Автоматического объединения не будет.",
                _=>"НЕВОЗМОЖНО ОДНОЗНАЧНО ПРОВЕРИТЬ: не удалось подтвердить родство активных версий KDBX по доступной истории."
            };
            var verifiedNames=string.Join(", ",inspected.Where(o=>o.Unavailable is null).Select(o=>o.Cloud.Name));
            var availability="Проверено облаков: "+verifiedClouds+" из "+cfg.Clouds.Count+" ("+verifiedNames+").";
            if(skippedClouds.Count>0)
                availability+="\nНе проверены:\n- "+string.Join("\n- ",skippedClouds)+
                    "\nНепроверенные облака не считаются безопасными. После восстановления доступа необходима отдельная проверка истории, VaultId и топологии; возможен конфликт.";
            return new PreflightReport(outcome,headline+"\n\n"+availability+"\n\n"+string.Join("\n",lines)+
                "\n\nРезультат действителен только на момент проверки. Перед включением выполняется повторная сверка.",
                digest,verifiedClouds,skippedClouds.Count,
                inspected.Where(o=>o.Unavailable is not null).Select(o=>o.Cloud.CloudId).ToArray())
                {Review=review,Summary=headline+"\n\n"+availability};
        }
        catch(OperationCanceledException){throw;}
        catch(Exception e)
        {
            return new PreflightReport(PreflightOutcome.Undetermined,
                "НЕ УДАЛОСЬ ПРОВЕРИТЬ ВСЕ РЕПЛИКИ. Синхронизация не будет включена.\n\n"+
                e.Message+"\n\n"+string.Join("\n",lines),"");
        }
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KeePassXC.CloudTransport;
using PackageException=KeePassXC.CloudTransport.CloudTransportException;
using PackageOperationException=KeePassXC.CloudTransport.CloudOperationException;

namespace KeyPassXCCloudSync;

// The cache belongs to one user-confirmed activation only. A fresh connection
// and fresh inventories are required for the second pass. No KDBX bodies or
// credentials are retained. Timestamps are never content-cache keys.
internal sealed class PreflightContentCache
{
    private readonly ConcurrentDictionary<(string Cloud,string Path,string Revision),byte[]> _json=new();
    private readonly ConcurrentDictionary<(string Cloud,string Path,string Revision),string> _hashes=new();
    private long _bytes;
    private const int MaxJsonBytes=8*1024*1024;
    private const int MaxCacheBytes=32*1024*1024;
    internal static bool CanReuse(PreflightObject item)=>item.Strong && item.Revision is not null;
    internal bool TryJson(string cloud,PreflightObject item,out byte[]? bytes)
    {
        bytes=null;
        return CanReuse(item) && _json.TryGetValue((cloud,item.Path,item.Revision!),out bytes);
    }
    internal bool TryHash(string cloud,PreflightObject item,out string? sha)
    {
        sha=null;
        return CanReuse(item) && _hashes.TryGetValue((cloud,item.Path,item.Revision!),out sha);
    }
    internal void SaveJson(string cloud,PreflightObject item,byte[] bytes)
    {
        if(!CanReuse(item) || bytes.Length>MaxJsonBytes)return;
        var key=(cloud,item.Path,item.Revision!);
        if(_json.ContainsKey(key))return;
        if(Interlocked.Add(ref _bytes,bytes.Length)>MaxCacheBytes)
        {Interlocked.Add(ref _bytes,-bytes.Length);return;}
        if(!_json.TryAdd(key,bytes))Interlocked.Add(ref _bytes,-bytes.Length);
    }
    internal void SaveHash(string cloud,PreflightObject item,string sha)
    {
        if(CanReuse(item))_hashes.TryAdd((cloud,item.Path,item.Revision!),sha);
    }
}

internal sealed record PreflightObject(string Path,DateTimeOffset ModifiedUtc,long? Size,string? Revision,bool Strong)
{
    // Keep the same token convention as V2Engine.RevisionAsync. A missing or
    // untrustworthy timestamp cannot authorize reading a mutable object.
    internal string Token => Revision??(ModifiedUtc==default
        ?throw new SyncSafetyException("Remote object does not expose a usable revision: "+Path)
        :ModifiedUtc.UtcTicks.ToString(CultureInfo.InvariantCulture));
}

internal sealed class PreflightReadSession : IDisposable
{
    private readonly CloudOptions _cloud;
    private readonly CloudConnection? _scope;
    private readonly IRemoteStore? _testStore;
    private readonly PreflightContentCache _cache;
    private readonly List<(PreflightObject Item,byte[] Bytes)> _pendingJson=[];
    private readonly List<(PreflightObject Item,string Sha)> _pendingHashes=[];
    private int _reused;
    private long _pendingBytes;
    private const int MaxJsonBytes=8*1024*1024;
    private readonly System.Diagnostics.Stopwatch _clock=System.Diagnostics.Stopwatch.StartNew();

    internal PreflightReadSession(AppOptions cfg,CloudOptions cloud,V2Engine engine,PreflightContentCache cache)
    {
        _cloud=cloud;_cache=cache;
        if(cloud.Provider is "FileSystemTest" or "FileSystemTestNoCas")_testStore=engine.CreateStore(cloud);
        else _scope=CloudStoreFactory.Connect(cfg,cloud);
    }
    private static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try{return await action().ConfigureAwait(false);}
        catch(PackageOperationException e){throw CloudStoreFactory.Convert(e);}
        catch(PackageException e){throw CloudStoreFactory.Convert(e);}
        catch(CloudSafetyException e){throw CloudStoreFactory.Convert(e);}
    }
    private PreflightObject ConvertInfo(CloudObjectInfo item)
    {
        var strong=_scope!.IsStrongRevision(item.Revision);
        return new(item.Path,item.ModifiedUtc,item.Size,strong?item.Revision:null,strong);
    }
    private PreflightObject Mutable(PreflightObject item)
    {
        if(_cloud.Provider is ("S3" or "CloudflareR2") && !item.Strong)
            throw new SyncSafetyException("S3 server did not provide a strong ETag: "+item.Path);
        _=item.Token;
        return item;
    }
    internal async Task<IReadOnlyDictionary<string,PreflightObject?>> ReadRootAsync(
        IReadOnlyList<string> paths,CancellationToken ct)
    {
        if(_scope is { } scope)
        {
            var infos=await Guard(()=>scope.GetInfosAsync(paths,ct));
            return infos.ToDictionary(x=>x.Key,x=>x.Value is null?null:Mutable(ConvertInfo(x.Value)),StringComparer.Ordinal);
        }
        var result=new Dictionary<string,PreflightObject?>(StringComparer.Ordinal);
        foreach(var path in paths)
        {
            var rev=await V2Engine.RevisionAsync(_testStore!,path,ct);
            if(rev?.StartsWith("unknown-",StringComparison.Ordinal)==true)
                throw new SyncSafetyException("Unknown remote revision: "+path);
            result.Add(path,rev is null?null:new PreflightObject(path,default,null,rev,false));
        }
        return result;
    }
    internal async Task<PreflightObject[]> ListAsync(string directory,Func<string,bool> accept,
        bool mutable,CancellationToken ct)
    {
        PreflightObject[] items;
        if(_scope is { } scope)
        {
            var list=await Guard(()=>scope.ListAsync(directory,ct));
            items=list.Where(f=>accept(f.Path)).Select(ConvertInfo).ToArray();
            if(mutable)foreach(var item in items)Mutable(item);
        }
        else
        {
            var list=await _testStore!.ListAsync(directory,ct);
            items=list.Where(f=>accept(f.Path)).Select(f=>new PreflightObject(f.Path,f.ModifiedUtc,null,null,false)).ToArray();
            if(mutable)
                for(var i=0;i<items.Length;i++)
                {
                    var token=await V2Engine.RevisionAsync(_testStore!,items[i].Path,ct);
                    if(token is null || token.StartsWith("unknown-",StringComparison.Ordinal))
                        throw new SyncSafetyException("Listed device pointer changed or has no revision: "+items[i].Path);
                    items[i]=items[i] with {Revision=token};
                }
        }
        if(items.Select(x=>x.Path).Distinct(StringComparer.Ordinal).Count()!=items.Length)
            throw new SyncSafetyException("Ambiguous remote inventory: "+directory);
        return items.OrderBy(x=>x.Path,StringComparer.Ordinal).ToArray();
    }
    internal Task<bool> DownloadAsync(string path,string destination,CancellationToken ct)
        =>_scope is { } scope?Guard(()=>scope.DownloadAsync(path,destination,ct)):_testStore!.DownloadAsync(path,destination,ct);

    internal async Task<string> ReadWorkingHashAsync(PreflightObject? item,string path,CancellationToken ct)
    {
        if(item is not null && _cache.TryHash(_cloud.CloudId,item,out var cached))
        {_reused++;return cached!;}
        var temp=Temp();
        try
        {
            var found=await DownloadAsync(path,temp,ct);
            if(found!=(item is not null))throw new SyncSafetyException("Working KDBX changed during observation: "+_cloud.Name);
            if(!found)return "";
            KdbxInspector.VerifyPublicHeader(temp);
            var sha=Hashes.Sha256(temp);
            if(PreflightContentCache.CanReuse(item!))_pendingHashes.Add((item!,sha));
            return sha;
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    private static string Temp()=>Path.Combine(Path.GetTempPath(),"kps-preflight-read-"+Guid.NewGuid().ToString("N")+".tmp");
    internal async Task<T[]> ReadManyJsonAsync<T>(IReadOnlyList<PreflightObject> items,JsonTypeInfo<T> type,
        CancellationToken ct) where T:class
    {
        var result=new T[items.Count];
        // Bounded batch size and temporary storage; never recursively fetch a
        // versions directory containing potentially large encrypted backups.
        for(var offset=0;offset<items.Count;offset+=24)
        {
            ct.ThrowIfCancellationRequested();
            var pending=new List<(int Index,PreflightObject Item,string Temp)>();
            try
            {
                for(var i=offset;i<Math.Min(items.Count,offset+24);i++)
                {
                    var item=items[i];
                    if(_cache.TryJson(_cloud.CloudId,item,out var bytes))
                    {
                        _reused++;
                        result[i]=Parse(bytes!,type);
                    }
                    else pending.Add((i,item,Temp()));
                }
                if(pending.Count>0)
                {
                    if(_scope is { } scope)
                    {
                        var requests=pending.Select(x=>new CloudDownloadRequest(x.Item.Path,x.Temp)).ToArray();
                        var downloaded=await Guard(()=>scope.DownloadManyAsync(requests,ct));
                        if(downloaded.Count!=pending.Count || downloaded.Any(x=>!x.Found))
                            throw new SyncSafetyException("Listed metadata disappeared during batch download: "+_cloud.Name);
                    }
                    else foreach(var entry in pending)
                        if(!await _testStore!.DownloadAsync(entry.Item.Path,entry.Temp,ct))
                            throw new SyncSafetyException("Listed metadata disappeared: "+entry.Item.Path);
                    foreach(var entry in pending)
                    {
                        if(new FileInfo(entry.Temp).Length>MaxJsonBytes)
                            throw new SyncSafetyException("Remote metadata exceeds size limit: "+entry.Item.Path);
                        var bytes=await File.ReadAllBytesAsync(entry.Temp,ct);
                        result[entry.Index]=Parse(bytes,type);
                        if(PreflightContentCache.CanReuse(entry.Item) && _pendingBytes+bytes.Length<=32L*1024*1024)
                        {
                            _pendingJson.Add((entry.Item,bytes));_pendingBytes+=bytes.Length;
                        }
                    }
                }
            }
            finally{foreach(var entry in pending)if(File.Exists(entry.Temp))File.Delete(entry.Temp);}
        }
        return result;
    }
    private static T Parse<T>(byte[] bytes,JsonTypeInfo<T> type) where T:class
        {
        var span=bytes.AsSpan();
        if(span.Length>=3 && span[0]==0xef && span[1]==0xbb && span[2]==0xbf)span=span[3..];
        return JsonSerializer.Deserialize(span,type)??throw new SyncSafetyException("Empty remote metadata");
    }

    // Every managed logical read starts a fresh observation. No public refresh is needed.
    internal void Refresh(){}
    internal static bool SameInventory(IEnumerable<PreflightObject> first,IEnumerable<PreflightObject> second)
        =>first.OrderBy(x=>x.Path,StringComparer.Ordinal).SequenceEqual(second.OrderBy(x=>x.Path,StringComparer.Ordinal));
    internal void CommitVerifiedContent()
    {
        foreach(var (item,bytes) in _pendingJson)_cache.SaveJson(_cloud.CloudId,item,bytes);
        foreach(var (item,sha) in _pendingHashes)_cache.SaveHash(_cloud.CloudId,item,sha);
        _pendingJson.Clear();_pendingHashes.Clear();_pendingBytes=0;
    }
    internal string MetricsLine()
    {
        var m=_scope?.Metrics;
        return m is null?"":$"{_cloud.Name}: HTTP={m.HttpRequests}, CLI={m.CliInvocations}, cache hits={m.CacheHits}, reused content={_reused}, downloaded={m.DownloadedPayloadBytes} B, elapsed={_clock.ElapsedMilliseconds} ms.";
    }
    public void Dispose()
    {
        try{if(_scope is not null)_scope.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        finally{_testStore?.Dispose();}
    }
}

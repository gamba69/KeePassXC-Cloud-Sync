using System.Globalization;

namespace KeyPassXCCloudSync;

internal sealed record UsbBackupSettings(bool Enabled=false,string VolumeSerial="",string VolumeLabel="",
    string Folder=".",int IntervalDays=7,int KeepCopies=10)
{
    internal void Validate()
    {
        if(Enabled && (VolumeSerial.Length!=8 || !uint.TryParse(VolumeSerial,NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,out var serial) || serial==0))
            throw new FormatException("Сначала выберите резервный носитель.");
        if(IntervalDays is <1 or >3650 || KeepCopies is <1 or >999)
            throw new FormatException("Invalid USB backup interval or retention.");
        _=Parts(Folder);
    }
    internal static string[] Parts(string folder)
    {
        if(folder==".")return [];
        var parts=folder.Replace('\\','/').Split('/');
        if(parts.Any(p=>p.Length==0 || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') || p.StartsWith(' ') ||
            p.IndexOfAny([':', '*', '?', '"', '<', '>', '|'])>=0 || p.Any(char.IsControl)))
            throw new FormatException("Unsafe USB backup folder.");
        return parts;
    }
}

internal sealed record UsbBackupVolume(string Root,string Serial,string Label);
internal interface IUsbBackupVolumes
{
    UsbBackupVolume? Read(string root);
    UsbBackupVolume? Find(string serial);
}

// Only final, verified files with recognized names participate in retention and scheduling.
internal static class UsbBackupService
{
    private const string TimestampFormat="yyyy-MM-dd HH-mm-ss";
    private const string LegacyTimestampFormat="yyyyMMdd'T'HHmmssfffffff'Z'";
    internal sealed record Result(string Path,string? CleanupError);
    private sealed record Entry(string Path,DateTimeOffset Created);

    internal static bool IsDue(DateTimeOffset? last,DateTimeOffset now,int days) =>
        last is null || now-last.Value>=TimeSpan.FromDays(days);

    internal static Result? CreateIfDue(string localFile,string root,UsbBackupSettings settings,
        Func<bool> stillAttached,CancellationToken ct,Func<DateTimeOffset>? clock=null)
    {
        settings.Validate();
        if(!settings.Enabled)return null;
        clock??=()=>DateTimeOffset.UtcNow;
        void CheckVolume()
        {
            ct.ThrowIfCancellationRequested();
            if(!stillAttached())throw new IOException("Backup volume is no longer available.");
        }
        CheckVolume();
        localFile=Path.GetFullPath(localFile);
        try
        {
            var attributes=File.GetAttributes(localFile);
            if((attributes&FileAttributes.Directory)!=0)throw new IOException("KDBX path is a directory.");
        }
        catch(FileNotFoundException){return null;}
        catch(DirectoryNotFoundException){return null;}
        var dir=Path.GetFullPath(root);
        // Never traverse junctions/symlinks, including an ancestor of the chosen folder.
        VerifyDirectory(dir);
        foreach(var part in UsbBackupSettings.Parts(settings.Folder))
        {
            CheckVolume();
            dir=Path.Combine(dir,part);
            Directory.CreateDirectory(dir);
            VerifyDirectory(dir);
        }
        var stem=Path.GetFileNameWithoutExtension(localFile);
        var existing=Enumerate(dir,stem);
        if(!IsDue(existing.Count==0?null:existing.Max(x=>x.Created),clock(),settings.IntervalDays))return null;
        CheckVolume();
        var temporary=Path.Combine(dir,".kpcs-usb-"+Guid.NewGuid().ToString("N")+".tmp");
        var ownsTemporary=false;
        string destination;
        try
        {
            KdbxInspector.VerifyPublicHeader(localFile);
            var before=Hashes.Sha256(localFile);
            using(var input=new FileStream(localFile,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                ownsTemporary=true;
                var buffer=new byte[128*1024];
                int count;
                while((count=input.Read(buffer,0,buffer.Length))>0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer,0,count);
                }
                output.Flush(flushToDisk:true);
            }
            KdbxInspector.VerifyPublicHeader(temporary);
            if(!StringComparer.Ordinal.Equals(before,Hashes.Sha256(temporary)) ||
               !StringComparer.Ordinal.Equals(before,Hashes.Sha256(localFile)))
                throw new IOException("KDBX changed during backup; copy rejected.");
            CheckVolume();
            VerifyFolder(root,settings.Folder);
            var basename=Path.Combine(dir,stem+" "+clock().LocalDateTime.ToString(TimestampFormat,CultureInfo.InvariantCulture));
            for(var number=1;;number++)
            {
                var suffix=number==1?"":"-"+number.ToString(CultureInfo.InvariantCulture);
                destination=basename+suffix+".kdbx";
                try
                {
                    File.Move(temporary,destination,false);
                    break;
                }
                catch(IOException) when(File.Exists(destination))
                {
                    CheckVolume();
                    VerifyFolder(root,settings.Folder);
                }
            }
            ownsTemporary=false;
        }
        finally
        {
            // Do not touch a different volume which might have inherited the drive letter.
            if(ownsTemporary)
                try{if(stillAttached()){VerifyFolder(root,settings.Folder);File.Delete(temporary);}}
                catch(IOException){}catch(UnauthorizedAccessException){}
        }
        try
        {
            CheckVolume();
            foreach(var old in Enumerate(dir,stem).OrderByDescending(x=>x.Created).Skip(settings.KeepCopies))
            {
                CheckVolume();
                VerifyFolder(root,settings.Folder);
                if((File.GetAttributes(old.Path)&FileAttributes.ReparsePoint)!=0)
                    throw new IOException("Backup file is a link: "+old.Path);
                File.Delete(old.Path);
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return new(destination,ex.Message);
        }
        return new(destination,null);
    }

    private static void VerifyFolder(string root,string folder)
    {
        var dir=Path.GetFullPath(root);
        VerifyDirectory(dir);
        foreach(var part in UsbBackupSettings.Parts(folder))
        {
            dir=Path.Combine(dir,part);
            VerifyDirectory(dir);
        }
    }
    private static void VerifyDirectory(string directory)
    {
        var a=File.GetAttributes(directory);
        if((a&FileAttributes.Directory)==0 || (a&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Unsafe backup directory: "+directory);
    }
    private static bool TryReadLocalTime(ReadOnlySpan<char> stamp,out DateTimeOffset created)
    {
        created=default;
        if(stamp.Length>TimestampFormat.Length)
        {
            var suffix=stamp[TimestampFormat.Length..];
            if(suffix.Length<2 || suffix[0]!='-' || suffix[1]=='0' ||
               !int.TryParse(suffix[1..],NumberStyles.None,CultureInfo.InvariantCulture,out var number) || number<2)
                return false;
            stamp=stamp[..TimestampFormat.Length];
        }
        return DateTimeOffset.TryParseExact(stamp,TimestampFormat,CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal,out created);
    }

    private static List<Entry> Enumerate(string directory,string stem)
    {
        var entries=new List<Entry>();
        var prefix=stem+" ";
        var legacyPrefix=stem+"-usb-";
        foreach(var path in Directory.EnumerateFiles(directory,"*.kdbx",SearchOption.TopDirectoryOnly))
        {
            if(!path.EndsWith(".kdbx",StringComparison.OrdinalIgnoreCase))continue;
            var name=Path.GetFileNameWithoutExtension(path);
            DateTimeOffset created;
            if(name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
            {
                if(!TryReadLocalTime(name.AsSpan(prefix.Length),out created))continue;
            }
            else if(!name.StartsWith(legacyPrefix,StringComparison.OrdinalIgnoreCase) ||
                !DateTimeOffset.TryParseExact(name.AsSpan(legacyPrefix.Length),LegacyTimestampFormat,CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out created))continue;
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)continue;
            entries.Add(new(path,created));
        }
        return entries;
    }
}

internal static class UsbBackupLoop
{
    internal static async Task RunAsync(IUsbBackupVolumes volumes,SemaphoreSlim gate,Func<AppOptions?> current,
        Action<string,string> notify,CancellationToken ct)
    {
        UsbBackupSettings? previous=null;
        string? previousFile=null;
        var nextAttempt=DateTimeOffset.MinValue;
        var warned=false;
        void Report(AppOptions cfg,string title,string detail,bool error)
        {
            try
            {
                var log=new SyncLog(cfg);
                if(error)log.Warn(title+": "+detail);else log.Info(title+": "+detail);
            }
            catch(IOException){}catch(UnauthorizedAccessException){}
            try{notify(title,detail);}catch(Exception){/* Backup success does not depend on UI. */}
        }
        try
        {
            while(!ct.IsCancellationRequested)
            {
                var cfg=current();
                if(cfg?.UsbBackup!=previous || cfg?.LocalFile!=previousFile)
                {
                    previous=cfg?.UsbBackup;previousFile=cfg?.LocalFile;
                    nextAttempt=DateTimeOffset.MinValue;warned=false;
                }
                if(cfg is not null && cfg.UsbBackup.Enabled && DateTimeOffset.UtcNow>=nextAttempt)
                {
                    try
                    {
                        var volume=volumes.Find(cfg.UsbBackup.VolumeSerial);
                        if(volume is null){warned=false;}
                        else if(await gate.WaitAsync(0,ct))
                        {
                            try
                            {
                                if(ReferenceEquals(current(),cfg))
                                {
                                    bool Attached()=>string.Equals(volumes.Read(volume.Root)?.Serial,volume.Serial,StringComparison.OrdinalIgnoreCase);
                                    var result=UsbBackupService.CreateIfDue(cfg.LocalFile,volume.Root,cfg.UsbBackup,Attached,ct);
                                    warned=false;
                                    if(result is not null)
                                    {
                                        var error=result.CleanupError;
                                        Report(cfg,error is null?"USB: резервная копия создана":"USB: копия создана, ошибка очистки",
                                            result.Path+(error is null?"":"\n"+error),error is not null);
                                    }
                                }
                            }
                            finally{gate.Release();}
                        }
                    }
                    catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
                    catch(Exception ex)
                    {
                        nextAttempt=DateTimeOffset.UtcNow.AddMinutes(1);
                        if(!warned){Report(cfg,"USB: ошибка резервного копирования",ex.Message,true);warned=true;}
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(10),ct);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
    }
}

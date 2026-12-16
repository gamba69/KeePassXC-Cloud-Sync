using System.Diagnostics;

namespace KeyPassXCCloudSync;

// All child-process creation, environment variables, and timeouts reside in the OS adapter.
internal sealed class WindowsCliRunner : IPlatformCliRunner
{
    public async Task<string> RunProtonAsync(string executable,int timeoutSeconds,
        CancellationToken cancellationToken,params string[] arguments)
    {
        using var process=new Process();
        process.StartInfo.FileName=executable;
        process.StartInfo.UseShellExecute=false;
        process.StartInfo.CreateNoWindow=true;
        process.StartInfo.RedirectStandardOutput=true;
        process.StartInfo.RedirectStandardError=true;
        foreach(var argument in arguments)process.StartInfo.ArgumentList.Add(argument);
        process.StartInfo.Environment["PROTON_DRIVE_LOG_LEVEL"]="ERROR";
        try
        {
            if(!process.Start())throw ProtonCliFailure.Launch(0);
        }
        catch(System.ComponentModel.Win32Exception e){throw ProtonCliFailure.Launch(e.NativeErrorCode);}
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var stdout=process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr=process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output=await stdout;
            var diagnostic=await stderr;
            if(process.ExitCode!=0)
                throw ProtonCliFailure.Exit(process.ExitCode,diagnostic,arguments);
            return output;
        }
        catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            TryKill(process);
            throw ProtonCliFailure.Timeout(timeoutSeconds,arguments);
        }
        catch
        {
            TryKill(process);
            throw;
        }
    }
    private static void TryKill(Process process)
    {
        try{if(!process.HasExited)process.Kill(entireProcessTree:true);}
        catch(InvalidOperationException){}
        catch(System.ComponentModel.Win32Exception){}
    }
}

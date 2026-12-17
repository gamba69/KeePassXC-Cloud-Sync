using KeePassXC.CloudTransport;

namespace KeyPassXCCloudSync;

// Compatibility platform hook. Production connections use the package runner directly.
internal sealed class WindowsCliRunner : IPlatformCliRunner
{
    public async Task<string> RunProtonAsync(string executable,int timeoutSeconds,
        CancellationToken cancellationToken,params string[] arguments)
    {
        try{return await new ProcessCloudCliRunner().RunAsync(executable,
            TimeSpan.FromSeconds(timeoutSeconds),cancellationToken,arguments);}
        catch(KeePassXC.CloudTransport.CloudTransportException e){throw CloudStoreFactory.Convert(e);}
        catch(CloudSafetyException e){throw CloudStoreFactory.Convert(e);}
    }
}

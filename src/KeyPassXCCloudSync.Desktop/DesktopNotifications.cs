using Avalonia.Controls;

namespace KeyPassXCCloudSync;

// Platform-independent intent; Linux/macOS backends will implement this contract.
internal interface IDesktopNotifier : IDisposable
{
    void Send(Window owner, string title, string message);
}

internal sealed class UnsupportedDesktopNotifier : IDesktopNotifier
{
    public void Send(Window owner, string title, string message) =>
        throw new PlatformNotSupportedException("Native desktop notifications are not yet implemented on this platform.");
    public void Dispose() { }
}

// Same platform notification service as update and authentication messages.
// Never change sync state or make a successful hide depend on toast delivery.
internal static class BackgroundNotification
{
    internal static void Send(IDesktopNotifier notifier,Window owner,bool? syncEnabled,bool shuttingDown)
    {
        if(shuttingDown)return;
        var message=UiLang.T("Приложение продолжает работу в фоновом режиме.");
        if(syncEnabled is true)
            message+=" "+UiLang.T("Синхронизация KDBX включена.");
        else if(syncEnabled is false)
            message+=" "+UiLang.T("Синхронизация KDBX остаётся выключенной.");
        message+=" "+UiLang.T("Откройте окно через значок в трее.");
        try{notifier.Send(owner,"KeyPassXC Cloud Sync",message);}
        catch(Exception){/* Native notification failure must not affect background work. */}
    }
}

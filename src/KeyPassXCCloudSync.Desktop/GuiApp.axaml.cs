using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace KeyPassXCCloudSync;

public sealed partial class GuiApp : Application
{
    // Headless CI tests create real visual trees, but MUST NOT start the sync engine.
    internal static bool UiSmokeMode {get;set;}
    internal static string ConfigPath="";
    internal ShellWindow? Shell;
    internal EngineHost? Engine;
    internal bool HasRunningEngine=>Engine is not null;
    private TrayIcon? _tray;
    private NativeMenuItem? _trayTitle,_trayStatus;
    private NativeMenuItem? _trayOpen,_traySync,_trayExit,_trayUpdate;
    private bool _updateExitPending;
    internal IDesktopNotifier Notifications { get; private set; } = new UnsupportedDesktopNotifier();
    private readonly Dictionary<string, WindowIcon> _icons=new();
    private readonly Dictionary<(string Key,bool Dark,bool Enabled),Bitmap> _trayArtwork=new();
    private AppState? _lastTrayState;
    private DispatcherTimer? _trayThemeTimer;
    private bool _lastLightTaskbar;
    private bool _allowExit;
    private bool _exitConfirmationOpen;
    private bool _configured;
    private readonly Dictionary<string,DateTimeOffset> _authNotifyAfter=new(StringComparer.OrdinalIgnoreCase);
    internal void SnoozeAuth(string cloud)=>_authNotifyAfter[cloud]=DateTimeOffset.UtcNow.AddHours(24);
    private void MaybeNotifyAuth(AppState state)
    {
        if(Shell is null)return;
        var now=DateTimeOffset.UtcNow;
        var configured=Engine?.Current?.Clouds.Select(c=>c.Name) ?? Array.Empty<string>();
        var missing=ConfiguredCloudStatuses.Select(configured,state)
            .Where(x=>x.Status.State is "NEEDS_AUTH" or "AUTH_ERROR")
            .Select(x=>x.Name).Where(n=>!_authNotifyAfter.TryGetValue(n,out var later)||now>=later).ToArray();
        if(missing.Length==0)return;
        // One grouped notification, never one popup for every cloud.
        foreach(var name in missing)_authNotifyAfter[name]=now.AddHours(1);
        try{Notifications.Send(Shell,UiLang.T("KeyPassXC Cloud Sync — требуется авторизация"),
            string.Join(", ",missing)+UiLang.T(". Откройте вкладку «Облака» для настройки доступа."));}
        catch(Exception){/* toast failure must not interfere with sync */}
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if(UpdateHelperBootstrap.Arguments is { } workerArgs &&
            ApplicationLifetime is IClassicDesktopStyleApplicationLifetime workerLifetime)
        {
            workerLifetime.ShutdownMode=ShutdownMode.OnMainWindowClose;
            workerLifetime.MainWindow=UpdateOperationWindow.Worker(workerArgs);
            base.OnFrameworkInitializationCompleted();
            return;
        }
        if(UiSmokeMode)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }
        if(ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode=ShutdownMode.OnExplicitShutdown;
            _configured=File.Exists(ConfigPath);
            Shell=new ShellWindow(this,ConfigPath);
            desktop.MainWindow=Shell;
            bool trayReady=false;
            try{SetupTray();trayReady=true;}
            catch(Exception ex)
            {
                // Keep the main window visible even if Windows Shell refused
                // the tray registration. User must never be left with no UI.
                Dispatcher.UIThread.Post(()=>Shell?.ShowProblem("Значок трея недоступен",
                    UiErrorDisplay.Present(ex)));
            }
            if(_configured && DesktopPlatform.Current.BackgroundRequested && trayReady)
            {
                // Only explicitly requested background launches are hidden.
                // Never hide the window when tray setup did not succeed.
                Shell.ShowInTaskbar=false;
                Shell.WindowState=WindowState.Minimized;
                bool startupHidden=false;
                Shell.Opened+=(_,_)=>{if(!startupHidden){startupHidden=true;Shell.Hide();}};
            }
            else if(!_configured)Shell.Opened+=(_,_)=>Shell.NavigateTo(3);
            // [X] and [-] must run the same hide/geometry persistence path.
            // Never capture minimized Bounds: Shell keeps the last normal frame.
            Shell.Closing+=(_,e)=>
            {
                if(_allowExit)Shell.FlushWindowPlacement();
                else
                {
                    e.Cancel=true;
                    if(trayReady)HideMainWindowToTray();
                    else Shell.WindowState=WindowState.Minimized;
                }
            };
            // Avalonia 12 WindowState is a DirectProperty; PropertyChanged still reports it.
            Shell.PropertyChanged+=(_,e)=>
            {
                if(e.Property==Window.WindowStateProperty &&
                   Shell.WindowState==WindowState.Minimized && trayReady)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if(!_allowExit && Shell?.WindowState==WindowState.Minimized)
                            HideMainWindowToTray();
                    });
                }
            };
            Engine=new EngineHost(ConfigPath);
            Engine.UsbBackupNotification+=(title,detail)=>Dispatcher.UIThread.Post(()=>
            {
                if(Shell is not { } shell || _allowExit || _updateExitPending)return;
                try{Notifications.Send(shell,UiLang.T(title),detail);}
                catch(Exception){/* Notification failure must not affect backups. */}
            });
            Engine.ErrorReported+=(title,detail)=>Dispatcher.UIThread.Post(()=>Shell?.ShowProblem(title,detail));
            Engine.SharedConfigurationReloaded+=()=>Dispatcher.UIThread.Post(()=>
            {
                try
                {
                    Engine?.ApplyConfig(AppOptions.Load(ConfigPath));
                    Shell?.ReloadSharedConfiguration();
                }
                catch(Exception ex){Shell?.ShowProblem("Обновление топологии",ex.Message);}
            });
            Engine.ProgressUpdated+=()=>Dispatcher.UIThread.Post(()=>Shell?.RefreshLiveStatus());
            Engine.Updated+=state=> Dispatcher.UIThread.Post(()=>
            {
                Shell?.UpdateStatus(state);
                UpdateTray(state);
                MaybeNotifyAuth(state);
            });
            Engine.Start();
            StartUpdates();
            Shell?.NavigateTo(0); // refresh the switch once Current is initialized
            DesktopPlatform.Current.BindActivation(()=>OpenWindow());
            if(_configured)
            {
                try{UpdateTray(SyncStorage.LoadState(AppOptions.Load(ConfigPath).StateFile));}
                catch(Exception ex){UpdateTray(null);Shell?.ShowProblem("Ошибка конфигурации",ex.Message);}
            }
            else UpdateTray(null);
        }
        base.OnFrameworkInitializationCompleted();
    }
    private WindowIcon Icon(string type)
    {
        if(_icons.TryGetValue(type,out var found))return found;
        using var stream=AssetLoader.Open(new Uri($"avares://KeyPassXCCloudSync/Assets/CloudSync_{type}.ico"));
        return _icons[type]=new WindowIcon(stream);
    }
    // Keep the fixed product/version line separate from the live status.
    // Native tray menu presenters can cap their width; a single concatenated
    // header clips longer translations and the cloud count.
    internal static NativeMenu CreateTrayHeader(out NativeMenuItem title,out NativeMenuItem status)
    {
        var menu=new NativeMenu();
        title=new NativeMenuItem("KeyPassXC Cloud Sync "+BuildInfo.Version){IsEnabled=false};
        menu.Items.Add(title);
        status=new NativeMenuItem(UiLang.T("Ожидание проверки")){IsEnabled=false};
        menu.Items.Add(status);
        menu.Items.Add(new NativeMenuItemSeparator());
        return menu;
    }
    internal static string FormatTrayMenuStatus(string label,int healthy,int total)
    {
        // Use concise menu labels; the tooltip below retains the full detail.
        var compact=label switch
        {
            "Ошибка / облака недоступны"=>"Ошибка",
            "Часть облаков требует внимания"=>"Требуется внимание",
            "KDBX на паузе · топология активна"=>"KDBX на паузе",
            _=>label
        };
        return $"{healthy}/{total} {UiLang.T("облаков")} · {UiLang.T(compact)}";
    }

    private void RefreshTrayMenuIcons()
    {
        var dark=ActualThemeVariant==ThemeVariant.Dark;
        foreach(var (item,key) in new[]{(_trayTitle,"brand"),(_trayOpen,"open"),(_traySync,"sync"),(_trayUpdate,"update"),(_trayExit,"exit")})
        {
            if(item is null)continue;
            var enabled=key=="brand" || item.IsEnabled;
            var cacheKey=(key,dark,enabled);
            try
            {
                if(!_trayArtwork.TryGetValue(cacheKey,out var bitmap))
                    _trayArtwork[cacheKey]=bitmap=TrayMenuArtwork.Render(key,dark,enabled);
                if(!ReferenceEquals(item.Icon,bitmap))item.Icon=bitmap;
            }
            catch(Exception)
            {
                // Optional artwork must never prevent tray registration or sync.
                item.Icon=null;
            }
        }
    }

    private void SetupTray()
    {
        // A single Avalonia TrayIcon owns the notification-area icon and
        // its theme-aware managed popup menu. Toast delivery does NOT
        // interact with Shell_NotifyIcon or this tray identity.
        Notifications=DesktopPlatform.Current.CreateNotifier();
        var menu=CreateTrayHeader(out var title,out var status);
        _trayTitle=title;
        _trayStatus=status;
        _trayOpen=new NativeMenuItem(UiLang.T("Открыть KeyPassXC Cloud Sync"));_trayOpen.Click+=(_,_)=>OpenWindow();
        _traySync=new NativeMenuItem(UiLang.T("Синхронизировать сейчас"));_traySync.Click+=(_,_)=>{if(Engine?.SyncEnabled==true)Engine.Wake();};
        _trayExit=new NativeMenuItem(UiLang.T("Выход"));_trayExit.Click+=(_,_)=>_=RequestExitAsync();
        _trayUpdate=new NativeMenuItem(UiLang.T("Обновлений нет")){IsEnabled=false};
        _trayUpdate.Click+=(_,_)=>_=ConfirmTrayUpdateAsync();
        menu.Items.Add(_trayOpen);menu.Items.Add(_traySync);menu.Items.Add(_trayUpdate);
        menu.Items.Add(new NativeMenuItemSeparator());menu.Items.Add(_trayExit);
        RefreshTrayMenuIcons();
        _lastLightTaskbar=IsLightTaskbar();
        _tray=new TrayIcon{ Icon=NormalTrayIcon(),ToolTipText="KeyPassXC Cloud Sync "+BuildInfo.Version+" · "+UiLang.T("настройка"),Menu=menu};
        _tray.Clicked+=(_,_)=>OpenWindow();
        TrayIcon.SetIcons(this,new TrayIcons{_tray});
        // Reapply after the tray handler is attached: the Shell can keep the
        // previously registered icon until the first explicit property update.
        Dispatcher.UIThread.Post(()=>UpdateTray(_lastTrayState),DispatcherPriority.Background);
        // Windows allows changing system taskbar light/dark independently from app theme.
        _trayThemeTimer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(5)};
        _trayThemeTimer.Tick+=(_,_)=>
        {
            var light=IsLightTaskbar();
            if(light!=_lastLightTaskbar){_lastLightTaskbar=light;UpdateTray(_lastTrayState);}
            RefreshTrayMenuIcons(); // system app theme and disabled-command changes
        };
        _trayThemeTimer.Start();
    }
    internal void RefreshTrayLanguage()
    {
        if(_trayOpen is not null)_trayOpen.Header=UiLang.T("Открыть KeyPassXC Cloud Sync");
        if(_traySync is not null)_traySync.Header=UiLang.T("Синхронизировать сейчас");
        if(_trayExit is not null)_trayExit.Header=UiLang.T("Выход");
        if(_trayUpdate is not null)_trayUpdate.Header=UiLang.T(UpdateService.IsReady?
            (UpdateService.IsReinstallReady?"Переустановить…":"Установить обновление…"):
            "Обновлений нет");
        UpdateTray(_lastTrayState);
    }
    private void HideMainWindowToTray()
    {
        if(_allowExit || Shell is not { } shell || !shell.IsVisible)return;
        // Startup-to-tray has no taskbar window and must remain silent.
        // IsVisible above also makes a second queued minimize/close a no-op.
        var wasInTaskbar=shell.ShowInTaskbar;
        shell.SuspendPlacementForHide();
        shell.ShowInTaskbar=false;
        shell.Hide();
        if(wasInTaskbar)
            BackgroundNotification.Send(Notifications,shell,Engine?.Current?.SyncEnabled,
                _allowExit || _exitConfirmationOpen || _updateExitPending);
    }

    internal void OpenWindow(int tab=-1)
    {
        // Keep the exit confirmation as the only visible KeePassSync window.
        if(_exitConfirmationOpen || Shell is null)return;
        var alreadyOpen=Shell.IsVisible && Shell.WindowState!=WindowState.Minimized;
        if(!alreadyOpen)Shell.PrepareForOpening();
        Shell.ShowInTaskbar=true;
        // A maximized state is applied only after Windows has shown the window.
        Shell.Show();
        // Window re-creation/hide-to-tray can reset the taskbar icon and overlay.
        Shell.RefreshTaskbarBrandStatus();
        if(!alreadyOpen)Shell.RestoreOpeningWindowState();
        Shell.Activate();
        if(tab>=0)Shell.NavigateTo(tab);
    }
    internal void SetTheme(string name)
    {
        RequestedThemeVariant=name switch{"Тёмная"=>ThemeVariant.Dark,"Светлая"=>ThemeVariant.Light,_=>ThemeVariant.Default};
        Shell?.RefreshTheme();
        RefreshTrayMenuIcons();
    }
    // Windows renders native caption text according to its app-window theme, not
    // Avalonia's RequestedThemeVariant and not the taskbar theme. This setting is
    // intentionally independent of KeePassSync's light/dark content theme.
    internal bool IsDarkWindowsCaption()=>DesktopPlatform.Current.Appearance.IsDarkCaption(
        RequestedThemeVariant==ThemeVariant.Light);

    private bool IsLightTaskbar()=>DesktopPlatform.Current.Appearance.IsLightTaskbar(
        RequestedThemeVariant==ThemeVariant.Light);
    private WindowIcon NormalTrayIcon()=>Icon(IsLightTaskbar()?"black":"white");


    internal void UpdateTray(AppState? state)
    {
        _lastTrayState=state;
        if(_traySync is not null)_traySync.IsEnabled=Engine?.SyncEnabled==true;
        RefreshTrayMenuIcons();
        var paused=Engine?.SyncEnabled==false;
        // Count configured connections, NOT historical entries in state.json.
        // Old/renamed/deleted clouds may still have cached success/error states.
        var configured=Engine?.Current?.Clouds.Select(c=>c.Name) ?? Array.Empty<string>();
        var active=ConfiguredCloudStatuses.Select(configured,state);
        var total=active.Count;
        var healthy=active.Count(x=>CloudHealthPresentation.IsHealthy(x.Status.State));
        var failed=active.Count(x=>CloudHealthPresentation.RequiresAttention(x.Status.State));
        var conflict=state?.Conflict==true || state?.Result=="CONFLICT";
        var severity=CloudHealthPresentation.Severity(state,active,paused);
        var fatal=severity==BrandStatus.Error;
        var warning=severity==BrandStatus.Warning;
        // One decision for tray and taskbar: no inconsistent icons after errors,
        // reconnection, pausing, or theme changes.
        Shell?.SetTaskbarBrandStatus(severity);
        if(_tray is null)return;
        var next=severity switch
        {
            BrandStatus.Error=>Icon("red"),
            BrandStatus.Warning=>Icon("yellow"),
            _=>NormalTrayIcon()
        };
        if(!ReferenceEquals(_tray.Icon,next))_tray.Icon=next;
        var label=conflict?"Конфликт версий":CloudHealthPresentation.OnlyResourceWait(state,active)?"Ожидание ресурса":
            fatal?"Ошибка / облака недоступны":
            failed>0?"Часть облаков требует внимания":
            paused?"KDBX на паузе · топология активна":
            state?.Result=="SYNCING"?"Передача изменений":
            warning?"Часть облаков требует внимания":
            state?.Result=="SYNCED"?"Синхронизировано":
            File.Exists(ConfigPath)?"Ожидание проверки":"Требуется настройка";
        if(_trayStatus is not null)_trayStatus.Header=FormatTrayMenuStatus(label,healthy,total);
        var database=Shell?.DatabaseName ?? "KDBX";
        var result=$"KeyPassXC Cloud Sync {BuildInfo.Version} · {UiLang.T(label)}\n{database} · {UiLang.T("облака")} {healthy}/{total}";
        var problem=active.FirstOrDefault(c=>CloudHealthPresentation.RequiresAttention(c.Status.State));
        if(problem?.Name is {Length:>0} name)result+="\n"+UiLang.T("Проблема:")+" "+name;
        else if(state?.LastSuccessUtc is { } checkedAt)
            result+="\n"+UiLang.T("Проверено:")+" "+checkedAt.ToLocalTime().ToString("HH:mm:ss");
        _tray.ToolTipText=result.Length>120?result[..120]:result;
    }
    private async Task RequestExitAsync()
    {
        if(_exitConfirmationOpen || _allowExit || Shell is null)return;
        var shell=Shell;
        // The tray exit must NOT open the main window behind its confirmation.
        // Preserve the previous UI state so Cancel is non-destructive.
        var wasVisible=shell.IsVisible && shell.WindowState!=WindowState.Minimized;
        var previousWindowState=shell.WindowState;
        shell.SuspendPlacementForHide();
        _exitConfirmationOpen=true;
        try
        {
            shell.Hide();
            shell.ShowInTaskbar=false;
            if(await MessageDialog.AskStandalone("Выйти из KeyPassXC Cloud Sync?",
                "Синхронизация остановится, приложение закроется. База KDBX, настройки и реквизиты останутся на месте. Для фоновой работы просто сверните окно в трей.",danger:true))
                Exit();
        }
        finally
        {
            _exitConfirmationOpen=false;
            // If the dialog was cancelled, restore only a previously visible main window.
            // A background/tray-only application must stay in the background.
            if(!_allowExit && !_updateExitPending && wasVisible)
            {
                shell.ShowInTaskbar=true;
                if(shell.RememberWindowGeometry)
                {
                    shell.PrepareForOpening();
                    shell.Show();
                    shell.RestoreOpeningWindowState();
                }
                else
                {
                    shell.WindowState=previousWindowState;
                    shell.Show();
                    shell.ResumePlacementAfterHide();
                }
                shell.Activate();
            }
        }
    }
    internal void Exit()
    {
        if(_allowExit || _updateExitPending)return;
        if(UpdateService.IsReady && !UpdateService.IsReinstallReady &&
            UpdateService.Preferences.Installation=="exit")
        {
            _updateExitPending=true;
            _=InstallOnExitAsync();
            return;
        }
        CompleteExit();
    }
    private async Task InstallOnExitAsync()
    {
        await InstallReadyUpdateAsync(false);
        if(!_allowExit)CompleteExit();
    }
    private void CompleteExit()
    {
        _allowExit=true;
        Shell?.FlushWindowPlacement();
        _trayThemeTimer?.Stop();
        _updatesTimer?.Stop();
        Engine?.Dispose();
        Notifications.Dispose();
        if(ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)desktop.Shutdown();
    }
}

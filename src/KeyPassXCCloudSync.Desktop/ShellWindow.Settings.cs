using Avalonia.Controls.Templates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text;

namespace KeyPassXCCloudSync;

internal sealed partial class ShellWindow : Window
{
    private async Task ToggleSyncAsync()
    {
        if(_switchingSync || _saving || _testing)return;
        var host=_app.Engine;
        if(host is null || host.Current is null)
        {
            await MessageDialog.Info(this,"Сначала настройте KeyPassXC Cloud Sync",
                "Сохраните путь к KDBX, каталог данных и хотя бы одно облако.");
            return;
        }
        _switchingSync=true;RefreshCurrentPage();
        host.SetActivationInProgress(true);
        try
        {
            if(host.SyncEnabled)
            {
                if(!await MessageDialog.AskAction(this,"Опасная операция — остановка синхронизации",
                    UiLang.T("ОСТАНОВИТЬ синхронизацию только на этом компьютере?\n\n")+
                    UiLang.T("После остановки изменения KDBX не передаются в облака и не загружаются оттуда. ") +
                    UiLang.T("Обмен топологией и статистикой продолжится, другие ПК продолжат работу. ") +
                    UiLang.T("Версии KDBX могут разойтись.\n\n")+
                    UiLang.T("Перед повторным включением потребуется новая проверка конфликтов."),
                    "Остановить синхронизацию",danger:true))return;
                await host.Gate.WaitAsync();
                try
                {
                    SettingsStore.SetSyncEnabled(_configPath,false);
                    host.ApplyConfig(AppOptions.Load(_configPath),resumeCredentialEdits:false);
                    _draft.SyncEnabled=false;
                }
                finally{host.Gate.Release();}
                _lastResult="KDBX на паузе; обмен топологией и статистикой продолжается.";
            }
            else
            {
                // Unsaved path edits must never be used for a misleading preflight.
                var saved=AppOptions.Load(_configPath);
                if(!SettingsStore.SamePath(_draft.LocalFile,saved.LocalFile) ||
                   !SettingsStore.SamePath(_draft.DataDirectory,saved.DataDirectory))
                {
                    await MessageDialog.Info(this,"Несохранённые пути",
                        "Сначала сохраните изменённые пути KDBX и каталога данных.");
                    return;
                }
                var existingReview=SyncStorage.LoadState(saved.StateFile);
                if(existingReview.ActivationReviewPending &&
                   await Task.Run(()=>ActivationConflictPlan.LocalUnchanged(saved,existingReview)))
                {
                    UpdateStatus(existingReview);NavigateTo(5);
                    await MessageDialog.Info(this,"Требуется согласование версий",
                        "Подготовьте рабочие копии в разделе «История», выполните Merge в KeePassXC и подтвердите результат. Затем снова нажмите «Включить».");
                    return;
                }
                _lastResult="Проверка облаков перед включением…";
                var activationCache=new PreflightContentCache();
                var report=await RunActivationCheckAsync(host,"Проверка облаков перед включением…",saved.Clouds,
                    async (ct,progress)=>
                    {
                        var first=await Task.Run(()=>SyncPreflight.CheckAsync(saved,ct,progress,activationCache),ct);
                        ct.ThrowIfCancellationRequested();
                        return first;
                    });
                var review=report.Review is not null;
                if(review)
                {
                    var description=UiLang.T("Не удалось подтвердить единое продолжение истории версий. Автоматическая перезапись запрещена.")+"\n\n"+
                        UiLang.T("Проверено облаков")+": "+report.VerifiedClouds+" / "+saved.Clouds.Count+"\n"+
                        UiLang.T("Версий для согласования")+": "+report.Review!.Branches.Length+"\n\n"+
                        UiLang.T("Сохранить проверенные версии отдельно и открыть раздел Merge? Синхронизация останется выключенной.");
                    if(!await MessageDialog.AskAction(this,"Требуется согласование версий",description,
                        "Разрешить конфликт",diagnostics:report.Detail))return;
                }
                else
                {
                    if(report.Outcome==PreflightOutcome.Undetermined || existingReview.ActivationReviewPending)
                    {
                        await MessageDialog.Info(this,"Включение запрещено: проверка неполная",
                            (report.Summary??UiLang.T("Не удалось безопасно подготовить версии для согласования."))+"\n\n"+
                            UiLang.T("Проверьте доступ к указанным облакам и повторите включение. Если проблема в истории версий, сохраните все копии KDBX и журнал диагностики; не удаляйте историю и не перезаписывайте базы."),diagnostics:report.Detail);
                        return;
                    }
                    var conflict=report.Outcome==PreflightOutcome.Conflict;
                    var partial=report.UnavailableClouds>0;
                    var heading=conflict?"КОНФЛИКТ БУДЕТ — подтвердите запуск":
                        partial?"Синхронизацию можно включить частично":
                        "КОНФЛИКТА НЕ ОБНАРУЖЕНО — подтвердите запуск";
                    var details=(report.Summary??report.Detail)+"\n\n"+
                        (conflict?UiLang.T("ВНИМАНИЕ: конфликтующие версии будут сохранены отдельно; автоматического объединения и перезаписи не будет.\n\n"):"")+
                        (partial?UiLang.T("Недоступные облака не будут считаться проверенными. Восстановите доступ и запустите проверку подключения; до успешной проверки безопасности данные в них не будут перезаписаны.")+"\n\n":"")+
                        UiLang.T("Включить синхронизацию на этом компьютере?");
                    if(!await MessageDialog.AskAction(this,heading,details,
                        partial?"Включить частично":"Включить синхронизацию",danger:conflict || partial,diagnostics:report.Detail))return;
                }
                var excluded=(report.UnavailableCloudIds??Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
                await RunActivationCheckAsync(host,review?"Подготовка конфликтных копий…":"Повторная проверка перед включением…",
                    review?Array.Empty<CloudOptions>():saved.Clouds,async (ct,progress)=>
                {
                    var current=AppOptions.Load(_configPath);
                    if(current.SyncEnabled)throw new SyncSafetyException("Переключатель изменён в другом процессе.");
                    if(!SettingsStore.SamePath(saved.LocalFile,current.LocalFile) ||
                       !SettingsStore.SamePath(saved.DataDirectory,current.DataDirectory) ||
                       saved.Clouds.Count!=current.Clouds.Count ||
                       saved.Clouds.Where((cloud,index)=>cloud!=current.Clouds[index]).Any())
                        throw new SyncSafetyException("Настройки облаков изменились во время подтверждения. Повторите проверку.");
                    if(review)
                    {
                        // Preparing a local conflict is not permission to synchronize.
                        // Revalidate the local state and each preserved branch by hash.
                        // A future Enable still performs two fresh inspections.
                        var plan=report.Review??throw new SyncSafetyException("Conflict review is no longer available.");
                        await Task.Run(()=>plan.PrepareAsync(current,ct),ct);
                        return report;
                    }
                    var finalReport=await Task.Run(()=>SyncPreflight.CheckAsync(current,ct,progress,activationCache,excluded),ct);
                    ct.ThrowIfCancellationRequested();
                    if(finalReport.Outcome!=report.Outcome ||
                       finalReport.VerifiedClouds!=report.VerifiedClouds ||
                       finalReport.UnavailableClouds!=report.UnavailableClouds ||
                       finalReport.Snapshot!=report.Snapshot)
                        throw new SyncSafetyException(UiLang.T("Состояние KDBX или облаков изменилось после первого анализа. Включение отменено — повторите проверку и подтверждение.\n\n")+finalReport.Detail);
                    ct.ThrowIfCancellationRequested();
                    if(SyncStorage.LoadState(current.StateFile).ActivationReviewPending)
                        throw new SyncSafetyException("Complete the pending manual merge before enabling synchronization.");
                    // Only after the confirmed second check; the deferral is local
                    // scheduling state and does not acknowledge any remote content.
                    if(excluded.Count>0)
                    {
                        var activationState=SyncStorage.LoadState(current.StateFile);
                        CloudErrorPolicy.DeferUnverifiedActivation(activationState,current.Clouds,excluded,DateTimeOffset.UtcNow);
                        SyncStorage.SaveState(current.StateFile,activationState);
                    }
                    SettingsStore.SetSyncEnabled(_configPath,true);
                    host.ApplyConfig(AppOptions.Load(_configPath),resumeCredentialEdits:false);
                    _draft.SyncEnabled=true;
                    _lastResult=UiLang.T(report.UnavailableClouds>0
                        ?"Синхронизация включена частично. Недоступные облака будут проверяться повторно."
                        :"Синхронизация включена после двух успешных сверок.");
                    return finalReport;
                });
                if(review)
                {
                    _lastResult="Требуется согласование версий";
                    UpdateStatus(SyncStorage.LoadState(saved.StateFile));NavigateTo(5);
                    await MessageDialog.Info(this,"Требуется согласование версий",
                        "Подготовьте рабочие копии в разделе «История», выполните Merge в KeePassXC и подтвердите результат. Затем снова нажмите «Включить».");
                }
            }
            _app.UpdateTray(_state);
        }
        catch(OperationCanceledException){_lastResult="Включение отменено.";}
        catch(ActivationCheckTimeoutException e)
        {
            _lastResult=e.Message;
            await MessageDialog.Info(this,"Изменение синхронизации не выполнено",e.Message);
        }
        catch(Exception e){await MessageDialog.Info(this,"Изменение синхронизации не выполнено",UiErrorDisplay.Present(e));}
        finally{host.SetActivationInProgress(false);_switchingSync=false;RefreshCurrentPage();}
    }

    private sealed class ActivationCheckTimeoutException(string message):TimeoutException(message){}

    // Keep the gate until the read-only work really stops. Cancellation must
    // never detach a live check or allow a late result to enable synchronization.
    private async Task<PreflightReport> RunActivationCheckAsync(EngineHost host,string heading,
        IReadOnlyList<CloudOptions> clouds,
        Func<CancellationToken,IProgress<(string CloudId,string Stage)>,Task<PreflightReport>> action)
    {
        using var cancel=new CancellationTokenSource();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        var stage=UiKit.Text("Ожидание завершения фоновых операций…",13);
        var elapsed=UiKit.Text("00:00",12);
        var clock=Stopwatch.StartNew();
        var finished=false;
        var acquired=false;
        var dialog=new Window
        {
            Title=UiLang.T(heading),Width=460,MinWidth=390,SizeToContent=SizeToContent.Height,
            CanResize=false,CanMinimize=false,ShowInTaskbar=false,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Background=UiKit.DialogBackground
        };
        AppWindowIcons.Attach(dialog);
        void RequestCancel()
        {
            if(finished)return;
            cancel.Cancel();
            stage.Text=UiLang.T("Отмена проверки…");
        }
        var button=UiKit.Button("Отмена",RequestCancel,icon:"cancel");
        button.HorizontalAlignment=HorizontalAlignment.Right;
        var content=UiKit.Stack(12);
        content.Children.Add(UiKit.Text(heading,15,true));
        content.Children.Add(stage);
        content.Children.Add(new ProgressBar{IsIndeterminate=true,Height=8});
        var cloudRows=UiKit.Stack(6);
        var cloudStages=new Dictionary<string,TextBlock>(StringComparer.Ordinal);
        foreach(var cloud in clouds)
        {
            var row=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto"),ColumnSpacing=8};
            var name=UiKit.Text(cloud.Name,12,true);
            name.Text=cloud.Name;
            var status=UiKit.Text("Ожидает проверки",12);
            cloudStages[cloud.CloudId]=status;
            row.Children.Add(name);
            Grid.SetColumn(status,1);row.Children.Add(status);
            cloudRows.Children.Add(row);
        }
        if(clouds.Count>0)
            content.Children.Add(new ScrollViewer{Content=cloudRows,MaxHeight=220,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        var progress=new Progress<(string CloudId,string Stage)>(update=>
        {
            if(!finished && cloudStages.TryGetValue(update.CloudId,out var status))
                status.Text=UiLang.T(update.Stage);
        });
        content.Children.Add(elapsed);
        content.Children.Add(button);
        dialog.Content=new Border{Padding=new Thickness(18),Child=content};
        dialog.Closing+=(_,e)=>{if(!finished){e.Cancel=true;RequestCancel();}};
        dialog.KeyDown+=(_,e)=>{if(e.Key==Avalonia.Input.Key.Escape){e.Handled=true;RequestCancel();}};
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};
        timer.Tick+=(_,_)=>
        {
            elapsed.Text=FormatDuration(clock.Elapsed);
            if(deadline.IsCancellationRequested)
            {
                button.IsEnabled=false;
                stage.Text=UiLang.T(cancel.IsCancellationRequested?"Отмена проверки…":"Истёк лимит ожидания; завершаю проверку…");
            }
        };
        var closed=dialog.ShowDialog(this);
        timer.Start();
        try
        {
            await Task.Yield();
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            await host.WaitForActivationStatisticsAsync(deadline.Token);
            await host.Gate.WaitAsync(deadline.Token);
            acquired=true;
            deadline.Token.ThrowIfCancellationRequested();
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            stage.Text=UiLang.T(heading=="Подготовка конфликтных копий…"?"Сохраняю проверенные конфликтные копии…":"Проверяю KDBX и историю версий в облаках…");
            var report=await action(deadline.Token,progress);
            return report;
        }
        catch(OperationCanceledException) when(!cancel.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ActivationCheckTimeoutException(UiLang.T(acquired
                ?"Проверка не завершилась за 2 минуты. Синхронизация не включена."
                :"Фоновые операции не завершились за 30 секунд. Синхронизация не включена."));
        }
        finally
        {
            if(acquired)host.Gate.Release();
            timer.Stop();
            finished=true;
            dialog.Close();
            await closed;
        }
    }

    private Control BuildSettings()
    {
        var root=Column(17);
        root.Children.Add(Text("Настройки",27,true));
        root.Children.Add(Muted("Две независимые группы: общие параметры распространяются через топологию; локальные действуют только на этом компьютере."));

        var local=Column(13);
        local.Children.Add(Text("Файлы и система",16,true));
        local.Children.Add(Muted("Хранятся только на этом ПК. Не передаются другим компьютерам.",12));
        var file=UiKit.Input(_draft.LocalFile,DesktopPlatform.Current.VaultPathExample);
        file.IsEnabled=_app.Engine?.SyncEnabled!=true;
        file.TextChanged+=(_,_)=>_draft.LocalFile=file.Text??"";
        var fileRow=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto,Auto")};
        fileRow.Children.Add(file);
        var pickFile=GridButton("Выбрать…",1,()=>_=ChooseDatabaseAsync());
        var pickDestination=GridButton("Новый путь…",2,()=>_=ChooseNewDatabasePathAsync());
        pickFile.IsEnabled=pickDestination.IsEnabled=_app.Engine?.SyncEnabled!=true;
        fileRow.Children.Add(pickFile);fileRow.Children.Add(pickDestination);
        local.Children.Add(UiKit.Field("Рабочая KDBX на этом ПК",fileRow));
        var dir=UiKit.Input(_draft.DataDirectory,DesktopPlatform.Current.DataPathExample);
        dir.IsEnabled=_app.Engine?.SyncEnabled!=true;
        dir.TextChanged+=(_,_)=>_draft.DataDirectory=dir.Text??"";
        var folderRow=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto")};
        folderRow.Children.Add(dir);
        var pickFolder=GridButton("Выбрать…",1,()=>_=ChooseDataFolderAsync());
        pickFolder.IsEnabled=_app.Engine?.SyncEnabled!=true;
        folderRow.Children.Add(pickFolder);
        local.Children.Add(UiKit.Field("Каталог состояния и журналов на этом ПК",folderRow));
        local.Children.Add(Muted(_app.Engine?.SyncEnabled==true
            ?"Пути заблокированы, пока синхронизация включена. Сначала выключите её на вкладке «Состояние»."
            :"Для нового ПК можно выбрать НЕСУЩЕСТВУЮЩИЙ KDBX через «Новый путь…». При смене каталога данные копируются с проверкой; старый каталог сохраняется.",11));
        local.Children.Add(NumberInput(_draft.Stable,n=>_draft.Stable=n,"Проверка стабильности файла, мс",100,60000));
        local.Children.Add(Text("Локальные резервные копии",16,true));
        var backupAtLaunch=new CheckBox{
            Content=UiLang.T("Делать резервную копию при старте"),
            IsChecked=_draft.BackupOnStartup};
        backupAtLaunch.IsCheckedChanged+=(_,_)=>_draft.BackupOnStartup=backupAtLaunch.IsChecked==true;
        local.Children.Add(backupAtLaunch);
        local.Children.Add(NumberInput(_draft.StartupBackupKeep,n=>_draft.StartupBackupKeep=n,
            "Хранить последние NNN резервных копий",1,999));
        local.Children.Add(Muted("Копии при старте хранятся только на этом ПК в папке startup-backups внутри каталога состояния. " +
            "Формат: Имя-YYYY-MM-DD-01.kdbx … -99.kdbx. При ошибке появится предупреждение. " +
            "Старые копии удаляются только после проверки новой.",11));
        local.Children.Add(BuildUsbBackupSettings());
        local.Children.Add(Text("Поведение компьютера",16,true));
        local.Children.Add(NumberInput(_draft.Offline,n=>_draft.Offline=n,"Локальное предупреждение об офлайне, мин",1,10080));
        var auto=new CheckBox{Content=UiLang.T("Запускать KeyPassXC Cloud Sync при входе в Windows"),
            IsChecked=SettingsStore.AutostartEnabled()};
        auto.IsCheckedChanged+=(_,_)=>TryAutostart(auto.IsChecked==true);
        local.Children.Add(auto);
        var rememberWindow=new CheckBox{
            Content=UiLang.T("Сохранять позицию открытого окна"),
            IsChecked=_draft.RememberWindowPosition};
        rememberWindow.IsCheckedChanged+=(_,_)=>_draft.RememberWindowPosition=rememberWindow.IsChecked==true;
        local.Children.Add(rememberWindow);
        local.Children.Add(BuildUpdateSettings());
        local.Children.Add(Muted("Язык и тема интерфейса в верхней панели — тоже локальные настройки. Реквизиты облаков хранятся только на этом ПК.",11));
        var shared=Column(13);
        shared.Children.Add(Muted("Публикуются в topology.json и автоматически применяются на остальных компьютерах после получения обновления.",12));
        shared.Children.Add(Text("Синхронизация",16,true));
        shared.Children.Add(NumberInput(_draft.Debounce,n=>_draft.Debounce=n,
            "Ожидание после изменения KDBX, мс",0,600000));
        shared.Children.Add(NumberInput(_draft.Retry,n=>_draft.Retry=n,
            "Повтор после ошибки, с",1,3600));
        shared.Children.Add(NumberInput(_draft.Poll,n=>_draft.Poll=n,
            "Интервал опроса по умолчанию для новых облаков, с",10,86400));
        shared.Children.Add(Muted("Интервал опроса, тайм-аут и параметры кэша каждого облака — общие для всех ПК и изменяются на вкладке «Облака».",11));
        shared.Children.Add(Text("История и статистика",16,true));
        shared.Children.Add(NumberInput(_draft.StatsPublish,n=>_draft.StatsPublish=n,
            "Публикация общей статистики, мин",1,10080));
        shared.Children.Add(NumberInput(_draft.Copies,n=>_draft.Copies=n,
            "Минимум резервных версий KDBX",20,10000));
        shared.Children.Add(NumberInput(_draft.Days,n=>_draft.Days=n,
            "Минимальный срок хранения версий, дней",30,3650));
        shared.Children.Add(Muted("Список компьютеров, список облаков и интервалы их опроса — также общие. Изменяются во вкладках «Компьютеры» и «Облака».",12));
        var activeComputers=0;
        try
        {
            var cfg=_app.Engine?.Current;
            if(cfg is not null)activeComputers=TopologyCoordinator.Load(cfg)?.Computers.Count(c=>c.Active)??0;
        }
        catch(IOException){}catch(UnauthorizedAccessException){}
        catch(System.Text.Json.JsonException){}catch(SyncSafetyException){}
        shared.Children.Add(Muted(UiLang.T("В топологии: облаков — ")+_draft.Clouds.Count+
            UiLang.T(", активных компьютеров — ")+activeComputers+".",12));
        foreach(var c in _draft.Clouds)
            shared.Children.Add(Muted(c.Name+UiLang.T(": опрос каждые ")+FormatInterval(c.Poll),11));
        shared.Children.Add(Muted("Общие настройки становятся доступны остальным ПК после публикации топологии; при отсутствии сети изменение останется ожидающим.",11));

        var columns=new Grid{ColumnDefinitions=new ColumnDefinitions("*,*"),ColumnSpacing=16};
        columns.Children.Add(Section("Локальные · этот компьютер",local));
        var commonCard=Section("Общие · все компьютеры",shared);
        Grid.SetColumn(commonCard,1);columns.Children.Add(commonCard);
        root.Children.Add(columns);
        root.Children.Add(Row(Action(_saving?"Сохранение...":"Сохранить настройки",()=>_=SaveAsync(),true),
            Action("Перечитать сохранённые",()=>ReloadDraft())));
        return Wrap(root);
    }
    private Control GridButton(string name,int column,Action action)
    {
        var b=Action(name,action);b.Margin=new Thickness(8,0,0,0);Grid.SetColumn(b,column);return b;
    }
    private Control NumberInput(int current,Action<int> setter,string name,int min,int max)
    {
        var t=UiKit.Input(current.ToString());
        t.TextChanged+=(_,_)=>{if(int.TryParse(t.Text,out var n)&&n>=min&&n<=max)setter(n);};
        return UiKit.Field(name,t);
    }
    private async Task ChooseDatabaseAsync()
    {
        if(_app.Engine?.SyncEnabled==true)return;
        try
        {
            var provider=StorageProvider;
            var found=await provider.OpenFilePickerAsync(new FilePickerOpenOptions{
                Title=UiLang.T("Выберите базу KeePassXC"),AllowMultiple=false,
                FileTypeFilter=[new FilePickerFileType("KeePass database"){Patterns=["*.kdbx"]}]});
            if(found.Count>0 && found[0].TryGetLocalPath() is {Length:>0} local)
            { _draft.LocalFile=local;RefreshCurrentPage(); }
        }
        catch(Exception e){ShowProblem("Выбор файла",e.Message);}
    }
    private async Task ChooseNewDatabasePathAsync()
    {
        if(_app.Engine?.SyncEnabled==true)return;
        try
        {
            var chosen=await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title=UiLang.T("Укажите путь к будущей KDBX (создавать её не нужно)"),
                SuggestedFileName=Path.GetFileName(_draft.LocalFile) is {Length:>0} name?name:"Passwords.kdbx",
                DefaultExtension="kdbx",
                FileTypeChoices=[new FilePickerFileType("KeePassXC (*.kdbx)"){Patterns=["*.kdbx"]}]
            });
            if(chosen?.TryGetLocalPath() is {Length:>0} local)
            {
                _draft.LocalFile=local;RefreshCurrentPage();
            }
        }
        catch(Exception ex){ShowProblem("Путь новой KDBX",ex.Message);}
    }
    private async Task ChooseDataFolderAsync()
    {
        if(_app.Engine?.SyncEnabled==true)return;
        try
        {
            var found=await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions{Title=UiLang.T("Выберите папку данных KeyPassXC Cloud Sync"),AllowMultiple=false});
            if(found.Count>0 && found[0].TryGetLocalPath() is {Length:>0} local)
            { _draft.DataDirectory=local;RefreshCurrentPage(); }
        }
        catch(Exception e){ShowProblem("Выбор каталога",e.Message);}
    }
    private async Task<bool> SaveAsync(bool quiet=false)
    {
        if(_saving || _testing || _switchingSync)return false;
        _saving=true;
        IDatabaseReservation? reservation=null;
        var host=_app.Engine!;
        try
        {
            if(host.SyncEnabled &&
                (!SettingsStore.SamePath(host.Current!.LocalFile,_draft.LocalFile) ||
                 !SettingsStore.SamePath(host.Current!.DataDirectory,_draft.DataDirectory)))
                throw new SyncSafetyException("Путь KDBX и каталог данных можно менять только при выключенной синхронизации.");
            reservation=host.ReserveFile(_draft.LocalFile);
            await host.Gate.WaitAsync();
            try
            {
                var previous=host.Current?.DataDirectory;
                var cfg=await Task.Run(()=>SettingsStore.Save(_draft,_configPath,previous));
                host.ApplyConfig(cfg,reservation);
                reservation=null;
            }
            finally{host.Gate.Release();}
            _draft=SettingsDraft.Load(_configPath);
            UpdateWindowPlacementPreference(_draft.RememberWindowPosition);
            UiLang.Use(_draft.Language);
            _app.SetTheme(_draft.Theme);
            _lastResult=host.SyncEnabled?"Настройки сохранены. Цикл синхронизации возобновлён.":
                "Настройки сохранены. Синхронизация выключена — сначала выполните проверку и включение.";
            if(!quiet)await MessageDialog.Info(this,"Сохранено",_lastResult);
            return true;
        }
        catch(Exception e)
        {
            await MessageDialog.Info(this,"Ошибка сохранения",UiErrorDisplay.Present(e));
            return false;
        }
        finally
        {
            host.ReleaseReservation(reservation);
            _saving=false;
            RefreshCurrentPage();
        }
    }
    private void ReloadDraft()
    {
        try{_draft=SettingsDraft.Load(_configPath);UpdateWindowPlacementPreference(_draft.RememberWindowPosition);UiLang.Use(_draft.Language);_app.SetTheme(_draft.Theme);RefreshCurrentPage();}
        catch(Exception e){ShowProblem("Чтение настроек",e.Message);}
    }
    private void TryAutostart(bool enable)
    {
        try{SettingsStore.SetAutostart(enable,_configPath);}
        catch(Exception e){ShowProblem("Автозапуск Windows",e.Message);}
    }
    // Six diagnostics actions share one row, with the standalone Windows
    // notification test at the far right. Compact button-only typography keeps
    // the group within the supported compact window width.
    // Every remote test uses an isolated, uniquely owned test directory.
}

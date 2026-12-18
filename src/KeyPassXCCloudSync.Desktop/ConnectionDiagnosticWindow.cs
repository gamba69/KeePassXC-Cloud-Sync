using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CloudApi=KeePassXC.CloudTransport;

namespace KeyPassXCCloudSync;

// A separate read-only diagnostic, not the synchronization engine and not
// the potentially mutating integration-test scenario on the Diagnostics tab.
internal sealed class ConnectionDiagnosticWindow : Window
{
    private readonly Func<Action<CloudApi.CloudOperationEvent>,CancellationToken,Task<CloudApi.CloudDiagnosticReport>> _run;
    private readonly Func<string>? _cliLogDirectory;
    private readonly CancellationTokenSource _cancel=new();
    private readonly Stopwatch _elapsed=new(),_stageElapsed=new();
    private readonly DispatcherTimer _timer=new(){Interval=TimeSpan.FromMilliseconds(250)};
    private readonly TextBlock _phase,_time;
    private readonly ProgressBar _progress;
    private readonly SelectableTextBlock _log;
    private readonly ScrollViewer _scroll;
    private readonly Border _logFrame;
    private readonly Button _action;
    private readonly int _timeoutSeconds;
    private Task _cancelCallbacks=Task.CompletedTask;
    private bool _started,_finished,_closed;

    internal ConnectionDiagnosticWindow(string cloudName,string provider,int timeoutSeconds,
        Func<Action<CloudApi.CloudOperationEvent>,CancellationToken,Task<CloudApi.CloudDiagnosticReport>> run,
        Func<string>? cliLogDirectory=null)
    {
        _run=run;_cliLogDirectory=cliLogDirectory;_timeoutSeconds=timeoutSeconds;
        Title=UiLang.T("Диагностика подключения");
        Width=600;Height=450;MinWidth=470;MinHeight=350;
        ShowInTaskbar=false;CanMinimize=false;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        AppWindowIcons.Attach(this);

        var heading=UiKit.Stack(8,Orientation.Horizontal);
        heading.Children.Add(UiKit.IconGlyph("cloud",20));
        heading.Children.Add(UiKit.Text("Диагностика подключения",16,true));
        var target=new TextBlock{Text=cloudName+" · "+provider,FontSize=13,TextWrapping=TextWrapping.Wrap};
        _phase=UiKit.Text("Подготовка проверки подключения…",13,true);
        _phase.Name="ConnectionDiagnosticPhase";
        _time=new TextBlock{FontSize=12};
        _progress=new ProgressBar{Name="ConnectionDiagnosticProgress",Height=5,IsIndeterminate=true};
        _log=new SelectableTextBlock{Name="ConnectionDiagnosticLog",FontSize=12,TextWrapping=TextWrapping.Wrap,
            Margin=new Thickness(9)};
        _scroll=new ScrollViewer{Content=_log,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        _logFrame=new Border{BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(0),Child=_scroll};
        _action=UiKit.Button("Отмена",OnAction,icon:"cancel");
        _action.Name="ConnectionDiagnosticAction";
        _action.MinWidth=112;
        var copy=UiKit.Button("Копировать журнал",()=>_=CopyLogAsync(),icon:"copy");
        var footer=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto,Auto"),ColumnSpacing=8};
        Grid.SetColumn(copy,1);footer.Children.Add(copy);
        Grid.SetColumn(_action,2);footer.Children.Add(_action);

        var header=UiKit.Stack(7);
        header.Children.Add(heading);header.Children.Add(target);
        header.Children.Add(_phase);header.Children.Add(_time);header.Children.Add(_progress);
        var root=new Grid{RowDefinitions=new RowDefinitions("Auto,*,Auto"),RowSpacing=12,Margin=new Thickness(14)};
        root.Children.Add(header);
        Grid.SetRow(_logFrame,1);root.Children.Add(_logFrame);
        Grid.SetRow(footer,2);root.Children.Add(footer);
        Content=root;
        ApplyPalette();
        ActualThemeVariantChanged+=(_,_)=>ApplyPalette();
        Append(UiLang.T("Подготовка проверки подключения…"));
        Append(UiLang.T("Только чтение: проверяются доступ, авторизация и облачный каталог."));
        UpdateTime();
        _timer.Tick+=(_,_)=>UpdateTime();

        // Schedule after Opened so even slow synchronous provider initialization
        // does not delay the first paint. All provider work runs off the UI thread.
        Opened+=(_,_)=>Dispatcher.UIThread.Post(()=>_=RunAsync(),DispatcherPriority.Background);
        Closing+=(_,e)=>
        {
            if(_finished)return;
            RequestCancellation();
            // Regular X is a cancellation request, not an abandoned worker.
            // Do not obstruct deliberate application/OS shutdown.
            if(e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined)e.Cancel=true;
        };
        Closed+=(_,_)=>{_closed=true;_timer.Stop();};
        KeyDown+=(_,e)=>
        {
            if(e.Key!=Key.Escape)return;
            OnAction();e.Handled=true;
        };
    }

    private void ApplyPalette()
    {
        var palette=ReferenceTabPalette.For(ActualThemeVariant==ThemeVariant.Dark);
        Background=new SolidColorBrush(palette.Window);
        _logFrame.Background=new SolidColorBrush(palette.Surface);
        _logFrame.BorderBrush=new SolidColorBrush(palette.Border);
    }

    private void Append(string text)
    {
        if(_closed)return;
        var follow=_scroll.Offset.Y>=_scroll.Extent.Height-_scroll.Viewport.Height-32;
        _log.Text=(_log.Text??"")+DateTime.Now.ToString("HH:mm:ss")+"  "+text+Environment.NewLine;
        if(follow)Dispatcher.UIThread.Post(()=>{if(!_closed)_scroll.ScrollToEnd();},DispatcherPriority.Background);
    }
    private static string TimeText(TimeSpan span)=>span.ToString(@"hh\:mm\:ss");
    private void UpdateTime()
    {
        if(_closed)return;
        _time.Text=UiLang.T("Прошло:")+" "+TimeText(_elapsed.Elapsed)+"  ·  "+
            UiLang.T("Этап:")+" "+TimeText(_stageElapsed.Elapsed)+"  ·  "+
            UiLang.T("Лимит операции, с:")+" "+_timeoutSeconds;
    }
    private void Stage(string text)
    {
        if(_closed)return;
        _phase.Text=text;_stageElapsed.Restart();UpdateTime();Append(text);
    }
    private void OnAction()
    {
        if(_finished)Close();
        else RequestCancellation();
    }
    internal void RequestCancellation()
    {
        if(_finished || _cancel.IsCancellationRequested)return;
        // CancelAsync marks the token immediately and runs provider callbacks
        // asynchronously, so a network/CLI cancellation cannot freeze the UI.
        _cancelCallbacks=_cancel.CancelAsync();
        _action.IsEnabled=false;
        Stage(UiLang.T("Отмена проверки…"));
    }

    internal static string OperationText(CloudApi.CloudOperationPhase phase)=>UiLang.T(phase switch
    {
        CloudApi.CloudOperationPhase.Queued=>"Ожидание доступа к подключению…",
        CloudApi.CloudOperationPhase.Running=>"Проверяется доступ, авторизация и облачный каталог…",
        CloudApi.CloudOperationPhase.Retrying=>"Повторная попытка подключения…",
        CloudApi.CloudOperationPhase.Completed=>"Ответ получен, обработка результатов…",
        CloudApi.CloudOperationPhase.Failed=>"Ошибка проверки подключения",
        CloudApi.CloudOperationPhase.Cancelled=>"Транспорт подтвердил отмену",
        _=>"Проверка"
    });

    private void ReportOperation(CloudApi.CloudOperationEvent progress)
        =>Dispatcher.UIThread.Post(()=>
        {
            if(_finished || _closed)return;
            var text=OperationText(progress.Phase);
            if(progress.Attempt>1)text+=" ("+progress.Attempt+")";
            if(progress.Issue is { } issue)text+=" ["+issue.Code+"] "+issue.Message;
            // Never revert to a running phase after the user requested cancellation.
            if(_cancel.IsCancellationRequested)Append(text);
            else Stage(text);
        });

    private static string StepText(CloudApi.CloudDiagnosticStep step)
    {
        var label=step.Code switch
        {
            "CONFIGURATION"=>"Конфигурация",
            "CONNECTION_AND_AUTHENTICATION"=>"Подключение и авторизация",
            "REMOTE_ROOT_LIST"=>"Облачный каталог",
            _=>step.Code
        };
        var state=step.State switch
        {
            CloudApi.CloudDiagnosticState.Passed=>"Успешно",
            CloudApi.CloudDiagnosticState.Failed=>"Ошибка",
            _=>"Не проверено"
        };
        return UiLang.T(label)+" · "+UiLang.T(state)+" ["+step.Code+"]"+
            (step.Issue is { } issue?" ["+issue.Code+"] "+issue.Message:"");
    }

    internal async Task RunAsync()
    {
        if(_started)return;
        _started=true;
        _elapsed.Start();_stageElapsed.Start();
        if(!_closed)_timer.Start();
        var token=_cancel.Token;
        string summary;
        try
        {
            var report=await Task.Run(()=>_run(ReportOperation,token),token);
            token.ThrowIfCancellationRequested();
            foreach(var step in report.Steps)Append(StepText(step));
            var issue=report.Status.Issue;
            summary=issue is null && report.Status.Availability==CloudApi.CloudAvailability.Available
                ?UiLang.T("Подключение и облачный каталог проверены")
                :UiErrorDisplay.PresentCloud(new ReplicaStatus{ProblemCode=issue?.Code??"UNKNOWN",Error=issue?.Message});
            if(issue is not null && issue.Action!=CloudApi.CloudRecoveryAction.None)
                Append(UiErrorDisplay.Present(issue.Action.ToString()));
            if(_cliLogDirectory is not null)Append("CLI logs: "+_cliLogDirectory());
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            summary=UiLang.T("Проверка подключения отменена");
        }
        catch(Exception e)
        {
            summary=token.IsCancellationRequested?UiLang.T("Проверка подключения отменена"):UiErrorDisplay.Present(e);
        }
        // Wait for actual worker completion and cancellation callback cleanup.
        // Closing/restarting the dialog cannot leave an unobserved worker.
        try{await _cancelCallbacks;}
        catch(Exception){Append(UiLang.T("Завершение отмены сопровождалось ошибкой."));}
        _finished=true;
        _timer.Stop();_elapsed.Stop();_stageElapsed.Stop();
        _cancel.Dispose();
        if(_closed)return;
        _phase.Text=summary;
        Append(summary);UpdateTime();
        _progress.IsIndeterminate=false;_progress.IsVisible=false;
        var close=UiKit.IconLabel("Закрыть",icon:"dismiss");
        close.IsHitTestVisible=false;
        _action.Content=close;_action.IsEnabled=true;
    }

    private async Task CopyLogAsync()
    {
        try
        {
            if(TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)await clipboard.SetTextAsync(_log.Text??"");
        }
        catch(Exception){Append(UiLang.T("Не удалось скопировать журнал"));}
    }
}

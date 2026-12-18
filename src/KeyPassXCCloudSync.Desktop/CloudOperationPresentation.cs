using CloudApi=KeePassXC.CloudTransport;

namespace KeyPassXCCloudSync;

// Presentation of the 2.1 observer: a transport activity ending is not a
// successful logical operation. No provider paths, raw responses or invented
// percentages are needed by the UI.
internal static class CloudOperationPresentation
{
    internal static bool Terminal(CloudApi.CloudOperationPhase phase)
        =>phase is CloudApi.CloudOperationPhase.Completed or CloudApi.CloudOperationPhase.Failed or CloudApi.CloudOperationPhase.Cancelled;

    internal static string StageText(CloudApi.CloudOperationUpdate update)
    {
        if(update.Phase==CloudApi.CloudOperationPhase.Completed)
            return UiLang.T("Операция завершена");
        if(update.Phase==CloudApi.CloudOperationPhase.Failed)
            return UiLang.T("Ошибка запроса");
        if(update.Phase==CloudApi.CloudOperationPhase.Cancelled)
            return UiLang.T("Транспорт подтвердил отмену");
        if(update.Phase==CloudApi.CloudOperationPhase.Retrying)
            return UiLang.T("Повторная попытка подключения…")+
                (update.RetryDelay is { } delay?" "+Duration(delay):"");
        var label=update.Stage switch
        {
            CloudApi.CloudOperationStage.ConnectionQueue=>"Ожидание доступа к подключению…",
            CloudApi.CloudOperationStage.ProtonSession=>"Ожидание общей сессии Proton…",
            CloudApi.CloudOperationStage.Configuration=>"Проверка конфигурации…",
            CloudApi.CloudOperationStage.ProviderWork=>"Выполнение операции облака…",
            CloudApi.CloudOperationStage.ConnectionProbe=>"Проверка подключения и авторизации…",
            CloudApi.CloudOperationStage.Authentication=>"Авторизация…",
            CloudApi.CloudOperationStage.RemoteRoot=>"Проверка облачного каталога…",
            CloudApi.CloudOperationStage.HttpExchange=>update.ActivityEnded?"HTTP-вызов завершён":"HTTP-запрос…",
            CloudApi.CloudOperationStage.CliInvocation=>update.ActivityEnded?"Вызов CLI завершён":"Выполнение команды CLI…",
            CloudApi.CloudOperationStage.Transfer=>"Передача данных…",
            CloudApi.CloudOperationStage.RetryDelay=>"Повторная попытка подключения…",
            _=>"Проверка"
        };
        var text=UiLang.T(label);
        if(update.Transfer is {HasLiveByteProgress:true} transfer)
        {
            // Payload, not wire bytes. Only include a total supplied by the transport.
            text+=" "+Bytes(transfer.TransferredBytes);
            if(transfer.TotalBytes is long total)text+=" / "+Bytes(total);
        }
        return text;
    }

    internal static string Duration(TimeSpan duration)=>duration.ToString(@"hh\:mm\:ss\.fff");
    internal static string Bytes(long bytes)=>bytes.ToString("N0")+" B";

    internal static string Counters(CloudApi.CloudOperationStatistics stats)
        =>$"HTTP: {stats.TransportMetrics.HttpRequests} · CLI: {stats.TransportMetrics.CliInvocations} · "+
            UiLang.T("Попытки")+": "+stats.Attempts+" · "+UiLang.T("Повторы")+": "+stats.Retries;

    internal static string Statistics(CloudApi.CloudOperationStatistics stats)
    {
        var metrics=stats.TransportMetrics;
        return UiLang.T("Статистика операции")+":\n"+
            UiLang.T("Общее время")+": "+Duration(stats.Elapsed)+"\n"+
            UiLang.T("Ожидание в очереди")+": "+Duration(stats.QueueTime)+"\n"+
            UiLang.T("Ожидание сессии Proton")+": "+Duration(stats.ProtonSessionWait)+"\n"+
            UiLang.T("Выполнение")+": "+Duration(stats.ExecutionTime)+"\n"+
            Counters(stats)+"\n"+
            UiLang.T("Логические операции")+": "+metrics.LogicalOperations+"\n"+
            UiLang.T("Время HTTP / CLI")+": "+Duration(metrics.HttpElapsed)+" / "+Duration(metrics.CliElapsed)+"\n"+
            UiLang.T("Чтение из кэша")+": "+metrics.CacheHits+" · "+UiLang.T("Промахи кэша")+": "+metrics.CacheMisses+"\n"+
            UiLang.T("Скачано")+": "+Bytes(metrics.DownloadedPayloadBytes)+" · "+
            UiLang.T("Загружено")+": "+Bytes(metrics.UploadedPayloadBytes);
    }

    internal static string StepText(CloudApi.CloudDiagnosticStep step)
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
            CloudApi.CloudDiagnosticState.Running=>"Выполняется",
            CloudApi.CloudDiagnosticState.Cancelled=>"Отменено",
            _=>"Не проверено"
        };
        return UiLang.T(label)+" · "+UiLang.T(state)+" ["+step.Code+"]"+
            (step.Issue is { } issue?" ["+issue.Code+"] "+issue.Message:"");
    }
}

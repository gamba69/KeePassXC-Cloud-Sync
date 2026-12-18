namespace KeyPassXCCloudSync;

// Keep version inspection distinct from cloud access/authentication diagnostics.
// Do not present an unrecognized version response as an outdated CLI.
internal static class ProtonCliPresentation
{
    internal static string Stage(ProtonCliStatus status)=>UiLang.T(status.Stage switch
    {
        "release-index"=>"Проверяется официальный каталог версий Proton CLI…",
        "installed-version"=>"Определяется установленная версия Proton CLI (команда version)…",
        _=>"Проверка Proton CLI…"
    });

    internal static string Summary(ProtonCliStatus status)=>UiLang.T(status.State switch
    {
        "missing"=>"Proton Drive CLI не найден",
        "checking"=>Stage(status),
        "current"=>"Proton CLI: актуальная версия",
        "cancelled"=>"Проверка Proton CLI отменена",
        "available"=>"Доступно обновление Proton Drive CLI",
        "external"=>"Обновите выбранный Proton CLI вручную или выберите автоматический поиск.",
        "error"=>status.ErrorCode switch
        {
            "CLI_VERSION_UNRECOGNIZED"=>"Не удалось распознать ответ на команду version. Это не означает, что Proton CLI устарел или не работает с облаком.",
            "CLI_UNSUPPORTED_VERSION"=>"Определена версия Proton CLI, которую библиотека не поддерживает.",
            "OPERATION_TIMEOUT" when status.Stage=="release-index"=>"Не удалось получить официальный каталог версий Proton CLI. Проверьте сеть.",
            "CLI_MISSING" or "PROTON_CLI_MISSING"=>"Proton Drive CLI не найден",
            "OPERATION_TIMEOUT" or "CLI_TIMEOUT"=>"Проверка версии Proton CLI не завершилась вовремя. Повторите после завершения синхронизации Proton.",
            "CLI_RELEASE_INDEX_INVALID"=>"Не удалось разобрать официальный каталог версий Proton CLI.",
            "HTTP_TRANSPORT_FAILURE" when status.Stage=="release-index"=>"Не удалось получить официальный каталог версий Proton CLI. Проверьте сеть.",
            _=>"Ошибка проверки Proton CLI"
        },
        _=>"Proton CLI: обновления не проверялись"
    });

    private static IEnumerable<string> Facts(ProtonCliStatus status)
    {
        if(status.Path.Length>0)yield return UiLang.T("Путь к Proton CLI")+": "+status.Path;
        if(status.Current.Length>0)yield return UiLang.T("Установленная версия CLI")+": "+status.Current;
        if(status.Latest.Length>0)yield return UiLang.T("Последняя опубликованная версия CLI")+": "+status.Latest;
    }

    internal static string StatusText(ProtonCliStatus status)
    {
        var lines=new List<string>{Summary(status)};
        if(status.State=="error" && status.Stage.Length>0)
            lines.Add(UiLang.T("Этап проверки")+": "+Stage(status));
        lines.AddRange(Facts(status));
        return string.Join("\n",lines);
    }

    internal static string? Details(ProtonCliStatus status)
    {
        var lines=new List<string>();
        if(status.State=="error" && status.Stage.Length>0)
            lines.Add(UiLang.T("Этап проверки")+": "+Stage(status));
        lines.AddRange(Facts(status));
        if(status.State=="error")
        {
            if(status.ErrorCode.Length>0)lines.Add(UiLang.T("Код ошибки")+": "+status.ErrorCode);
            if(status.Error.Length>0)lines.Add(UiLang.T("Технические подробности ошибки")+": "+status.Error);
        }
        if(status.ErrorCode=="CLI_VERSION_UNRECOGNIZED" && status.Path.Length>0)
        {
            lines.Add(UiLang.T("Библиотека не возвращает исходный вывод команды version. Для уточнения причины выполните команду в PowerShell после завершения синхронизации Proton и сохраните её вывод."));
            // A literal PowerShell path is quoted, including any apostrophes.
            lines.Add("& '"+status.Path.Replace("'","''",StringComparison.Ordinal)+"' version");
        }
        return lines.Count==0?null:string.Join("\n",lines);
    }
}

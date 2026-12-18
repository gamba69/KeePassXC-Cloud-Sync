using System.Text.RegularExpressions;

namespace KeyPassXCCloudSync;

// Presentation-only error classification. Windows and provider exception messages
// can use the OS locale even when the user selected another application language.
// Stored status, diagnostic reports and exception objects remain unchanged.
internal static class UiErrorDisplay
{
    private static string L(string ru,string uk,string en) => UiLang.Active switch
    {
        "uk" => uk, "en" => en, _ => ru
    };

    internal static string Present(Exception error)
        => error is CloudTransportException transport
            ?PresentCloud(new ReplicaStatus{ProblemCode=transport.Code,Error=transport.Message})
            :Present(error.GetType().Name+": "+error.Message);

    internal static string PresentCloud(ReplicaStatus status)
    {
        var detail=status.ProblemCode switch
        {
            "OAUTH_INVALID_GRANT" => L("Токен Google истёк или отозван. Повторно войдите в аккаунт.",
                "Термін дії токена Google минув або його відкликано. Увійдіть знову.",
                "Google token expired or was revoked. Sign in again."),
            "OAUTH_INVALID_CLIENT" or "OAUTH_CONFIGURATION" => L(
                "Google OAuth: проверьте настройки клиента.",
                "Google OAuth: перевірте налаштування клієнта.",
                "Google OAuth: check client configuration."),
            "OAUTH_ACCESS_DENIED" => L("Google отклонил доступ. Войдите повторно.",
                "Google відхилив доступ. Увійдіть повторно.",
                "Google denied access. Sign in again."),
            "PROTON_AUTH" => L("Сессия Proton истекла. Повторно войдите через CLI.",
                "Сеанс Proton завершився. Увійдіть знову через CLI.",
                "Proton session expired. Sign in again through the CLI."),
            "DNS_FAILURE" => L("Не удалось определить адрес сервера. Проверьте DNS и сеть.",
                "Не вдалося визначити адресу сервера. Перевірте DNS і мережу.",
                "Could not resolve server address. Check DNS and network."),
            "NETWORK_UNAVAILABLE" or "HTTP_TRANSPORT_FAILURE" or "SERVICE_UNAVAILABLE" => L("Сеть или облачный сервис недоступны. Повторите проверку.",
                "Мережа або хмарний сервіс недоступні. Повторіть перевірку.",
                "Network or cloud service unavailable. Retry the check."),
            "AUTH_REFRESH_FAILED" => L("Не удалось обновить сессию Proton. Сначала проверьте сеть и диагностику; повторный вход пока не подтверждён как необходимый.",
                "Не вдалося оновити сеанс Proton. Спочатку перевірте мережу та діагностику; необхідність повторного входу не підтверджено.",
                "Proton session refresh failed. Check network and diagnostics first; reauthentication is not yet confirmed necessary."),
            "PROTON_VOLUME_FAILED" => L("Не удалось получить активное хранилище Proton. Проверьте подключение и сессию.",
                "Не вдалося отримати активне сховище Proton. Перевірте підключення та сеанс.",
                "Could not obtain the active Proton volume. Check connection and session."),
            "RESOURCE_WAIT_TIMEOUT" => L("Истёк лимит ожидания занятого ресурса. Недоступность облака не подтверждена. Повторите проверку позже.",
                "Вичерпано ліміт очікування зайнятого ресурсу. Недоступність хмари не підтверджено. Повторіть перевірку пізніше.",
                "The resource wait timed out. Cloud unavailability was not established. Retry the check later."),
            "OPERATION_TIMEOUT" => L("Операция не завершилась вовремя. Проверьте сеть и тайм-аут.",
                "Операція не завершилася вчасно. Перевірте мережу й тайм-аут.",
                "Operation timed out. Check connectivity and timeout."),
            "WRITE_OUTCOME_UNKNOWN" => L("Результат записи неизвестен. Повторная запись запрещена до проверки данных в облаке.",
                "Результат запису невідомий. Повторний запис заборонено до перевірки даних у хмарі.",
                "Write outcome unknown. Further publication is blocked until the replica is verified."),
            "CONCURRENT_WRITE" => L("Объект изменён другим клиентом. Требуется повторная проверка и разрешение конфликта.",
                "Об’єкт змінено іншим клієнтом. Потрібна повторна перевірка та розв’язання конфлікту.",
                "Another client changed the object. Recheck and resolve the conflict."),
            "INVALID_RESPONSE" or "SAFETY_FAILURE" or "LOCAL_IO_FAILURE" => L("Безопасность данных не подтверждена. Проверьте технические подробности; не удаляйте данные.",
                "Безпеку даних не підтверджено. Перевірте технічні подробиці; не видаляйте дані.",
                "Data safety could not be confirmed. Inspect diagnostics; do not delete data."),
            "GOOGLE_ACCOUNT_REQUIRED" => L("Укажите ожидаемый адрес Google-аккаунта в настройках облака.",
                "Вкажіть очікувану адресу облікового запису Google в налаштуваннях хмари.",
                "Set the expected Google account address in cloud settings."),
            "CLI_INCOMPATIBLE" => L("Версия Proton CLI не поддерживается. Обновите CLI.",
                "Версія Proton CLI не підтримується. Оновіть CLI.",
                "Unsupported Proton CLI version. Update the CLI."),
            "CLI_UPDATING" => L("Proton CLI обновляется. Повторите проверку позже.",
                "Proton CLI оновлюється. Повторіть перевірку пізніше.",
                "Proton CLI is being updated. Retry later."),
            "ACCESS_DENIED" => L("Недостаточно прав доступа. Проверьте разрешения аккаунта.",
                "Недостатньо прав доступу. Перевірте дозволи облікового запису.",
                "Access denied. Check account permissions."),
            "QUOTA_EXCEEDED" => L("Недостаточно места в облаке. Освободите место без удаления данных синхронизации.",
                "Недостатньо місця у хмарі. Звільніть місце без видалення даних синхронізації.",
                "Cloud quota exceeded. Free space without deleting synchronization data."),
            "REMOTE_ROOT_MISSING" => L("Облачный каталог не найден. Проверьте его путь.",
                "Хмарний каталог не знайдено. Перевірте його шлях.",
                "Remote root not found. Check its path."),
            "PROTON_SHARED_SESSION" => L("Подключения Proton используют общую сессию пользователя Windows.",
                "Підключення Proton використовують спільний сеанс користувача Windows.",
                "Proton connections share the Windows user session."),
            "HTTP_REJECTED" or "UNSUPPORTED_OPERATION" => L("Облачная операция отклонена. Проверьте настройки и диагностику.",
                "Хмарну операцію відхилено. Перевірте налаштування та діагностику.",
                "Cloud operation rejected. Check configuration and diagnostics."),
            "CLI_MISSING" or "PROTON_CLI_MISSING" => L("Не найден Proton Drive CLI. Проверьте путь.",
                "Не знайдено Proton Drive CLI. Перевірте шлях.",
                "Proton Drive CLI not found. Check executable path."),
            "CLI_FAILED" => L("Proton CLI завершился с неизвестной ошибкой. Проверьте сеть и журнал Proton CLI; повторите проверку. Не удаляйте облако.",
                "Proton CLI завершився з невідомою помилкою. Перевірте мережу й журнал Proton CLI; повторіть перевірку. Не видаляйте хмару.",
                "Proton CLI failed for an unknown reason. Check the network and Proton CLI logs, then retry. Do not remove the cloud."),
            "CLI_TIMEOUT" => L("Proton CLI не ответил вовремя. Проверьте сеть; при повторении увеличьте тайм-аут облака.",
                "Proton CLI не відповів вчасно. Перевірте мережу; якщо це повторюється, збільште тайм-аут хмари.",
                "Proton CLI timed out. Check connectivity; if recurring, increase the cloud timeout."),
            "PROTON_NETWORK" or "PROTON_SERVICE" => L("Proton Drive временно недоступен. Проверьте интернет; повтор автоматически.",
                "Proton Drive тимчасово недоступний. Перевірте інтернет; повтор автоматично.",
                "Proton Drive temporarily unavailable. Check connectivity; retry is automatic."),
            "CLI_START" or "PROTON_CLI_START" => L("Не удалось запустить Proton CLI. Проверьте путь, права и установленную версию CLI.",
                "Не вдалося запустити Proton CLI. Перевірте шлях, права та встановлену версію CLI.",
                "Cannot start Proton CLI. Check its path, permissions and installed version."),
            "TLS_FAILURE" or "PROTON_TLS" => L("Proton CLI не смог проверить сертификат. Проверьте системное время и сертификаты; не отключайте проверку TLS.",
                "Proton CLI не зміг перевірити сертифікат. Перевірте системний час і сертифікати; не вимикайте перевірку TLS.",
                "Proton CLI certificate verification failed. Check system time and certificates; do not disable TLS checks."),
            "PROTON_INTEGRITY" => L("Proton CLI сообщил о нарушении целостности. Не удаляйте данные; сохраните журнал и обратитесь за поддержкой.",
                "Proton CLI повідомив про порушення цілісності. Не видаляйте дані; збережіть журнал і зверніться по підтримку.",
                "Proton CLI reported an integrity failure. Do not delete data; retain the log and seek support."),
            "UNKNOWN" => L("Неизвестная ошибка облака. Повторите проверку; если ошибка остаётся, откройте технические подробности.",
                "Невідома помилка хмари. Повторіть перевірку; якщо помилка залишається, відкрийте технічні подробиці.",
                "Unknown cloud error. Retry; if it persists, open the technical details."),
            "AUTH_REQUIRED" => L("Доступ отклонён. Проверьте учётные данные и права.",
                "Доступ відхилено. Перевірте облікові дані та права.",
                "Access denied. Check credentials and permissions."),
            "CONFIGURATION" or "CREDENTIALS_MISSING" => L(
                "Ошибка настройки облака. Проверьте параметры подключения.",
                "Помилка налаштування хмари. Перевірте параметри підключення.",
                "Cloud configuration error. Check connection settings."),
            "RATE_LIMITED" or "RATE_LIMIT" => L("Облако ограничило запросы. Повтор будет позже.",
                "Хмара обмежила запити. Повторна спроба буде пізніше.",
                "Cloud rate limit reached. Retrying later."),
            "TEMPORARY" or "OAUTH_TEMPORARY" => L(
                "Временная ошибка подключения. Повтор будет автоматически.",
                "Тимчасова помилка з’єднання. Повторна спроба буде автоматично.",
                "Temporary connection failure. Automatic retry scheduled."),
            "SAFETY" => L("Проверка безопасности остановила опасную операцию: ",
                "Перевірка безпеки зупинила небезпечну операцію: ",
                "Safety check stopped an unsafe operation: ")+Present(status.Error),
            _ => Present(status.Error)
        };
        return detail;
    }

    internal static string PresentTopology(string raw)
    {
        // Older persisted errors did not include the transport problem code.
        if(raw.StartsWith("Unsafe topology observation from ",StringComparison.Ordinal) ||
           raw.StartsWith("Unsafe topology publication to ",StringComparison.Ordinal))
        {
            var separator=raw.IndexOf(": ",StringComparison.Ordinal);
            var prefix=raw.StartsWith("Unsafe topology observation from ",StringComparison.Ordinal)
                ?"Unsafe topology observation from ":"Unsafe topology publication to ";
            var cloud=separator>prefix.Length?raw[prefix.Length..separator]:"";
            var detail=separator>=0?raw[(separator+2)..]:raw;
            var match=Regex.Match(detail,@"^\[([A-Z_]+)\] ",RegexOptions.CultureInvariant);
            var code=match.Success?match.Groups[1].Value:
                detail.Contains("Proton Drive CLI operation failed",StringComparison.Ordinal)?"CLI_FAILED":"UNKNOWN";
            return L("Не удалось безопасно согласовать общую конфигурацию",
                "Не вдалося безпечно узгодити спільну конфігурацію",
                "Could not safely reconcile shared configuration")+
                (cloud.Length>0?" ("+cloud+")":"")+". "+PresentCloud(new ReplicaStatus{ProblemCode=code,Error=detail});
        }
        if(raw.Contains("Concurrent topology edits",StringComparison.Ordinal) ||
           raw.Contains("Topology edited elsewhere",StringComparison.Ordinal) ||
           raw.Contains("Topology changed while saving",StringComparison.Ordinal))
            return L("Конфликт изменений общей конфигурации. Не меняйте настройки на других ПК; перепроверьте топологию. Если ошибка остаётся, сохраните подробности для ручного разрешения.",
                "Конфлікт змін спільної конфігурації. Не змінюйте налаштування на інших ПК; перевірте топологію повторно. Якщо помилка залишається, збережіть подробиці для ручного розв'язання.",
                "Conflicting shared configuration edits. Stop editing settings on other PCs and retry. If unresolved, retain the details for manual resolution.");
        if(raw.Contains("Different topologies",StringComparison.Ordinal) ||
           raw.Contains("topology identity mismatch",StringComparison.OrdinalIgnoreCase))
            return L("Обнаружены разные идентификаторы общей конфигурации. Проверьте, что все подключения указывают на одну базу и правильные облачные папки. Ничего не удаляйте.",
                "Виявлено різні ідентифікатори спільної конфігурації. Перевірте, що всі підключення вказують на одну базу й правильні хмарні папки. Нічого не видаляйте.",
                "Different shared configuration identities found. Check that all connections refer to the same vault and intended cloud folders. Do not delete anything.");
        if(raw.Contains("Remote topology missing",StringComparison.Ordinal))
            return L("Общая конфигурация не найдена в облаках. Проверьте доступ и облачные папки; не создавайте новую топологию вручную.",
                "Спільну конфігурацію не знайдено у хмарах. Перевірте доступ і хмарні папки; не створюйте нову топологію вручну.",
                "Shared configuration not found in clouds. Check access and remote folders; do not create a new topology manually.");
        if(raw.Contains("Invalid shared topology",StringComparison.Ordinal) ||
           raw.Contains("Invalid topology computer ID",StringComparison.Ordinal) ||
           raw.Contains("Empty shared topology",StringComparison.Ordinal))
            return L("Метаданные общей конфигурации некорректны. Не изменяйте и не удаляйте их; откройте технические подробности.",
                "Метадані спільної конфігурації некоректні. Не змінюйте й не видаляйте їх; відкрийте технічні подробиці.",
                "Shared configuration metadata is invalid. Do not modify or delete it; open the technical details.");
        return L("Не удалось проверить общую конфигурацию. Проверьте доступ к облакам и повторите проверку; при повторении откройте технические подробности.",
            "Не вдалося перевірити спільну конфігурацію. Перевірте доступ до хмар і повторіть перевірку; якщо помилка повторюється, відкрийте технічні подробиці.",
            "Shared configuration could not be verified. Check cloud access and retry; if it persists, open the technical details.");
    }

    internal static string Present(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw))return "";
        var original=raw.Trim();
        var action=original switch
        {
            "Retry" => L("Повторить проверку","Повторити перевірку","Retry the check"),
            "CheckNetwork" => L("Проверить сеть","Перевірити мережу","Check the network"),
            "CheckConfiguration" => L("Проверить настройки","Перевірити налаштування","Check configuration"),
            "Authenticate" => L("Выполнить вход","Виконати вхід","Sign in"),
            "CheckPermissions" => L("Проверить права доступа","Перевірити права доступу","Check permissions"),
            "Wait" => L("Дождаться повторной проверки","Дочекатися повторної перевірки","Wait for retry"),
            "FreeStorage" => L("Освободить место","Звільнити місце","Free storage"),
            "ResolveConflict" => L("Разрешить конфликт","Розв’язати конфлікт","Resolve conflict"),
            "VerifyWriteOutcome" => L("Проверить результат записи","Перевірити результат запису","Verify write outcome"),
            "InspectDiagnostics" => L("Открыть диагностику","Відкрити діагностику","Inspect diagnostics"),
            "UpdateDependency" => L("Обновить компонент","Оновити компонент","Update dependency"),
            _ => null
        };
        if(action is not null)return action;
        const string topologyPrefix="Проверка топологии: ";
        if(original.StartsWith(topologyPrefix,StringComparison.Ordinal))
            return UiLang.T(topologyPrefix)+Present(original[topologyPrefix.Length..]);
        if(original=="An incompatible cloud identity or version metadata was detected; publication stopped")
            return L("Несовместимый идентификатор облака или метаданные версии; публикация остановлена",
                "Несумісний ідентифікатор хмари або метадані версії; публікацію зупинено",
                original);
        if(original=="No cloud confirmed the current version")
            return L("Ни одно облако не подтвердило текущую версию",
                "Жодна хмара не підтвердила поточну версію",original);
        if(original=="Independent versions: manual KeePassXC Merge required")
            return L("Независимые версии: требуется ручное объединение в KeePassXC",
                "Незалежні версії: потрібне ручне об’єднання у KeePassXC",original);

        // The exception name is stable; the message is localized by .NET or
        // Windows. Never try to translate arbitrary text, paths or cloud names.
        var kind=Regex.Match(original,@"\b[A-Za-z][A-Za-z0-9]*Exception(?=\s*:)",
            RegexOptions.CultureInvariant).Value;
        var code=Classify(original);
        if(code is not null)
        {
            var description=code switch
            {
                "timeout" => L("Сервер не ответил вовремя", "Сервер не відповів вчасно", "Server response timed out"),
                "refused" => L("Сервер отклонил соединение", "Сервер відхилив з’єднання", "Server refused the connection"),
                "dns" => L("Не удалось определить адрес сервера", "Не вдалося визначити адресу сервера", "Could not resolve server address"),
                "offline" => L("Сервер или сеть недоступны", "Сервер або мережа недоступні", "Server or network unreachable"),
                "tls" => L("Не удалось установить защищённое соединение", "Не вдалося встановити захищене з’єднання", "Secure connection failed"),
                "auth" => L("Доступ отклонён сервером", "Сервер відхилив доступ", "Access denied by server"),
                "rate" => L("Сервер ограничил частоту запросов", "Сервер обмежив частоту запитів", "Server rate limit reached"),
                "file" => L("Файл не найден", "Файл не знайдено", "File not found"),
                "permission" => L("Недостаточно прав доступа", "Недостатньо прав доступу", "Insufficient permissions"),
                _ => L("Операция завершилась ошибкой", "Операція завершилася з помилкою", "Operation failed")
            };
            return kind.Length>0 ? description+" ("+kind+")" : description;
        }

        var translated=UiLang.T(original);
        // The ordinary dictionary translates known safety and provider messages.
        // Unknown OS text is handled below instead of escaping unlocalized.
        if(!string.Equals(translated,original,StringComparison.Ordinal) &&
           (UiLang.Active=="ru" || !Regex.IsMatch(translated,@"[\u0400-\u04FF]",
               RegexOptions.CultureInvariant) || UiLang.Active=="uk"))
        {
            // In Ukrainian, a prefix-only translation may retain the original
            // Russian Windows error; callers must use explicit classification.
            if(UiLang.Active!="uk" || !ContainsRussianOnlyText(translated))return translated;
        }

        // Raw English diagnostics are meaningful on an English UI, just as
        // Russian diagnostics are meaningful on a Russian UI. In any other
        // locale, show a localized safe summary rather than the OS-language
        // exception body. Detailed original errors remain in diagnostics.
        var cyrillic=Regex.IsMatch(original,@"[\u0400-\u04FF]",RegexOptions.CultureInvariant);
        if(UiLang.Active=="ru" && cyrillic)return original;
        if(UiLang.Active=="en" && !cyrillic)return original;
        return L("Ошибка операции", "Помилка операції", "Operation failed")+
            (kind.Length>0?" ("+kind+")":"");
    }

    private static bool ContainsRussianOnlyText(string text)
        =>text.Contains("т.к.",StringComparison.OrdinalIgnoreCase) ||
          text.Contains("не удалось",StringComparison.OrdinalIgnoreCase) ||
          text.Contains("ошибка соединения",StringComparison.OrdinalIgnoreCase);

    private static string? Classify(string error)
    {
        // Windows socket message text varies by installed OS language and
        // .NET version. Recognize high-confidence fragments and error codes.
        var s=error.ToLowerInvariant();
        if(Has(s,"10060","0x8007274c","попытка установить соединение была безуспешной",
            "connection attempt failed","timed out","истекло время ожидания","час очікування минув",
            "operation has timed out"))return "timeout";
        if(Has(s,"10061","0x8007274d","actively refused","connection refused",
            "отверг запрос на подключение","соединение не установлено, т.к. конечный компьютер отверг запрос",
            "відхилив запит на підключення"))return "refused";
        if(Has(s,"11001","0x80072af9","no such host is known","name or service not known",
            "не удалось разрешить удаленное имя","не удалось разрешить удалённое имя",
            "неизвестен такой хост","имя узла не найдено"))return "dns";
        if(Has(s,"10051","10065","network is unreachable","host is unreachable",
            "сеть недоступна","узел недоступен"))return "offline";
        if(Has(s,"authenticationexception","ssl connection could not be established",
            "certificate validation","сертификат","сертифікат"))return "tls";
        if(Has(s,"http 401","http 403","response status code does not indicate success: 401",
            "response status code does not indicate success: 403"))return "auth";
        if(Has(s,"http 429","response status code does not indicate success: 429"))return "rate";
        if(Has(s,"filenotfoundexception"))return "file";
        if(Has(s,"unauthorizedaccessexception","access to the path is denied"))return "permission";
        return null;
    }

    private static bool Has(string source,params string[] needles)
        =>needles.Any(needle=>source.Contains(needle,StringComparison.Ordinal));
}

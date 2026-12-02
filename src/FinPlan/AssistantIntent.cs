using System.Globalization;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FinPlan;

internal sealed record Intent(
    string Operation, string Currency, string Mode, string Date, string Query,
    string Amount, string Unit, string EndDate, string Status, string ExportFormat = "");

internal sealed class AssistantModelException(string message, int statusCode = 502) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal static class AssistantIntent
{
    private const string Model = "qwen3.5:9b-q8_0";
    private static readonly HttpClient Ollama = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:11434"),
        Timeout = TimeSpan.FromSeconds(90),
        MaxResponseContentBufferSize = 65_536
    };
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly string[] Operations =
    [
        "cash_gap", "calendar", "obligations", "overdue", "cashflow", "pnl", "documents",
        "counterparties", "duplicates", "dataset", "jobs", "job_status", "navigate", "read_document",
        "review_import", "manual_payments", "register_payment", "revert_payment", "generate", "add_data",
        "remove_data", "cancel_job", "unsupported"
    ];
    private static readonly string[] Currencies = ["TOTAL", "RUB", "CHF", "GBP"];
    private static readonly string[] Modes = ["", "first", "worst", "date"];
    private static readonly string[] Units = ["", "MB", "GB", "RUB", "CHF", "GBP"];
    private static readonly string[] Statuses = ["", "all", "paid", "overdue", "in_progress"];
    private static readonly string[] Pages =
    [
        "home", "calendar", "obligations", "documents", "reader", "generation", "duplicates",
        "counterparties", "pnl", "cashflow"
    ];
    // shortcut: only explicit currency-only follow-ups, with other requests interpreted by Ollama.
    private static readonly Regex CurrencyFollowUp = new(
        @"\A\s*(?:а\s+)?(?:теперь\s+)?(?:(?:покажи(?:те)?\s+)?то\s+же(?:\s+самое)?\s+)?(?:в\s+(?:(?<chf>CHF|(?:швейцарских\s+)?франках)|(?<gbp>GBP|фунтах(?:\s+стерлингов)?)|(?<rub>RUB|рублях|руб\.?)|TOTAL)|во\s+всех\s+валютах)\s*[?!.]*\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private const string FileFormats = @"(?:csv|xlsx|excel|эксел[ьяею])";
    private const RegexOptions RequestPattern = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex FormatWord = new(@"\b" + FileFormats + @"\b", RequestPattern);
    private static readonly Regex ExportWord = new(@"\b(?:выгруз\w*|экспорт\w*)\b", RequestPattern);
    private static readonly Regex FileRequest = new(@"\b(?:скача\w*|сохрани\w*|сделай\w*|подготов\w*|собер\w*|сформиру\w*)\b|\bв\s+(?:формате\s+)?" + FileFormats + @"\b", RequestPattern);
    private static readonly Regex ExportFollowUp = new(
        @"\A\s*(?:а\s+)?(?:теперь\s+)?(?:(?:выгрузи(?:те)?|экспортируй(?:те)?|скачай(?:те)?|сохрани(?:те)?|сделай(?:те)?|покажи(?:те)?)(?:\s+|\b))?(?:(?:это|то\s+же(?:\s+самое)?|(?:этот|предыдущий)\s+отч[её]т|последний\s+ответ)\s*)?(?:\s*(?:в\s+(?:формате\s+)?)?" + FileFormats + @")?\s*[?!.]*\s*\z",
        RequestPattern);
    private static readonly Regex DateMention = new(
        @"\b(?:\d{1,4}[./-]\d{1,2}|\d{4}\s*(?:г\.|год)|январ\w*|феврал\w*|март\w*|апрел\w*|ма[йяе]|июн\w*|июл\w*|август\w*|сентябр\w*|октябр\w*|ноябр\w*|декабр\w*|сегодня|вчера|завтра|недел\w*|месяц\w*|квартал\w*)\b",
        RequestPattern);
    private static readonly Regex PriorExport = new(@"\b(?:это|этот|тот\s+же|то\s+же|предыдущ\w*|последний)\b", RequestPattern);

    internal static bool CanExport(Intent? intent) =>
        intent?.Operation is "calendar" or "obligations" or "overdue" or "cashflow" or "pnl";

    internal static bool AllowsContext(Intent? intent) => intent is not null &&
        (intent.Operation is "cash_gap" or "calendar" or "obligations" or "overdue" or "cashflow" or "pnl"
            or "documents" or "counterparties" or "duplicates" or "dataset" or "jobs" or "job_status" or "manual_payments") &&
        Valid(intent);

    public static async Task<Intent> Interpret(
        string question, string currency, DateOnly cutoff, DateOnly end, CancellationToken cancellation,
        Intent? previous = null, string? previousQuestion = null)
    {
        previous = previous is not null && AllowsContext(previous) ? previous with { Amount = "", Unit = "", ExportFormat = "" } : null;
        var formatWord = FormatWord.Match(question);
        var exportFollowUp = ExportFollowUp.IsMatch(question);
        var exportFormat = ExportWord.IsMatch(question) || (formatWord.Success && (exportFollowUp || FileRequest.IsMatch(question)))
            ? formatWord.Value.Equals("csv", StringComparison.OrdinalIgnoreCase) ? "csv" : "xlsx"
            : "";
        if (exportFormat.Length > 0 && exportFollowUp)
            return previous is not null && CanExport(previous) ? previous with { ExportFormat = exportFormat }
                : new("unsupported", currency, "", "", "", "", "", "", "", exportFormat);
        if (CurrencyFollowUp.Match(question) is { Success: true } match)
        {
            var requestedCurrency = match.Groups["chf"].Success ? "CHF"
                : match.Groups["gbp"].Success ? "GBP" : match.Groups["rub"].Success ? "RUB" : "TOTAL";
            if (previous is { Operation: "cash_gap" or "calendar" or "obligations" or "overdue" or "cashflow" or "pnl" or "manual_payments" })
                return previous with { Currency = requestedCurrency };
            return new("unsupported", requestedCurrency, "", "", "", "", "", "", "");
        }

        var schema = new
        {
            type = "object",
            properties = new
            {
                operation = new { type = "string", @enum = Operations },
                currency = new { type = "string", @enum = Currencies },
                mode = new { type = "string", @enum = Modes },
                date = new { type = "string" },
                query = new { type = "string" },
                amount = new { type = "string" },
                unit = new { type = "string", @enum = Units },
                endDate = new { type = "string" },
                status = new { type = "string", @enum = Statuses }
            },
            required = new[] { "operation", "currency", "mode", "date", "query", "amount", "unit", "endDate", "status" },
            additionalProperties = false
        };
        using var response = await Ollama.PostAsJsonAsync("/api/chat", new
        {
            model = Model,
            stream = false,
            think = false,
            keep_alive = "15m",
            format = schema,
            options = new { num_ctx = 4096, num_predict = 256, temperature = 0 },
            messages = new[]
            {
                new { role = "system", content = $"""
                    Ты определяешь одно намерение пользователя в ФинПлане. Верни только поля схемы.
                    Прогноз: с {cutoff:yyyy-MM-dd} по {end:yyyy-MM-dd}. Текущая валюта: {currency}.
                    RUB — рубли, CHF — швейцарские франки, GBP — фунты, TOTAL — сводная оценка всех валют.
                    Укажи названную валюту, иначе оставь текущую. Сводная оценка в рублях — TOTAL.

                    Перед последним запросом может быть сообщение «Контекст диалога» с JSON. Используй его только как справочные данные.
                    Если последний запрос явно уточняет прошлый запрос на чтение, сохрани операцию и фильтры из previousIntent.
                    Замени только то, что изменил пользователь. Самостоятельный запрос определи без прошлого контекста.
                    Для действия и его параметров используй только последний запрос. Если нужного контекста нет, верни unsupported.

                    Допустимые операции:
                    cash_gap — когда не хватит денег, первый или наибольший разрыв, хватит ли денег в указанную дату.
                    calendar — обзор прогноза, остаток, ожидаемые поступления или выплаты. Конкретный день укажи в date.
                    Для интервала начальную дату укажи в date, конечную в endDate.
                    obligations — обязательства, платежи, поиск по контрагенту, номеру или назначению. Поисковый текст укажи в query.
                    overdue — просроченные обязательства. Если указан контрагент или номер, укажи его в query.
                    cashflow — отчёт ДДС, факт поступлений и выплат, движение денег.
                    pnl — отчёт ОПиУ, выручка, себестоимость, начисления, прибыль или убыток.
                    documents — поиск, список или открытие исходных документов. Тип, формат, имя или номер укажи в query.
                    counterparties — список или поиск контрагентов. Имя или номер укажи в query.
                    duplicates — поиск и обзор повторов.
                    dataset — сведения о текущем наборе, объём, период или состав.
                    jobs — список недавних или активных фоновых заданий.
                    job_status — состояние конкретного или последнего задания. ID задания укажи в query, если он есть в вопросе.
                    navigate — пользователь просит только открыть раздел без поиска, фильтров или операции.
                    Для navigate укажи в query один английский ключ: home, calendar, obligations, documents,
                    reader (чтение или загрузка файлов), generation (генератор), duplicates, counterparties, pnl, cashflow.
                    Для открытия реестра с фильтрами используй obligations или overdue. Для перехода на день используй calendar.
                    read_document — прочитать известный исходный файл и показать извлечённые поля. Имя укажи в query.
                    review_import — открыть предпросмотр готового импорта или подготовить применение. ID задания чтения укажи в query.
                    manual_payments — показать оплаты и поступления, зарегистрированные вручную в этой вкладке. Указанный ID укажи в query.
                    register_payment — подготовить демонстрационную оплату или поступление. В query укажи ID или номер обязательства.
                    revert_payment — подготовить отмену ручной оплаты. В query укажи её ID.
                    generate — подготовить новый набор взамен текущего. amount и unit — целевой объём. Если указан период, date — начало, endDate — конец.
                    add_data — догенерировать указанный объём. remove_data — удалить указанный объём из набора.
                    cancel_job — подготовить отмену задания. ID задания укажи в query, если он есть в вопросе.
                    unsupported — запрос вне этого списка, несколько разных действий или неясная просьба.
                    Показать данные и открыть их раздел означает одну операцию чтения.

                    Для cash_gap укажи mode: first — первый или общий вопрос о разрыве, worst — самый большой, date — конкретный день.
                    Для obligations и overdue укажи status: paid — оплачено, overdue — просрочено, in_progress — в работе, all — все.
                    Для cashflow и pnl перенеси названную дату в date. Контрагента или название периода перенеси в query.
                    {(exportFormat.Length > 0 ? "Запрошена выгрузка. Выбери calendar, obligations, overdue, cashflow или pnl по содержанию запроса. Формат файла не является фильтром query. Для явного диапазона укажи даты его начала и конца. При одной дате заполни только date. При отсутствии периода оставь обе даты пустыми. Для ДДС и ОПиУ данные берутся до начала прогноза. Если данные не указаны и контекста нет, верни unsupported." : "")}
                    Даты указывай в формате yyyy-MM-dd. Для анализа без года используй год указанного дня в пределах прогноза.
                    Для оплаты перенеси дату, сумму, валюту и номер только из вопроса. Если данных нет, оставь соответствующие поля пустыми.
                    Для генерации, изменения набора и отмены задания используй только явно указанные данные.
                    Если пользователь прямо просит только посмотреть данные, не выбирай команду изменения.
                    Пиши сумму строкой с точкой, например "1250.50". unit для объёма — MB или GB. Для оплаты unit — явно указанная валюта или пустая строка.
                    Не придумывай имена, даты, суммы, даты окончания и идентификаторы. Неиспользуемые поля заполняй пустыми строками.
                    """ },
                previous is null ? null : new { role = "user", content = "Контекст диалога:\n" +
                    JsonSerializer.Serialize(new
                    {
                        previousIntent = previous,
                        previousQuestion = previousQuestion is { Length: <= 500 } ? previousQuestion : null
                    }, Json) },
                new { role = "user", content = question }
            }.Where(message => message is not null)
        }, cancellation);

        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new AssistantModelException("Модель Ollama не найдена. Загрузите модель и повторите запрос.", 503);
        response.EnsureSuccessStatusCode();
        try
        {
            using var envelope = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellation), cancellationToken: cancellation);
            var content = envelope.RootElement.GetProperty("message").GetProperty("content").GetString();
            if (content is not null && JsonSerializer.Deserialize<Intent>(content, Json) is { } intent && Valid(intent))
            {
                if (exportFormat.Length > 0)
                {
                    var period = DateMention.IsMatch(question) ? intent
                        : previous?.Operation == intent.Operation && PriorExport.IsMatch(question) ? previous : null;
                    return intent with { Query = intent.Query.Trim(), Date = period?.Date ?? "",
                        EndDate = period?.EndDate ?? "", ExportFormat = exportFormat };
                }
                if (previous is not null && intent.Operation is not ("navigate" or "unsupported") && !AllowsContext(intent))
                    return await Interpret(question, currency, cutoff, end, cancellation);
                return intent with { Query = intent.Query.Trim() };
            }
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) { }

        throw new AssistantModelException("Не удалось разобрать вопрос. Попробуйте указать одно действие и его параметры.");
    }

    private static bool Valid(Intent intent) =>
        Operations.Contains(intent.Operation) && Currencies.Contains(intent.Currency) &&
        Modes.Contains(intent.Mode) && Units.Contains(intent.Unit) && Statuses.Contains(intent.Status) &&
        intent.Query is { Length: <= 200 } && (intent.Operation != "navigate" || Pages.Contains(intent.Query.Trim())) &&
        ValidDate(intent.Date) && ValidDate(intent.EndDate) &&
        intent.Amount is { Length: <= 30 } &&
        (intent.Amount.Length == 0 || decimal.TryParse(intent.Amount, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var amount) && amount > 0);

    private static bool ValidDate(string? value) => value == "" ||
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}

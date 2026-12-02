using System.Globalization;

namespace FinPlan;

internal sealed record ActionDraft(string Operation, string Title, string Description, AssistantMetric[] Details,
    string? Reference = null, long Bytes = 0, GenerationPeriod? Period = null, AssistantPayment? Payment = null);

internal static class AssistantActions
{
    public static ActionDraft Prepare(Intent intent, DemoSnapshot snapshot, DemoStore store, FileJobs jobs, List<Operation> edits)
    {
        var data = snapshot.Data;
        switch (intent.Operation)
        {
            case "register_payment":
            {
                var obligation = data.Obligations.FirstOrDefault(item => Same(item.Id, intent.Query))
                    ?? throw new InvalidDataException("Укажите точный ID основного обязательства. Оплаты корпуса доступны для просмотра.");
                if (!DateOnly.TryParseExact(intent.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    || date < data.OpeningDate || date >= data.End)
                    throw new InvalidDataException("Укажите дату оплаты в пределах набора. Последний день набора недоступен для регистрации.");
                var amount = PositiveAmount(intent.Amount);
                if (intent.Unit.Length > 0 && intent.Unit != obligation.Currency)
                    throw new InvalidDataException($"У этого обязательства валюта {obligation.Currency}. Укажите сумму в этой валюте.");
                var available = obligation.Amount - data.Operations.Where(item => item.Obligation == obligation.Id).Sum(item => item.Amount);
                if (decimal.Round(amount, 2) != amount || amount > available)
                    throw new InvalidDataException("Укажите сумму до копеек. Она не должна превышать остаток с учётом уже записанных оплат.");
                var sum = amount.ToString("F2", CultureInfo.InvariantCulture);
                var draftDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return new(intent.Operation, obligation.Direction == "in" ? "Зарегистрировать поступление" : "Зарегистрировать оплату",
                    date >= data.Cutoff
                        ? $"ФинПлан пересчитает демонстрационный прогноз и перенесёт его начало на {Day(date.AddDays(1))}."
                        : "ФинПлан пересчитает демонстрационный прогноз. Запись хранится в этой вкладке.",
                    [new("Обязательство", obligation.Id), new("Контрагент", obligation.Counterparty),
                        new("Сумма", Display(amount) + " " + obligation.Currency), new("Дата", Day(date))],
                    Payment: new("register", obligation.Id, sum, draftDate));
            }
            case "revert_payment":
            {
                var matches = edits.Where(item => Same(item.Id, intent.Query) || Same(item.Obligation, intent.Query)).Take(2).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException("Укажите ID ручной оплаты из этой вкладки. ID обязательства подойдёт, если у него одна ручная оплата.");
                var payment = matches[0];
                return new(intent.Operation, "Отменить регистрацию оплаты",
                    "ФинПлан удалит ручную запись из этой вкладки и пересчитает прогноз.",
                    [new("Ручная запись", payment.Id), new("Обязательство", payment.Obligation!),
                        new("Сумма", Display(payment.Amount) + " " + payment.Currency), new("Дата", Day(payment.Date))],
                    Payment: new("revert", PaymentId: payment.Id));
            }
            case "read_document":
            {
                if (intent.Query.Length == 0)
                    throw new InvalidDataException("Укажите имя файла из текущего набора. Свои файлы можно выбрать в разделе «Чтение документов».");
                var exact = data.Documents.Where(d => Same(d.Path, intent.Query) || Same(Path.GetFileName(d.Path), intent.Query)).ToArray();
                var matches = exact.Length > 0 ? exact : data.Documents.Where(d => Path.GetFileName(d.Path)
                    .Contains(intent.Query, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException("Укажите одно точное имя файла из раздела «Документы».");
                return new(intent.Operation, "Прочитать документ", "ФинПлан извлечёт поля и подготовит предпросмотр для проверки.",
                    [new("Файл", Path.GetFileName(matches[0].Path))], Reference: matches[0].Path);
            }
            case "cancel_job":
            {
                var job = FindJob(jobs, intent.Query, active: true);
                return new(intent.Operation, "Отменить фоновое задание",
                    "ФинПлан запросит остановку задания.",
                    [new("Задание", job.Id), new("Тип", Kind(job.Kind)), new("Состояние", State(job.State))], Reference: job.Id);
            }
            case "generate":
            case "add_data":
            case "remove_data":
            {
                var amount = PositiveAmount(intent.Amount);
                var factor = intent.Unit switch { "MB" => 1_000_000, "GB" => 1_000_000_000, _ => 0 };
                if (factor == 0 || amount > 9_007_199_254_740_991m / factor || decimal.Round(amount, 3) != amount)
                    throw new InvalidDataException("Укажите объём в МБ или ГБ. Допустимо до трёх знаков после запятой.");
                var bytes = (long)(amount * factor);
                var size = amount.ToString("0.###", CultureInfo.GetCultureInfo("ru-RU")) + (factor == 1_000_000 ? " МБ" : " ГБ");
                if (intent.Operation == "generate")
                {
                    DocumentApi.ValidateGeneration(store, bytes);
                    var period = GenerationPeriod.Parse(NullIfEmpty(intent.Date), NullIfEmpty(intent.EndDate));
                    var range = period is null ? "01.10.2026 – 31.12.2026" : $"{Day(period.Start)} – {Day(period.End)}";
                    return new(intent.Operation, "Создать новый набор",
                        "При успешной генерации новый набор заменит текущий. Исходники текущего набора будут удалены.",
                        [new("Целевой объём", size), new("Период", range), new("Текущий набор", snapshot.Id)], Bytes: bytes, Period: period);
                }
                var add = intent.Operation == "add_data";
                DocumentApi.ValidateResize(snapshot, add ? "add" : "remove", bytes);
                return new(intent.Operation, add ? "Догенерировать данные" : "Уменьшить набор",
                    add ? "ФинПлан добавит связанные реестры и пересчитает календарь и отчёты."
                        : "ФинПлан удалит последние связанные блоки корпуса и пересчитает отчёты. Фактический объём может отличаться от цели.",
                    [new(add ? "Объём добавления" : "Объём удаления", size), new("Текущий набор", snapshot.Id)], Bytes: bytes);
            }
            default:
                throw new InvalidDataException("Действие не поддерживается.");
        }
    }

    public static AssistantConfirmation Execute(ActionDraft draft, DemoSnapshot snapshot, DemoStore store, FileJobs jobs, RecognitionTools tools) =>
        draft.Operation switch
        {
            "register_payment" or "revert_payment" => new("Изменение подготовлено для этой вкладки.", Payment: draft.Payment),
            "read_document" => Job(DocumentIngestionApi.StartKnownRead(snapshot, jobs, tools, draft.Reference!)),
            "generate" => Job(DocumentApi.StartGeneration(store, jobs, draft.Bytes, draft.Period, snapshot.Id)),
            "add_data" => Job(DocumentApi.StartResize(store, jobs, snapshot.Id, "add", draft.Bytes)),
            "remove_data" => Job(DocumentApi.StartResize(store, jobs, snapshot.Id, "remove", draft.Bytes)),
            "cancel_job" => jobs.Cancel(draft.Reference!) ? new("Запрос на отмену принят.", draft.Reference)
                : throw new InvalidDataException("Задание уже завершилось или недоступно для отмены."),
            _ => throw new InvalidDataException("Действие не поддерживается.")
        };

    public static AssistantReply JobReply(Intent intent, DemoSnapshot snapshot, FileJobs jobs)
    {
        if (intent.Operation == "jobs")
        {
            var recent = jobs.Recent().ToArray();
            return new("Фоновые задания", recent.Length == 0 ? "Фоновых заданий пока нет." : "Показаны последние задания.",
                Table: new(["ID задания", "Тип", "Состояние", "Сообщение"], recent.Select(job =>
                    new AssistantRow([job.Id, Kind(job.Kind), State(job.State), job.Error ?? job.Message])).ToArray()));
        }
        FileJobView job = intent.Operation == "review_import" && intent.Query.Length == 0
            ? jobs.Recent().FirstOrDefault(item => item.State == "succeeded" && item.Result?.Preview?.DatasetId == snapshot.Id)
                ?? throw new InvalidDataException("Для текущего набора нет готового предпросмотра. Сначала прочитайте документы.")
            : FindJob(jobs, intent.Query);
        var preview = job.State == "succeeded" && job.Result?.Preview?.DatasetId == snapshot.Id;
        if (intent.Operation == "review_import" && !preview)
            throw new InvalidDataException("У этого задания нет готового предпросмотра для текущего набора.");
        return new(preview ? "Предпросмотр документов" : "Состояние задания",
            preview ? "Откройте предпросмотр и проверьте поля перед включением документов в расчёт." : job.Error ?? job.Message,
            [new("ID задания", job.Id), new("Тип", Kind(job.Kind)), new("Состояние", State(job.State))],
            Navigation: preview ? new("reader", JobId: job.Id) : null);
    }

    public static AssistantReply ManualPayments(Intent intent, List<Operation> edits)
    {
        var matching = edits.Where(edit => (intent.Currency == "TOTAL" || intent.Currency == edit.Currency) &&
            (intent.Query.Length == 0 || Same(edit.Id, intent.Query) || Same(edit.Obligation, intent.Query))).ToArray();
        return new("Ручные оплаты и поступления",
            matching.Length == 0 ? "В этой вкладке нет ручных записей по запросу."
                : "Ручные записи хранятся в этой вкладке. Для отмены укажите ID записи.",
            [new("Найдено", matching.Length.ToString(CultureInfo.InvariantCulture))],
            new(["ID записи", "Обязательство", "Контрагент", "Сумма", "Дата"],
                matching.Reverse().Take(12).Select(edit => new AssistantRow(
                    [edit.Id, edit.Obligation!, edit.Counterparty, Display(edit.Amount) + " " + edit.Currency, Day(edit.Date)])).ToArray()));
    }

    private static FileJobView FindJob(FileJobs jobs, string query, bool active = false)
    {
        var job = query.Length == 0
            ? active ? jobs.Recent().Where(j => j.State is "queued" or "running").Take(2).ToArray() : jobs.Recent().Take(1).ToArray()
            : Guid.TryParseExact(query, "N", out _) && jobs.Get(query.ToLowerInvariant()) is { } exact ? [exact] : [];
        if (job.Length != 1 || active && job[0].State is not ("queued" or "running"))
            throw new InvalidDataException("Укажите ID нужного задания из списка фоновых заданий.");
        return job[0];
    }

    private static AssistantConfirmation Job(FileJobView job) => new("Задание поставлено в очередь.", job.Id);
    private static string Kind(string kind) => kind switch { "generation" => "Набор данных", "reading" => "Чтение", "import" => "Импорт", _ => kind };
    private static string State(string state) => state switch { "queued" => "В очереди", "running" => "В работе", "succeeded" => "Готово", "cancelled" => "Отменено", "failed" => "Ошибка", _ => state };
    private static string Day(DateOnly date) => date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
    private static string Display(decimal value) => value.ToString("N2", CultureInfo.GetCultureInfo("ru-RU"));
    private static bool Same(string? value, string query) => query.Length > 0 && string.Equals(value, query, StringComparison.OrdinalIgnoreCase);
    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
    private static decimal PositiveAmount(string text) => decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && amount > 0
        ? amount : throw new InvalidDataException("Укажите положительную сумму или объём.");
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace FinPlan;

internal static partial class AssistantRead
{
    private const int Limit = 12;
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static AssistantReply Build(DemoSnapshot snapshot, Intent intent, DateOnly cutoff, DateOnly end) =>
        intent.Operation switch
        {
            "calendar" => Calendar(snapshot.Data, intent, cutoff, end),
            "obligations" or "overdue" => Obligations(snapshot, intent, cutoff, end),
            "cashflow" or "pnl" => Report(snapshot.Data, intent, cutoff),
            "documents" => Documents(snapshot, intent.Query),
            "counterparties" => Counterparties(snapshot.Data, intent.Query),
            "duplicates" => Duplicates(snapshot, intent.Query),
            "dataset" => DatasetInfo(snapshot),
            _ => throw new InvalidDataException("Эта команда чтения недоступна.")
        };

    private static AssistantReply Calendar(Dataset data, Intent intent, DateOnly cutoff, DateOnly end)
    {
        var requested = ReadDay(intent.Date, cutoff, end);
        var first = requested ?? cutoff;
        var requestedEnd = ReadDay(intent.EndDate, cutoff, end) ?? requested ?? end;
        if (requestedEnd < first) throw new InvalidDataException("Конец периода не может быть раньше начала.");
        var last = DateOnly.FromDayNumber(Math.Min(requestedEnd.DayNumber, first.DayNumber + Limit - 1));
        var originalEnd = data.End;
        data.End = last;
        try { FinanceCalculator.Calculate(data); }
        finally { data.End = originalEnd; }

        var currency = intent.Currency;
        var rows = data.Calendar.Where(day => day.Date >= first).Select(day =>
        {
            var b = currency == "TOTAL" ? TotalBalance(data, day) : day.Currencies[currency];
            return new AssistantRow([Date(day.Date), Money(b.Opening, currency), Money(b.In, currency), Money(b.Out, currency), Money(b.Closing, currency)]);
        }).ToArray();
        var oneDay = first == requestedEnd;
        var period = oneDay ? $"Показан прогноз на {Date(first)}." : $"Показан прогноз с {Date(first)} по {Date(last)}.";
        if (last < requestedEnd) period += " Остальные дни доступны в календаре.";
        return new("Платёжный календарь", period + RateNote(currency),
            Table: new(["Дата", "Остаток на начало", "Поступления", "Выплаты", "Остаток на конец"], rows),
            Navigation: oneDay ? new("obligations", currency, Iso(first)) : new("calendar", currency));
    }

    private static AssistantReply Obligations(DemoSnapshot snapshot, Intent intent, DateOnly cutoff, DateOnly end)
    {
        var overdue = intent.Operation == "overdue" || intent.Status == "overdue";
        var status = overdue ? "overdue" : intent.Status is "paid" or "in_progress" ? intent.Status : "all";
        var currency = intent.Currency;
        var query = intent.Query.Trim();
        var day = ReadDay(intent.Date, cutoff, end) is { } date ? Iso(date) : "all";
        var data = snapshot.Data;
        var originalEnd = data.End;
        data.End = cutoff;
        CorpusPage page;
        try { page = CorpusApi.Page(snapshot, "obligations", 0, Limit, currency, status, day, query, cutoff); }
        finally { data.End = originalEnd; }
        var rows = page.Obligations.Select(o => new AssistantRow(
            [o.Id, o.Counterparty, Direction(o.Direction), Money(o.Outstanding, o.Currency), Date(o.Due),
                o.Status == "paid" ? "—" : Date(o.Expected), Status(o.Status)],
            ObligationId: o.Id)).ToArray();
        var explanation = PageNote(rows.Length, page.NextCursor is not null, page.Total);
        List<AssistantMetric> metrics = [];
        if (page.Total is { } total) metrics.Add(new("Всего по фильтрам", Count(total)));
        if (overdue && query.Length == 0 && day == "all")
        {
            var buckets = data.Corpus?.Buckets.Where(b => b.Due < cutoff && MatchesCurrency(b.Currency, currency)) ?? [];
            foreach (var direction in new[] { "in", "out" })
            {
                var amount = data.Obligations.Where(o => o.Overdue && o.Direction == direction && MatchesCurrency(o.Currency, currency))
                    .Sum(o => ConvertAmount(o.Outstanding, data, o.Currency, currency));
                amount += buckets.Where(b => b.Direction == direction)
                    .Sum(b => ConvertAmount(b.Outstanding(data.OpeningDate, cutoff), data, b.Currency, currency));
                metrics.Add(new(direction == "in" ? "Просроченные поступления" : "Просроченные выплаты", Money(amount, currency)));
            }
            explanation += $" Просрочка на {Date(cutoff)} учитывает только непогашенный остаток." + RateNote(currency);
        }
        return new(overdue ? "Просроченные обязательства" : "Реестр обязательств", explanation, metrics.ToArray(),
            new(["ID", "Контрагент", "Направление", "Осталось", "Срок", "Дата в прогнозе", "Статус"], rows),
            new("obligations", currency, day, query, status));
    }

    internal static (string Key, string Name)[] ReportLines(bool cash) => cash
            ? [
                ("opening", "Остаток на начало"), ("customer_receipts", "Поступления от покупателей"),
                ("supplier_payments", "Выплаты поставщикам"), ("operating_payments", "Текущие услуги"),
                ("operating_flow", "Операционный поток"), ("equipment_purchase", "Оборудование"),
                ("investing_flow", "Инвестиционный поток"), ("loan_received", "Получение займов"),
                ("loan_repaid", "Погашение займов"), ("financing_flow", "Финансовый поток"),
                ("cash_in", "Всего поступило"), ("cash_out", "Всего выплачено"),
                ("net_flow", "Чистый денежный поток"), ("closing", "Остаток на конец")
            ]
            : [
                ("revenue", "Выручка"), ("cost_of_sales", "Себестоимость"), ("gross_profit", "Валовая прибыль"),
                ("operating_expenses", "Операционные расходы"), ("operating_profit", "Операционная прибыль")
            ];

    private static AssistantReply Report(Dataset data, Intent intent, DateOnly cutoff)
    {
        var report = FinanceCalculator.BuildReports(data);
        var currency = intent.Currency;
        var figures = report.Currencies[currency];
        var cash = intent.Operation == "cashflow";
        var result = figures[cash ? "net_flow" : "operating_profit"];
        var summary = (cash, Math.Sign(result)) switch
        {
            (true, 1) => "Поступления превысили выплаты.",
            (true, -1) => "Выплаты превысили поступления.",
            (true, _) => "Поступления равны выплатам.",
            (false, 1) => "Выручка покрыла себестоимость и операционные расходы.",
            (false, -1) => "Выручка не покрыла себестоимость и операционные расходы.",
            _ => "Операционный результат равен нулю."
        };
        var period = $"Период отчёта начинается {Date(report.Start)}. Операции на дату среза {Date(cutoff)} и позже не входят.";
        var dateNote = string.IsNullOrWhiteSpace(intent.Date) && string.IsNullOrWhiteSpace(intent.EndDate) ? "" :
            " Запрошенные даты отдельно не применены. Чтобы изменить конец отчёта, выберите другую дату начала прогноза.";
        var queryNote = string.IsNullOrWhiteSpace(intent.Query) ? "" : " Итоги относятся ко всему набору по выбранной валюте.";
        AssistantMetric Metric(string label, string key) => new(label, Money(figures[key], currency));
        return new(cash ? "Движение денежных средств" : "Прибыли и убытки", summary + " " + period + dateNote + queryNote + RateNote(currency),
            cash ? [Metric("Поступления", "cash_in"), Metric("Выплаты", "cash_out"), Metric("Чистый поток", "net_flow"), Metric("Остаток на конец", "closing")]
                 : [Metric("Выручка", "revenue"), Metric("Валовая прибыль", "gross_profit"), Metric("Операционная прибыль", "operating_profit")],
            new(["Статья", "Сумма"], ReportLines(cash).Select(line => new AssistantRow([line.Name, Money(figures[line.Key], currency)])).ToArray()),
            new(cash ? "cashflow" : "pnl", currency));
    }

    private static AssistantReply Documents(DemoSnapshot snapshot, string query)
    {
        var data = snapshot.Data;
        var obligations = data.Obligations.ToDictionary(o => o.Id);
        var filters = query.Trim();
        var key = filters.ToLowerInvariant() switch
        {
            "договор" or "договоры" => "contract",
            "счёт" or "счет" or "счета" => "invoice",
            "акт" or "акты" => "act",
            "выписка" or "выписки" => "bank_statement",
            _ => filters
        };
        IEnumerable<AssistantRow> Find()
        {
            foreach (var doc in data.Documents)
            {
                var type = doc.Extraction?.Type ?? doc.Type;
                var o = doc.Obligations.Count == 1 ? obligations.GetValueOrDefault(doc.Obligations[0]) : null;
                (string? Id, string? Number) identifiers = type switch
                {
                    "contract" => (o?.ContractId, o?.Contract ?? doc.Extraction?.Values.GetValueOrDefault("contract")),
                    "invoice" => (o?.InvoiceId, o?.Invoice ?? doc.Extraction?.Values.GetValueOrDefault("invoice")),
                    "act" => (o?.ActId, o?.Act ?? doc.Extraction?.Values.GetValueOrDefault("act")),
                    _ => (null, null)
                };
                var label = DocumentLabel(type);
                if (!Match(key, doc.Path, type, label, identifiers.Id, identifiers.Number, o?.Counterparty)) continue;
                var identified = type is "contract" or "invoice" or "act";
                yield return new([Path.GetFileName(doc.Path), label,
                    identifiers.Id ?? (identified ? "Нет в этом наборе" : "—"),
                    identifiers.Number ?? (identified ? "Не найден" : "—")],
                    SourceUrl: SourceUrl(snapshot, doc.Path));
            }
            if (data.Volume is null) yield break;
            foreach (var file in DocumentApi.ReadVolume(snapshot)?.Files.Where(f => f.Kind != "control") ?? [])
            {
                var label = "Реестр " + (file.Kind switch
                {
                    "contracts" => "договоров", "invoices" => "счетов", "acts" => "актов",
                    "bank" => "банковских операций", "obligations" => "обязательств", "counterparties" => "контрагентов", _ => "корпуса"
                });
                if (Match(key, file.Path, file.Kind, label) || (key == "bank_statement" && file.Kind == "bank"))
                    yield return new([Path.GetFileName(file.Path), label, "—", "—"], SourceUrl: SourceUrl(snapshot, file.Path));
            }
        }
        var matches = Find().Take(Limit + 1).ToArray();
        var rows = matches.Take(Limit).ToArray();
        return new("Документы и реестры", PageNote(rows.Length, matches.Length > Limit),
            Table: new(["Файл", "Тип", "Внутренний ID", "Номер документа"], rows), Navigation: new("documents"));
    }

    private static AssistantReply Counterparties(Dataset data, string query)
    {
        var parties = data.Counterparties.Concat(data.Corpus?.Counterparties ?? []).DistinctBy(cp => cp.Id)
            .Where(cp => Match(query.Trim(), cp.Id, cp.Name)).OrderBy(cp => cp.Name, StringComparer.Create(Ru, true)).ToArray();
        var rows = parties.Take(Limit).Select(cp => new AssistantRow([
            cp.Id, cp.Name,
            Count(data.Obligations.LongCount(o => o.CounterpartyId == cp.Id) + (data.Corpus?.CounterpartyObligations.GetValueOrDefault(cp.Id) ?? 0)),
            Count(data.Operations.LongCount(o => o.CounterpartyId == cp.Id) + (data.Corpus?.CounterpartyOperations.GetValueOrDefault(cp.Id) ?? 0))
        ])).ToArray();
        return new("Контрагенты", PageNote(rows.Length, parties.Length > Limit, parties.Length),
            Table: new(["ID", "Наименование", "Обязательства", "Операции"], rows), Navigation: new("counterparties"));
    }

    private static AssistantReply Duplicates(DemoSnapshot snapshot, string query)
    {
        var dup = snapshot.Data.Duplicates;
        var matches = dup.Documents.Concat(dup.Operations).Concat(dup.Plans).Concat(dup.Conflicts)
            .Where(d => Match(query.Trim(), d.Id, d.Source, d.OriginalSource, d.Reason)).ToArray();
        var rows = matches.Take(Limit).Select(d => new AssistantRow(
            [WithRow(d.Source, d.Row), WithRow(d.OriginalSource, d.OriginalRow), d.Id ?? "—", d.Reason],
            SourceUrl: SourceUrl(snapshot, d.Source))).ToArray();
        return new("Повторы в исходных документах",
            PageNote(rows.Length, matches.Length > Limit, matches.Length) + " Сводные числа относятся ко всем проверенным документам.",
            [new("Файлы", Count(dup.Documents.Count)), new("Строки выписок", Count(dup.Operations.Count)),
             new("Строки планов", Count(dup.Plans.Count)), new("Конфликты", Count(dup.Conflicts.Count))],
            new(["Повтор", "Оригинал", "ID строки", "Причина"], rows), new("duplicates"));
    }

    private static AssistantReply DatasetInfo(DemoSnapshot snapshot)
    {
        var data = snapshot.Data;
        var sources = DatasetFiles.Paths(snapshot.Directory).Select(path => new FileInfo(path).Length).ToArray();
        var formats = data.Volume?.FormatFiles ?? data.Documents.GroupBy(d => Path.GetExtension(d.Path).TrimStart('.').ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Count());
        return new("Текущий набор данных", $"Компания {data.Company}. Данные с {Date(data.OpeningDate)} по {Date(data.End)}. Срез на {Date(data.Cutoff)}.",
            [new("Объём", (sources.Sum() / 1_000_000m).ToString("N2", Ru) + " МБ"), new("Файлы набора", Count(sources.Length)),
             new("Обязательства", Count(data.Obligations.Count + (data.Corpus?.Obligations ?? 0))),
             new("Операции", Count(data.Operations.Count + (data.Corpus?.Operations ?? 0)))],
            new(["Формат исходных файлов", "Количество"], formats.OrderBy(item => item.Key)
                .Select(item => new AssistantRow([item.Key.ToUpperInvariant(), Count(item.Value)])).ToArray()),
            new("generation"));
    }

    internal static Balance TotalBalance(Dataset data, CalendarDay day)
    {
        decimal opening = 0, incoming = 0, outgoing = 0;
        foreach (var (currency, b) in day.Currencies)
        {
            var rate = decimal.Parse(data.Rates[currency], Inv);
            opening += b.Opening * rate;
            incoming += b.In * rate;
            outgoing += b.Out * rate;
        }
        return new(opening, incoming, outgoing, day.TotalRub);
    }

    private static decimal ConvertAmount(decimal amount, Dataset data, string from, string to) =>
        to == "TOTAL" ? amount * decimal.Parse(data.Rates[from], Inv) : amount;

    private static bool MatchesCurrency(string value, string currency) => currency == "TOTAL" || currency == value;
    private static string RateNote(string currency) => currency == "TOTAL" ? " Суммы приведены к рублям по курсам набора." : "";
    private static string Money(decimal amount, string currency) => $"{FinanceCalculator.Money(amount).ToString("N2", Ru)} {(currency == "TOTAL" ? "RUB" : currency)}";
    private static string Count(long count) => count.ToString("N0", Ru);
    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", Inv);
    private static string Date(DateOnly day) => day.ToString("dd.MM.yyyy", Inv);
    private static string WithRow(string path, int? row) => row is { } index ? $"{Path.GetFileName(path)}, строка {index}" : Path.GetFileName(path);
    internal static string Direction(string direction) => direction == "in" ? "Поступление" : "Выплата";
    internal static string Status(string status) => status switch { "overdue" => "Просрочено", "paid" => "Закрыто", _ => "В работе" };
    private static string DocumentLabel(string type) => type switch
    {
        "contract" => "Договор", "invoice" => "Счёт", "act" => "Акт", "bank_statement" => "Выписка", "plan" => "План", _ => "Документ"
    };

    private static DateOnly? ReadDay(string value, DateOnly cutoff, DateOnly end)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", Inv, DateTimeStyles.None, out var day) || day < cutoff || day > end)
            throw new InvalidDataException("Укажите день внутри выбранного периода прогноза.");
        return day;
    }

    private static string PageNote(int count, bool more, long? total = null) =>
        count == 0
            ? more && total != 0 ? "На просмотренной странице записей нет. Продолжите поиск в реестре." : "По заданным условиям ничего не найдено."
            : $"Показано записей {Count(count)}." + (more && (total is null || total > count) ? " Остальные записи доступны в разделе проекта." : "");

    private static bool Match(string query, params string?[] fields) => query.Length == 0 ||
        fields.Any(field => field?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);

    private static string? SourceUrl(DemoSnapshot snapshot, string path) => SourcePath().IsMatch(path) ? $"/datasets/{snapshot.Id}/{path}" : null;

    [GeneratedRegex(@"^(documents|bulk)/[A-Za-z0-9_-]+\.(pdf|docx|xlsx|csv)$", RegexOptions.CultureInvariant)]
    private static partial Regex SourcePath();
}

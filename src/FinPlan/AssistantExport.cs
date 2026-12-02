using System.Globalization;
using System.Text;
using System.Xml;

namespace FinPlan;

internal sealed record AssistantExportFile(byte[] Bytes, string FileName, int RowCount, string Description);

internal static class AssistantExport
{
    private const int MaxRows = 25_000;
    private sealed record Table(string Name, string Description, List<string[]> Rows, int[] NumberColumns);

    internal static AssistantExportFile Build(DemoSnapshot snapshot, Intent intent, DateOnly cutoff, DateOnly end,
        string format, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (format is not ("csv" or "xlsx")) throw new InvalidDataException("Выберите формат CSV или XLSX.");
        var table = intent.Operation switch
        {
            "calendar" => Calendar(snapshot.Data, intent, cutoff, end),
            "obligations" or "overdue" => Obligations(snapshot, intent, cutoff, end, cancellation),
            "cashflow" or "pnl" => Report(snapshot.Data, intent, cutoff),
            _ => throw new InvalidDataException("Для выгрузки выберите календарь, обязательства, ДДС или ОПиУ.")
        };
        cancellation.ThrowIfCancellationRequested();

        using var stream = new MemoryStream();
        if (format == "csv")
            DocumentFiles.Csv(stream, table.Rows.Select(row => row.Select((cell, column) =>
                table.NumberColumns.Contains(column) ? cell : CsvText(cell)).ToArray()));
        else
            DocumentFiles.Xlsx(stream, table.Rows, table.NumberColumns);
        cancellation.ThrowIfCancellationRequested();
        var currency = intent.Currency.ToLowerInvariant();
        return new(stream.ToArray(), $"finplan-{table.Name}-{currency}-{DocumentFiles.Date(cutoff)}.{format}",
            table.Rows.Count - 1, table.Description);
    }

    private static Table Calendar(Dataset data, Intent intent, DateOnly cutoff, DateOnly end)
    {
        CheckReportFilters(intent, "Календарь поддерживает фильтры по валюте и периоду.");
        var (first, last) = ForecastRange(intent, cutoff, end);
        var currency = Currency(intent);
        List<string[]> rows = [["Дата", "Валюта", "Остаток на начало", "Поступления", "Выплаты", "Остаток на конец"]];
        var originalEnd = data.End;
        var originalCutoff = data.Cutoff;
        data.Cutoff = cutoff;
        data.End = last;
        try
        {
            FinanceCalculator.Calculate(data);
            foreach (var day in data.Calendar.Where(day => day.Date >= first))
            {
                var balance = intent.Currency == "TOTAL" ? AssistantRead.TotalBalance(data, day) : day.Currencies[intent.Currency];
                rows.Add([DocumentFiles.Date(day.Date), currency, Money(balance.Opening), Money(balance.In),
                    Money(balance.Out), Money(balance.Closing)]);
            }
        }
        finally
        {
            data.Cutoff = originalCutoff;
            data.End = originalEnd;
        }
        return new("calendar", $"Платёжный календарь с {Day(first)} по {Day(last)}." + RateNote(intent), rows, [2, 3, 4, 5]);
    }

    private static Table Obligations(DemoSnapshot snapshot, Intent intent, DateOnly cutoff, DateOnly end, CancellationToken cancellation)
    {
        var filteredByDate = intent.Date.Length > 0 || intent.EndDate.Length > 0;
        var (first, last) = ForecastRange(intent, cutoff, end);
        var day = filteredByDate && first == last ? DocumentFiles.Date(first) : "all";
        var range = filteredByDate && day == "all";
        var overdue = intent.Operation == "overdue" || intent.Status == "overdue";
        var status = overdue ? "overdue" : intent.Status is "paid" or "in_progress" ? intent.Status : "all";
        var description = overdue ? $"Просроченные обязательства на {Day(cutoff)}." : $"Реестр обязательств на {Day(cutoff)}.";
        if (filteredByDate) description += $" Даты в прогнозе с {Day(first)} по {Day(last)}.";
        List<string[]> rows = [["ID обязательства", "Контрагент", "Направление", "Валюта", "Сумма", "Оплачено",
            "Непогашенный остаток", "Срок оплаты", "Дата в прогнозе", "Статус", "ID договора", "Номер договора",
            "ID счёта", "Номер счёта", "ID акта", "Номер акта"]];
        var data = snapshot.Data;
        var originalEnd = data.End;
        var originalCutoff = data.Cutoff;
        data.End = cutoff;
        try
        {
            long cursor = 0;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var page = CorpusApi.Page(snapshot, "obligations", cursor, MaxRows + 1, intent.Currency, status, day,
                    intent.Query, cutoff);
                if (!range && page.Total > MaxRows) throw TooManyRows();
                foreach (var row in page.Obligations)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (range && (row.Status == "paid" || row.Expected < first || row.Expected > last)) continue;
                    if (rows.Count > MaxRows) throw TooManyRows();
                    rows.Add([XmlText(row.Id), XmlText(row.Counterparty), AssistantRead.Direction(row.Direction), row.Currency,
                        Money(row.Amount), Money(row.Paid), Money(row.Outstanding), DocumentFiles.Date(row.Due),
                        row.Status == "paid" ? "" : DocumentFiles.Date(row.Expected), AssistantRead.Status(row.Status),
                        XmlText(row.ContractId), XmlText(row.Contract), XmlText(row.InvoiceId), XmlText(row.Invoice),
                        XmlText(row.ActId), XmlText(row.Act)]);
                }
                if (page.NextCursor is not { } next) break;
                if (next <= cursor) throw new InvalidDataException("Не удалось выгрузить реестр целиком. Сузьте фильтр.");
                cursor = next;
            }
        }
        finally
        {
            data.Cutoff = originalCutoff;
            data.End = originalEnd;
        }

        return new(overdue ? "overdue" : "obligations", description, rows, [4, 5, 6]);
    }

    private static Table Report(Dataset data, Intent intent, DateOnly cutoff)
    {
        CheckReportFilters(intent, "Отчёты ДДС и ОПиУ поддерживают фильтры по валюте и периоду.");
        var cash = intent.Operation == "cashflow";
        var openingDate = data.OpeningDate;
        var first = RequestedDay(intent.Date) ?? openingDate;
        var last = RequestedDay(intent.EndDate) ?? RequestedDay(intent.Date);
        if (first < openingDate || first > cutoff || last is { } lastDay && (lastDay < first || lastDay >= cutoff))
            throw new InvalidDataException($"Укажите период отчёта с {Day(openingDate)} до {Day(cutoff)}. Дата среза в период не входит.");
        var before = last?.AddDays(1) ?? cutoff;
        var sourceCutoff = data.Cutoff;
        Dictionary<string, decimal> figures;
        try
        {
            decimal? opening = null;
            if (cash && first > openingDate)
            {
                data.Cutoff = first;
                opening = FinanceCalculator.BuildReports(data).Currencies[intent.Currency]["closing"];
            }
            data.OpeningDate = first;
            data.Cutoff = before;
            figures = FinanceCalculator.BuildReports(data).Currencies[intent.Currency];
            if (opening is { } balance)
            {
                figures["opening"] = balance;
                figures["closing"] = balance + figures["net_flow"];
            }
        }
        finally
        {
            data.Cutoff = sourceCutoff;
            data.OpeningDate = openingDate;
        }

        List<string[]> rows = [["Статья", "Сумма", "Валюта", "Начало периода", "Конец периода (исключая дату)"]];
        foreach (var (key, name) in AssistantRead.ReportLines(cash))
            rows.Add([name, Money(figures[key]), Currency(intent), DocumentFiles.Date(first), DocumentFiles.Date(before)]);
        var nameLabel = cash ? "ДДС" : "ОПиУ";
        return new(intent.Operation, $"{nameLabel} с {Day(first)} до {Day(before)}. Конечная дата в отчёт не входит."
            + RateNote(intent), rows, [1]);
    }

    private static (DateOnly First, DateOnly Last) ForecastRange(Intent intent, DateOnly cutoff, DateOnly end)
    {
        var requested = RequestedDay(intent.Date);
        var first = requested ?? cutoff;
        var last = RequestedDay(intent.EndDate) ?? requested ?? end;
        if (first < cutoff || last < first || last > end)
            throw new InvalidDataException($"Укажите период с {Day(cutoff)} по {Day(end)}.");
        return (first, last);
    }

    private static DateOnly? RequestedDay(string value) => value.Length == 0 ? null
        : DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static void CheckReportFilters(Intent intent, string message)
    {
        if (intent.Query.Length > 0 || intent.Status is not ("" or "all")) throw new InvalidDataException(message);
    }

    private static InvalidDataException TooManyRows() => new("В выгрузку помещается до 25 000 строк. Сузьте фильтр по дате, валюте или статусу.");
    private static string Day(DateOnly value) => value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
    private static string Money(decimal value) => DocumentFiles.Number(FinanceCalculator.Money(value));
    private static string Currency(Intent intent) => intent.Currency == "TOTAL" ? "RUB" : intent.Currency;
    private static string RateNote(Intent intent) => intent.Currency == "TOTAL" ? " Суммы приведены к рублям по курсам набора." : "";

    private static string CsvText(string text)
    {
        var index = 0;
        while (index < text.Length && (char.IsWhiteSpace(text[index]) || char.GetUnicodeCategory(text[index]) == UnicodeCategory.Format))
            index++;
        return text.Length > 0 && (text[0] is '\t' or '\r' or '\n' ||
            index < text.Length && text[index] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠') ? "'" + text : text;
    }

    private static string XmlText(string? value)
    {
        if (value is null) return "";
        try { return XmlConvert.VerifyXmlChars(value); }
        catch (XmlException)
        {
            var clean = new StringBuilder(value.Length);
            foreach (var rune in value.EnumerateRunes())
                clean.Append(rune.IsBmp && !XmlConvert.IsXmlChar((char)rune.Value) ? "\uFFFD" : rune.ToString());
            return clean.ToString();
        }
    }
}

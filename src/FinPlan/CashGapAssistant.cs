using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;

namespace FinPlan;

internal static class CashGapAssistant
{
    private sealed record Request(
        [property: JsonPropertyName("datasetId")] string DatasetId,
        [property: JsonPropertyName("chatId")] string? ChatId,
        string Cutoff,
        [property: JsonPropertyName("forecastEnd")] string ForecastEnd,
        string Currency,
        List<Operation>? Edits,
        string? Question,
        [property: JsonPropertyName("planId")] string? PlanId);

    private sealed record Scope(string DatasetId, DateOnly Cutoff, DateOnly End, string Currency, string EditsHash);
    private sealed record ChatTitle(string Title);
    private sealed record PendingAction(string ChatId, Scope Scope, ActionDraft Draft, DateTimeOffset Until, string TurnId);
    private sealed class InvalidRequest(string message, int status = 400) : Exception(message) { public int Status { get; } = status; }

    public static void Map(WebApplication app, DemoStore store, FileJobs jobs, RecognitionTools tools, string token, string output)
    {
        var plans = new ConcurrentDictionary<string, PendingAction>();
        var chat = new AssistantChat(output);
        app.MapGet("/api/assistant/chats", (HttpContext context, string? chatId) => ChatEndpoint(context, false, () =>
        {
            var chats = chat.List();
            var conversation = (chatId is not null ? chat.Read(chatId) : null) ??
                (chats.Length > 0 ? chat.Read(chats[0].Id) : null);
            if (conversation is null) return Problem("Создайте новый чат.", 404);
            return Results.Json(new { chats, chatId = conversation.Id, turns = Messages(conversation) });
        }));
        app.MapPost("/api/assistant/chats", (HttpContext context) => ChatEndpoint(context, true, () =>
        {
            var conversation = chat.Create();
            return Results.Json(new { chats = chat.List(), chatId = conversation.Id, turns = Messages(conversation) });
        }));
        app.MapPatch("/api/assistant/chats/{chatId}", async Task<IResult> (HttpContext context, string chatId) =>
        {
            if (!DocumentApi.Authorized(context, token)) return Results.StatusCode(403);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 4096;
            ChatTitle? request;
            try { request = await JsonSerializer.DeserializeAsync<ChatTitle>(context.Request.Body, JsonFiles.Options, context.RequestAborted); }
            catch (JsonException) { return Problem("Не удалось прочитать название чата."); }
            if (request?.Title?.Trim() is not { Length: > 0 and <= 120 } title || title.Any(char.IsControl))
                return Problem("Введите название чата длиной до 120 символов.");
            return ChatEndpoint(context, true, () =>
            {
                chat.Rename(ReadChat(chatId), title);
                return Results.Json(new { chats = chat.List() });
            });
        });
        app.MapDelete("/api/assistant/chats/{chatId}", (HttpContext context, string chatId) => ChatEndpoint(context, true, () =>
        {
            chat.Delete(ReadChat(chatId));
            RemovePlans(chatId);
            var chats = chat.List();
            if (chats.Length == 0)
            {
                var empty = chat.Create();
                chats = [new(empty.Id, empty.Title)];
            }
            return Results.Json(new { chats });
        }));
        app.MapDelete("/api/assistant/chats/{chatId}/history", (HttpContext context, string chatId) => ChatEndpoint(context, true, () =>
        {
            chat.Clear(ReadChat(chatId));
            RemovePlans(chatId);
            return Results.Json(new { turns = Array.Empty<AssistantChat.Message>() });
        }));
        app.MapGet("/api/assistant/chats/{chatId}/exports/{turnId}", (HttpContext context, string chatId, string turnId) =>
            ChatEndpoint(context, false, () =>
            {
                var message = ReadChat(chatId).Turns.FirstOrDefault(turn => turn.Message.Id == turnId)?.Message;
                if (message?.Export is not { } export || chat.OpenExport(chatId, turnId) is not { } file)
                    return Problem("Файл выгрузки не найден.", 404);
                var type = export.Format == "csv" ? "text/csv; charset=utf-8"
                    : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                return Results.File(file, type, export.FileName);
            }));
        app.MapPost("/api/assistant", async Task<IResult> (HttpContext context) => await Handle(context, false));
        app.MapPost("/api/assistant/confirm", async Task<IResult> (HttpContext context) => await Handle(context, true));

        AssistantChat.Conversation ReadChat(string id) => chat.Read(id) ?? throw new InvalidRequest("Чат не найден.", 404);

        void RemovePlans(string chatId)
        {
            foreach (var entry in plans)
                if (entry.Value.ChatId == chatId) plans.TryRemove(entry.Key, out _);
        }

        IResult ChatEndpoint(HttpContext context, bool write, Func<IResult> operation)
        {
            if (!DocumentApi.Authorized(context, token)) return Results.StatusCode(403);
            if (write && !chat.Gate.Wait(0)) return Problem("Дождитесь завершения текущего запроса.", 409);
            context.Response.Headers.CacheControl = "no-store";
            try { return operation(); }
            catch (InvalidRequest error) { return Problem(error.Message, error.Status); }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                return Problem("Не удалось загрузить или сохранить чат.", 500);
            }
            finally { if (write) chat.Gate.Release(); }
        }

        async Task<IResult> Handle(HttpContext context, bool confirm)
        {
            if (!DocumentApi.Authorized(context, token)) return Results.StatusCode(403);
            if (!chat.Gate.Wait(0)) return Problem("Дождитесь завершения текущего запроса.", 409);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 100_000;
            try
            {
                var request = await JsonSerializer.DeserializeAsync<Request>(context.Request.Body, JsonFiles.Options, context.RequestAborted);
                if (request is null || request.Currency is not ("TOTAL" or "RUB" or "CHF" or "GBP") ||
                    !ReadDate(request.Cutoff, out var cutoff) || !ReadDate(request.ForecastEnd, out var end))
                    return Problem("Проверьте настройки периода и валюты.");
                var conversation = request.ChatId is { } id ? chat.Read(id) : null;
                if (conversation is null) return Problem("Чат не найден.", 404);
                CheckDataset(request.DatasetId);
                var snapshot = store.Load(request.DatasetId);
                if (snapshot.Id != request.DatasetId) throw new InvalidRequest("Набор данных сменился. Обновите страницу.", 409);
                var data = snapshot.Data;
                if (cutoff < data.OpeningDate || cutoff > end || end > data.End)
                    return Problem("Даты выходят за период набора данных.");
                var edits = request.Edits ?? [];
                if (edits.Count > 0) CorpusApi.ApplyEdits(data, edits);
                data.Cutoff = cutoff;
                var scope = new Scope(snapshot.Id, cutoff, end, request.Currency,
                    Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(edits, JsonFiles.Options))));

                if (confirm)
                {
                    if (request.PlanId is not { Length: 32 } planId || !plans.TryGetValue(planId, out var pending) ||
                        pending.Until <= DateTimeOffset.UtcNow || pending.ChatId != conversation.Id)
                        return Problem("План уже использован или устарел. Подготовьте его заново.", 409);
                    if (scope != pending.Scope)
                        return Problem("Набор или настройки изменились. Подготовьте действие заново.", 409);
                    CheckDataset(snapshot.Id);
                    if (!plans.TryRemove(planId, out _))
                        return Problem("Это действие уже подтверждено.", 409);
                    var confirmation = AssistantActions.Execute(pending.Draft, snapshot, store, jobs, tools);
                    try { chat.RecordOutcome(conversation, pending.TurnId, confirmation.Message, confirmation.JobId); }
                    catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
                    {
                        app.Logger.LogWarning(error, "Could not save the assistant action outcome.");
                    }
                    return Results.Json(confirmation);
                }

                if (request.Question?.Trim() is not { Length: > 0 and <= 500 } text)
                    return Problem("Введите запрос длиной до 500 символов.");
                var prior = conversation.Turns.LastOrDefault();
                if (prior?.Message.DatasetId != snapshot.Id) prior = null;
                var intent = await AssistantIntent.Interpret(text, request.Currency, cutoff, end, context.RequestAborted,
                    prior?.Context, prior?.Message.Question);
                CheckDataset(snapshot.Id);
                if (intent.ExportFormat is "csv" or "xlsx")
                {
                    if (!AssistantIntent.CanExport(intent))
                        return Reply(new AssistantReply("Выберите данные для выгрузки",
                            "Можно выгрузить календарь, обязательства, ДДС или ОПиУ. Например, «Выгрузи ДДС в CHF в Excel»."), intent);
                    var file = AssistantExport.Build(snapshot, intent, cutoff, end, intent.ExportFormat, context.RequestAborted);
                    CheckDataset(snapshot.Id);
                    return Reply(new AssistantReply("Выгрузка готова", file.Description,
                        [new("Строк данных", file.RowCount.ToString("N0", CultureInfo.GetCultureInfo("ru-RU")))]), intent, file);
                }
                if (intent.Operation == "cash_gap")
                {
                    var gap = CashGap(data, intent, end);
                    CheckDataset(snapshot.Id);
                    return Reply(gap, intent);
                }
                if (intent.Operation is "register_payment" or "revert_payment" or "read_document" or "generate" or "add_data" or "remove_data" or "cancel_job")
                {
                    var draft = AssistantActions.Prepare(intent, snapshot, store, jobs, edits);
                    CheckDataset(snapshot.Id);
                    var now = DateTimeOffset.UtcNow;
                    foreach (var entry in plans)
                        if (entry.Value.Until <= now) plans.TryRemove(entry.Key, out _);
                    if (plans.Count >= 64) return Problem("Слишком много открытых планов. Дождитесь их закрытия.", 429);
                    var planId = Guid.NewGuid().ToString("N");
                    var message = new AssistantReply(draft.Title, "Проверьте параметры перед подтверждением.",
                        Plan: new(planId, draft.Title, draft.Description, draft.Details));
                    var saved = Save(message with { Explanation = draft.Description, Metrics = draft.Details, Plan = null }, null);
                    plans[planId] = new(saved.Id, scope, draft, now.AddMinutes(5), saved.Turns[^1].Message.Id);
                    return Results.Json(new { answer = message, title = saved.Title, turns = Messages(saved) });
                }
                AssistantReply reply = intent.Operation switch
                {
                    "jobs" or "job_status" or "review_import" => AssistantActions.JobReply(intent, snapshot, jobs),
                    "manual_payments" => AssistantActions.ManualPayments(intent, edits),
                    "navigate" => new("Раздел ФинПлана", "", Navigation: new(intent.Query)),
                    "unsupported" => new("Уточните запрос",
                        "Можно запросить состояние денег, отчёт, обязательства, документы или фоновые задания. Для изменения укажите одно действие и его параметры."),
                    _ => AssistantRead.Build(snapshot, intent, cutoff, end)
                };
                CheckDataset(snapshot.Id);
                return Reply(reply, intent);

                IResult Reply(object answer, Intent contextIntent, AssistantExportFile? file = null)
                {
                    var saved = Save(answer, AssistantIntent.AllowsContext(contextIntent) ? contextIntent : null, file);
                    return Results.Json(new { answer, title = saved.Title, turns = Messages(saved) });
                }

                AssistantChat.Conversation Save(object answer, Intent? contextIntent, AssistantExportFile? file = null) =>
                    chat.Append(conversation, snapshot.Id, text, request.Cutoff, request.ForecastEnd, answer, contextIntent,
                        file, contextIntent?.ExportFormat);
            }
            catch (InvalidRequest error) { return Problem(error.Message, error.Status); }
            catch (AssistantModelException error) { return Problem(error.Message, error.StatusCode); }
            catch (GenerationBusyException error) { return Problem(error.Message, 409); }
            catch (JsonException) { return Problem("Не удалось прочитать запрос."); }
            catch (Exception error) when (error is InvalidDataException or ArgumentException) { return Problem(error.Message); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Problem("Не удалось прочитать данные или сохранить историю диалога.", 500);
            }
            catch (HttpRequestException) { return Problem("Ollama недоступна. Проверьте, что она запущена и модель готова.", 503); }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                return Problem("Ollama отвечает слишком долго. Повторите запрос.", 504);
            }
            finally { chat.Gate.Release(); }
        }

        void CheckDataset(string id)
        {
            if (id != store.Current.Id) throw new InvalidRequest("Набор данных сменился. Обновите страницу.", 409);
        }
    }

    private static IEnumerable<AssistantChat.Message> Messages(AssistantChat.Conversation conversation) =>
        conversation.Turns.Select(turn => turn.Message);

    private static object CashGap(Dataset data, Intent intent, DateOnly end)
    {
        DateOnly? requested = null;
        if (intent.Mode == "date")
        {
            if (!ReadDate(intent.Date, out var date) || date < data.Cutoff || date > end)
                throw new InvalidRequest("Укажите день внутри выбранного периода прогноза.");
            requested = date;
        }
        data.End = end;
        FinanceCalculator.Calculate(data);
        var currency = intent.Currency;
        var days = data.Calendar.Select(day => (day.Date, Balance: BalanceFor(day, data, currency))).ToArray();
        var minimum = days.MinBy(day => day.Balance.Closing);
        var selected = requested is not null ? days.First(day => day.Date == requested)
            : intent.Mode == "worst" ? minimum : days.FirstOrDefault(day => day.Balance.Closing < 0);
        var balance = selected.Balance;
        if (requested is null && balance is { Closing: >= 0 }) balance = null;
        return new
        {
            explanation = Explain(balance),
            date = balance is null ? (DateOnly?)null : selected.Date,
            currency,
            opening = Money(balance?.Opening),
            incoming = Money(balance?.In),
            outgoing = Money(balance?.Out),
            closing = Money(balance?.Closing),
            minimumDate = minimum.Date,
            minimumClosing = Money(minimum.Balance.Closing)
        };
    }

    private static Balance BalanceFor(CalendarDay day, Dataset data, string currency)
    {
        if (currency != "TOTAL") return day.Currencies[currency];
        var opening = 0m;
        var incoming = 0m;
        var outgoing = 0m;
        foreach (var (code, balance) in day.Currencies)
        {
            var rate = decimal.Parse(data.Rates[code], CultureInfo.InvariantCulture);
            opening += balance.Opening * rate;
            incoming += balance.In * rate;
            outgoing += balance.Out * rate;
        }
        return new(opening, incoming, outgoing, day.TotalRub);
    }

    private static string Explain(Balance? balance) => balance switch
    {
        null => "В выбранном периоде остаток на конец дня ни разу не стал отрицательным.",
        { Closing: >= 0 } => "На конец выбранного дня средств хватает для запланированных выплат.",
        { Opening: >= 0 } => "Начального остатка и ожидаемых поступлений не хватает на выплаты этого дня.",
        { In: var incoming, Out: var outgoing } when incoming < outgoing =>
            "День начинается с отрицательного остатка. Выплаты превышают поступления и увеличивают дефицит.",
        { In: var incoming, Out: var outgoing } when incoming > outgoing =>
            "День начинается с отрицательного остатка. Поступления уменьшают дефицит, но не покрывают его полностью.",
        _ => "День начинается с отрицательного остатка. Поступления и выплаты не меняют размер дефицита."
    };

    private static bool ReadDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    private static string? Money(decimal? amount) => amount?.ToString("F2", CultureInfo.InvariantCulture);
    private static IResult Problem(string error, int status = 400) => Results.Json(new { error }, statusCode: status);
}

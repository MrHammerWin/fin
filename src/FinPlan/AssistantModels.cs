namespace FinPlan;

internal sealed record AssistantReply(string Title, string Explanation, AssistantMetric[]? Metrics = null,
    AssistantTable? Table = null, AssistantNavigation? Navigation = null, AssistantPlan? Plan = null);

internal sealed record AssistantMetric(string Label, string Value);
internal sealed record AssistantTable(string[] Columns, AssistantRow[] Rows);
internal sealed record AssistantRow(string[] Cells, string? ObligationId = null, string? SourceUrl = null);
internal sealed record AssistantNavigation(string Page, string? Currency = null, string? Day = null, string? Query = null,
    string? Status = null, string? JobId = null);
internal sealed record AssistantPlan(string Id, string Title, string Description, AssistantMetric[] Details);
internal sealed record AssistantPayment(string Operation, string? ObligationId = null, string? Amount = null,
    string? Date = null, string? PaymentId = null);
internal sealed record AssistantConfirmation(string Message, string? JobId = null, AssistantPayment? Payment = null);

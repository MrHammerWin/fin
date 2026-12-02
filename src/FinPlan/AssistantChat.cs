using System.Text.Json;

namespace FinPlan;

internal sealed class AssistantChat(string output)
{
    internal const string InitialId = "initial";
    private const int MaxTurns = 100;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string directory = Path.Combine(output, ".assistant");
    private readonly object sync = new();

    internal SemaphoreSlim Gate { get; } = new(1, 1);

    internal sealed record Message(string Id, string DatasetId, string Question, string Cutoff, string ForecastEnd,
        JsonElement Answer, string? Outcome = null, string? JobId = null, Download? Export = null);
    internal sealed record Download(string FileName, string Format);
    internal sealed record Turn(Message Message, Intent? Context);
    internal sealed record Conversation(string Id, string? Title, Turn[] Turns);
    internal sealed record Summary(string Id, string? Title);

    internal Summary[] List()
    {
        lock (sync)
        {
            var paths = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "chat-*.json") : [];
            var ids = paths.Select(path => Path.GetFileNameWithoutExtension(path)[5..]).Append(InitialId).Distinct();
            // shortcut: reads each chat to list titles, use a separate index if histories make this slow.
            return ids.OrderByDescending(id => File.GetLastWriteTimeUtc(
                    id == InitialId && !File.Exists(ChatPath(id)) ? LegacyPath : ChatPath(id)))
                .Select(Read).OfType<Conversation>().Select(chat => new Summary(chat.Id, chat.Title)).ToArray();
        }
    }

    internal Conversation Create()
    {
        var chat = new Conversation(Guid.NewGuid().ToString("N"), null, []);
        Write(chat);
        return chat;
    }

    internal Conversation? Read(string chatId)
    {
        if (chatId != InitialId && !IsId(chatId)) return null;
        lock (sync)
        {
            var path = ChatPath(chatId);
            if (File.Exists(path))
            {
                var chat = JsonSerializer.Deserialize<Conversation>(File.ReadAllText(path), Json);
                if (chat is null && chatId == InitialId) return null;
                if (chat is null || chat.Id != chatId || chat.Turns is null)
                    throw new JsonException("Invalid chat document.");
                return chat;
            }
            if (chatId != InitialId) return null;
            var turns = File.Exists(LegacyPath) ? JsonSerializer.Deserialize<Turn[]>(File.ReadAllText(LegacyPath), Json) ?? [] : [];
            return new(InitialId, turns.FirstOrDefault()?.Message.Question, turns);
        }
    }

    internal Conversation Append(Conversation conversation, string datasetId, string question, string cutoff, string end,
        object answer, Intent? context, AssistantExportFile? export = null, string? format = null)
    {
        if (export is not null && format is not ("csv" or "xlsx")) throw new ArgumentOutOfRangeException(nameof(format));
        var message = new Message(Guid.NewGuid().ToString("N"), datasetId, question, cutoff, end,
            JsonSerializer.SerializeToElement(answer, Json),
            Export: export is null ? null : new(export.FileName, format!));
        var turns = conversation.Turns.TakeLast(MaxTurns - 1).Append(new(message, context)).ToArray();
        var updated = conversation with { Title = conversation.Title ?? question, Turns = turns };
        lock (sync)
        {
            var exportPath = export is null ? null : ExportPath(conversation.Id, message.Id);
            try
            {
                if (exportPath is not null)
                {
                    Directory.CreateDirectory(ExportDirectory(conversation.Id));
                    File.WriteAllBytes(exportPath, export!.Bytes);
                }
                Write(updated);
            }
            catch
            {
                if (exportPath is not null) TryDeleteFile(exportPath);
                throw;
            }
            foreach (var expired in conversation.Turns.SkipLast(MaxTurns - 1))
                if (expired.Message.Export is not null) TryDeleteFile(ExportPath(conversation.Id, expired.Message.Id));
        }
        return updated;
    }

    internal Stream? OpenExport(string chatId, string turnId)
    {
        if ((chatId != InitialId && !IsId(chatId)) || !IsId(turnId)) return null;
        lock (sync)
        {
            try { return new FileStream(ExportPath(chatId, turnId), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        }
    }

    internal void RecordOutcome(Conversation conversation, string turnId, string outcome, string? jobId)
    {
        var index = Array.FindIndex(conversation.Turns, turn => turn.Message.Id == turnId);
        if (index < 0) return;
        var turns = (Turn[])conversation.Turns.Clone();
        turns[index] = turns[index] with { Message = turns[index].Message with { Outcome = outcome, JobId = jobId } };
        Write(conversation with { Turns = turns });
    }

    internal void Clear(Conversation conversation)
    {
        lock (sync)
        {
            RemoveLegacy(conversation);
            Write(conversation with { Turns = [] });
            RemoveExports(conversation.Id);
        }
    }

    internal void Rename(Conversation conversation, string title) => Write(conversation with { Title = title });

    internal void Delete(Conversation conversation)
    {
        lock (sync)
        {
            if (conversation.Id == InitialId)
            {
                RemoveLegacy(conversation);
                Write(InitialId, null); // Reserve the initial ID without restoring its history.
            }
            else File.Delete(ChatPath(conversation.Id));
            RemoveExports(conversation.Id);
        }
    }

    private string LegacyPath => Path.Combine(directory, "history.json");
    private string ChatPath(string chatId) => Path.Combine(directory, $"chat-{chatId}.json");
    private string ExportDirectory(string chatId) => Path.Combine(directory, "exports", chatId);
    private string ExportPath(string chatId, string turnId) => Path.Combine(ExportDirectory(chatId), turnId);

    private static bool IsId(string value) => Guid.TryParseExact(value, "N", out var id) && value == id.ToString("N");

    private void RemoveLegacy(Conversation conversation)
    {
        if (conversation.Id != InitialId || !File.Exists(LegacyPath)) return;
        // Keep the conversation readable if the next write fails.
        if (!File.Exists(ChatPath(InitialId))) Write(conversation);
        File.Delete(LegacyPath);
    }

    private void RemoveExports(string chatId)
    {
        var path = ExportDirectory(chatId);
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void Write(Conversation chat) => Write(chat.Id, chat);

    private void Write(string chatId, Conversation? chat)
    {
        lock (sync)
        {
            Directory.CreateDirectory(directory);
            var path = ChatPath(chatId);
            var temporary = path + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(chat, Json));
                File.Move(temporary, path, overwrite: true);
            }
            finally { TryDeleteFile(temporary); }
        }
    }
}

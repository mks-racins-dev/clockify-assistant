using ClockifyAssistant.Application;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ClockifyAssistant.Host.Telegram;

/// <summary>Handles one Telegram update: allowlist, deduplication by Update ID, voice transcription, routing.</summary>
public sealed class TelegramUpdateHandler(
    ITelegramBotClient bot, IAppDbContext db, AssistantBot assistant, IVoiceTranscriptionService transcriber,
    ClockifyCatalogService catalog, NotificationService notifications, INotifier notifier, IOptions<AppOptions> options, TimeContext time, ILogger<TelegramUpdateHandler> log)
{
    public async Task HandleAsync(Update update, CancellationToken ct)
    {
        var from = update.Message?.From ?? update.CallbackQuery?.From;
        var chat = update.Message?.Chat ?? update.CallbackQuery?.Message?.Chat;
        if (from is null || chat is null) return;

        // Access only for the allowed user in a private chat — checked for every update and callback.
        if (from.Id != options.Value.AllowedTelegramUserId || chat.Type != ChatType.Private)
        {
            log.LogWarning("Отклонён update {UpdateId} от пользователя {UserId} в чате типа {ChatType}", update.Id, from.Id, chat.Type);
            if (update.CallbackQuery is { } cq) await bot.AnswerCallbackQuery(cq.Id, "Нет доступа", cancellationToken: ct);
            return;
        }

        // UC-24: duplicate updates are ignored.
        var incoming = new IncomingMessage
        {
            UpdateId = update.Id, MessageId = update.Message?.MessageId, Kind = update.Type.ToString(),
            Text = update.Message?.Text ?? update.CallbackQuery?.Data, ReceivedUtc = time.NowUtc,
        };
        db.IncomingMessages.Add(incoming);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            log.LogInformation("Повторный update {UpdateId} пропущен", update.Id);
            return;
        }

        var settings = await catalog.GetSettingsAsync(ct);
        if (settings.TelegramChatId != chat.Id)
        {
            var firstContact = settings.TelegramChatId is null;
            settings.TelegramChatId = chat.Id;
            await db.SaveChangesAsync(ct);
            // Deliver what was missed while the chat was unknown (each notification still at most once).
            if (firstContact) await notifications.CatchUpAsync(ct);
        }

        try
        {
            if (update.CallbackQuery is { } callback) await HandleCallbackAsync(callback, ct);
            else if (update.Message is { } message) await HandleMessageAsync(message, incoming, ct);
            incoming.Status = "Processed";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError(ex, "Ошибка обработки update {UpdateId}", update.Id);
            // Drop half-applied tracked changes; only the incoming message status is persisted.
            if (db is DbContext context) context.ChangeTracker.Clear();
            incoming.Status = "Failed";
            incoming.Error = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            db.IncomingMessages.Update(incoming);
            await notifier.SendAsync("⚠️ Ошибка при обработке. Сообщение сохранено, попробуйте ещё раз или используйте /add.", ct);
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task HandleMessageAsync(Message message, IncomingMessage incoming, CancellationToken ct)
    {
        string? text = message.Text;
        var isVoice = false;
        if (message.Voice is not null || message.Audio is not null)
        {
            text = await TranscribeAsync(message, ct);
            if (text is null) return;
            incoming.Text = text;
            isVoice = true;
            await notifier.SendAsync($"🎙 Распознано: «{text}»", ct);
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            await notifier.SendAsync("Поддерживаются текст и голосовые сообщения.", ct);
            return;
        }
        await bot.SendChatAction(message.Chat.Id, ChatAction.Typing, cancellationToken: ct);
        foreach (var reply in await assistant.HandleTextAsync(text, isVoice, ct)) await notifier.SendAsync(reply, ct);
    }

    /// <summary>UC-03: download, transcribe, always delete the temporary file.</summary>
    private async Task<string?> TranscribeAsync(Message message, CancellationToken ct)
    {
        var fileId = message.Voice?.FileId ?? message.Audio!.FileId;
        var size = message.Voice?.FileSize ?? message.Audio?.FileSize ?? 0;
        if (size > options.Value.MaxAudioBytes)
        {
            await notifier.SendAsync($"Аудио слишком большое (максимум {options.Value.MaxAudioBytes / 1024 / 1024} МБ).", ct);
            return null;
        }

        var path = Path.Combine(Path.GetTempPath(), $"voice-{Guid.NewGuid():N}.ogg");
        try
        {
            var file = await bot.GetFile(fileId, ct);
            await using (var fs = System.IO.File.Create(path))
                await bot.DownloadFile(file.FilePath!, fs, ct);
            await using var read = System.IO.File.OpenRead(path);
            var text = await transcriber.TranscribeAsync(read, "voice.ogg", ct);
            if (string.IsNullOrWhiteSpace(text))
            {
                await notifier.SendAsync("Не удалось распознать речь. Попробуйте ещё раз или напишите текстом.", ct);
                return null;
            }
            return text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Транскрипция не удалась");
            await notifier.SendAsync("Транскрипция недоступна. Напишите задачу текстом или используйте /add.", ct);
            return null;
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch (IOException) { }
        }
    }

    private async Task HandleCallbackAsync(CallbackQuery cq, CancellationToken ct)
    {
        CallbackOutcome outcome;
        try
        {
            outcome = await assistant.HandleCallbackAsync(cq.Data ?? "", cq.From.Id, ct);
        }
        catch (FormatException)
        {
            outcome = new("Кнопка устарела", []);
        }
        await bot.AnswerCallbackQuery(cq.Id, outcome.Toast, cancellationToken: ct);
        foreach (var r in outcome.Replies) await notifier.SendAsync(r, ct);
    }
}

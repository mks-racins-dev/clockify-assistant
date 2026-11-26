using ClockifyAssistant.Application;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Telegram.Bot.Types.ReplyMarkups;

namespace ClockifyAssistant.Host.Telegram;

public sealed class TelegramNotifier(ITelegramBotClient bot, IAppDbContext db, ILogger<TelegramNotifier> log) : INotifier
{
    public async Task<long?> SendAsync(BotReply reply, CancellationToken ct)
    {
        var chatId = await db.UserSettings.AsNoTracking().OrderBy(s => s.Id).Select(s => s.TelegramChatId).FirstOrDefaultAsync(ct);
        if (chatId is null)
        {
            log.LogWarning("Чат пользователя неизвестен — отправьте боту /start");
            return null;
        }

        long? last = null;
        foreach (var page in TimesheetGenerator.Paginate(reply.Text, reply.Buttons))
        {
            ReplyMarkup? markup = page.Buttons is { Count: > 0 }
                ? new InlineKeyboardMarkup(page.Buttons.Select(row => row.Select(b => InlineKeyboardButton.WithCallbackData(b.Text, b.Data))))
                : reply.MainMenu
                    ? new ReplyKeyboardMarkup(BotReply.MenuLayout.Select(row => row.Select(t => new KeyboardButton(t))))
                    {
                        ResizeKeyboard = true,
                        IsPersistent = true,
                        InputFieldPlaceholder = "Напишите или надиктуйте, что сделали",
                    }
                    : null;
            var msg = await bot.SendMessage(chatId.Value, page.Text, replyMarkup: markup, cancellationToken: ct);
            last = msg.MessageId;
        }
        return last;
    }
}

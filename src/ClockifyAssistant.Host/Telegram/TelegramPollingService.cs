using ClockifyAssistant.Application;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ClockifyAssistant.Host.Telegram;

/// <summary>Long polling (single replica). Updates are processed sequentially, each in its own DI scope.</summary>
public sealed class TelegramPollingService(ITelegramBotClient bot, IServiceScopeFactory scopes, ILogger<TelegramPollingService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await InitializeAsync(ct);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var wait = TimeSpan.FromSeconds(Math.Min(300, 5 * attempt));
                log.LogError(ex, "Не удалось подключиться к Telegram (проверьте TELEGRAM_BOT_TOKEN), повтор через {Wait}", wait);
                await Task.Delay(wait, ct);
            }
        }
        await PollAsync(ct);
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        await bot.DeleteWebhook(cancellationToken: ct);
        await bot.SetMyCommands(
        [
            new BotCommand { Command = "today", Description = "Задачи за сегодня" },
            new BotCommand { Command = "summary", Description = "Сводка и утверждение" },
            new BotCommand { Command = "yesterday", Description = "Сводка за вчера" },
            new BotCommand { Command = "week", Description = "Недельная статистика" },
            new BotCommand { Command = "add", Description = "Добавить задачу" },
            new BotCommand { Command = "pending", Description = "Незакрытые дни" },
            new BotCommand { Command = "templates", Description = "Шаблоны" },
            new BotCommand { Command = "projects", Description = "Проекты и алиасы" },
            new BotCommand { Command = "refresh", Description = "Обновить из Clockify" },
            new BotCommand { Command = "status", Description = "Статус" },
            new BotCommand { Command = "help", Description = "Помощь" },
        ], cancellationToken: ct);

        var me = await bot.GetMe(ct);
        log.LogInformation("Telegram bot @{Username} запущен (long polling)", me.Username);
    }

    private async Task PollAsync(CancellationToken ct)
    {
        int offset = 0;
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            Update[] updates;
            try
            {
                updates = await bot.GetUpdates(offset, 50, 30, [UpdateType.Message, UpdateType.CallbackQuery], ct);
                delay = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is ApiRequestException or HttpRequestException or RequestException)
            {
                log.LogWarning(ex, "Ошибка получения updates, повтор через {Delay}", delay);
                await Task.Delay(delay, ct);
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
                continue;
            }

            foreach (var update in updates)
            {
                offset = update.Id + 1;
                await using var scope = scopes.CreateAsyncScope();
                try
                {
                    await scope.ServiceProvider.GetRequiredService<TelegramUpdateHandler>().HandleAsync(update, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log.LogError(ex, "Необработанная ошибка update {UpdateId}", update.Id);
                }
            }
        }
    }
}

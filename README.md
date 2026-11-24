# Clockify Assistant

Персональный Telegram-бот: собирает за день выполненные задачи (текстом или голосом), добавляет регулярные шаблоны, в 16:00 показывает версионированную сводку и записывает в Clockify **только явно утверждённую версию**.

Стек: .NET 10, ASP.NET Core host, PostgreSQL + EF Core, Quartz.NET, Telegram.Bot (long polling), OpenAI (Structured Outputs + транскрипция), Docker, Railway.

## Структура

```
src/
  ClockifyAssistant.Domain          сущности, календарь (праздники ЛР), распределение интервалов, state machine
  ClockifyAssistant.Application     сценарии: рабочий день, записи, предложения, сводка, утверждение, синхронизация, бот
  ClockifyAssistant.Infrastructure  EF Core (PostgreSQL), Clockify REST клиент, OpenAI, seed шаблонов и алиасов
  ClockifyAssistant.Host            long polling, Quartz-джобы, health check, DI
tests/
  ClockifyAssistant.UnitTests         домен и сценарии на EF InMemory с фейками
  ClockifyAssistant.IntegrationTests  PostgreSQL (Testcontainers), WireMock (Clockify), сквозной сценарий
```

## Рабочий день

- 08:00–16:00 Europe/Riga, без обеда, норма 480 минут. Изменяется через `/settings`.
- 08:00 — день создаётся, ежедневные и недельные шаблоны добавляются как «предполагаемые» (оценка).
- 16:00 — сводка: ручные записи Clockify и активный таймер читаются из Clockify, при дефиците предлагаются дополнительные шаблоны. Они не учитываются, пока вы не подтвердите, что задача действительно была выполнена.
- 18:00 — напоминание, если сводка не утверждена. Пятница 18:00 — недельная статистика.
- После перезапуска пропущенные уведомления досылаются (каждое не более одного раза).

## Гарантии записи в Clockify

- В Clockify пишется только утверждённая кнопкой версия. Текст «утверди» не утверждает.
- Любое изменение после сводки делает кнопку недействительной: проверяются версия, подпись (хэш) и статус дня.
- Снимок версии и операции outbox создаются в одной транзакции. Уникальный индекс `Outbox.RevisionEntryId` не даёт повторному или параллельному утверждению создать второй набор операций.
- Перед каждым POST бот сверяется с Clockify. Если ответ потерян, повторного POST вслепую не будет; при неоднозначности операция уходит на ручную проверку (`/pending`).
- PUT/DELETE отправляются, только если запись в Clockify не менялась вручную. Иначе это конфликт, и решение за вами: применить наше изменение или оставить версию Clockify.
- 401/403 — синхронизация останавливается. 429 — учитывается `Retry-After`. 5xx/таймаут — ограниченный backoff.
- Ручные записи Clockify учитываются в итогах и занятых интервалах, но не создаются повторно.
- Повторные Telegram update отсекаются по уникальному `UpdateId`.

## Локальный запуск

```bash
cp .env.example .env          # заполнить токены
docker compose up --build     # PostgreSQL + приложение (миграции применяются при RUN_MIGRATIONS=true)
```

Без Docker:

```bash
docker compose up -d db
cd src/ClockifyAssistant.Host
dotnet user-secrets set TELEGRAM_BOT_TOKEN "..."
dotnet user-secrets set ALLOWED_TELEGRAM_USER_ID "..."
dotnet user-secrets set CLOCKIFY_API_KEY "..."
dotnet user-secrets set OPENAI_API_KEY "..."
dotnet user-secrets set ConnectionStrings:Database "Host=localhost;Database=clockify_assistant;Username=postgres;Password=postgres"
dotnet run -- migrate         # миграции + seed шаблонов (отдельный контролируемый шаг)
dotnet run
```

Затем напишите боту `/start`, затем `/refresh`: каталог загрузится, и бот проверит, что все шаблоны нашли свой проект в Clockify.

## Переменные окружения

| Переменная | Назначение |
|---|---|
| `TELEGRAM_BOT_TOKEN` | токен от BotFather |
| `ALLOWED_TELEGRAM_USER_ID` | единственный разрешённый пользователь (только личный чат) |
| `CLOCKIFY_API_KEY` | ключ API Clockify |
| `CLOCKIFY_WORKSPACE_ID` | необязательно; по умолчанию активный workspace пользователя |
| `CLOCKIFY_BASE_URL` | необязательно; региональный endpoint, напр. `https://euc1.clockify.me/api/v1/` |
| `OPENAI_API_KEY`, `OPENAI_MODEL`, `OPENAI_TRANSCRIBE_MODEL` | разбор сообщений и транскрипция |
| `ConnectionStrings__Database` или `DATABASE_URL` | PostgreSQL (поддерживается формат `postgres://`) |
| `RUN_MIGRATIONS` | `true` — применить миграции при старте |
| `App__WorkStart`, `App__WorkEnd`, `App__TargetMinutes` | значения по умолчанию до первой настройки |
| `Schedule__Summary` и др. | cron-выражения Quartz (см. `appsettings.json`) |

## Railway

1. Создайте проект из GitHub-репозитория и добавьте PostgreSQL.
2. В сервисе приложения задайте Variables из таблицы. `DATABASE_URL` берётся как ссылка на сервис PostgreSQL (`${{Postgres.DATABASE_URL}}`).
3. Replicas = 1 (long polling), Restart policy = Always, Healthcheck path `/health`. Публичный домен не нужен.
4. Миграции: Pre-deploy command `dotnet ClockifyAssistant.Host.dll migrate` или `RUN_MIGRATIONS=true`.
5. Включите backups для PostgreSQL. Ошибки видны в логах сервиса, состояние очереди — в `/status`.

## Команды

`/today` `/yesterday` `/summary [дата]` `/week` `/add Клиент; описание; минуты [; дата]` `/edit N минуты|описание` `/delete N`
`/templates` `/template_set ID мин` `/template_off ID` `/template_on ID` `/template_add …` `/projects` `/alias алиас = Клиент`
`/refresh` `/dayoff [дата]` `/vacation дд.мм-дд.мм` `/sick [дата]` `/workday дата` `/pending` `/status` `/settings` `/help`

## Тесты

```bash
dotnet test tests/ClockifyAssistant.UnitTests
dotnet test tests/ClockifyAssistant.IntegrationTests   # нужен Docker
```

Реальные записи в Clockify тестируйте только в отдельном workspace (`CLOCKIFY_WORKSPACE_ID`).

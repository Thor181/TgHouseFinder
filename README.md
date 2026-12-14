# TgHouseFinder

Читает посты в Telegram-группах и каналах, где вы состоите (через ваш аккаунт — «юзербот»), отдаёт каждый пост LLM вместе с вашими критериями и присылает в личку через бота только подходящие.

```
группы ──► Userbot (WTelegramClient) ──► очередь ──► предфильтр ──► LLM (любая, OpenAI-формат) ──► Control-бот ──► вам
                                                     (дубли, короткие,          │
                                                      не отслеживаемые)    SQLite: критерии, чаты, история
```

## Что нужно

1. **.NET 10 SDK**.
2. **api_id / api_hash** — https://my.telegram.org → API development tools.
3. **Токен бота** — создайте бота у @BotFather.
4. **LLM** — любой OpenAI-совместимый endpoint (см. ниже).

## Настройка

Секреты лучше хранить в user-secrets, а не в `appsettings.json`:

```bash
cd src/TgHouseFinder
dotnet user-secrets set "TelegramApi:ApiId" "1234567"
dotnet user-secrets set "TelegramApi:ApiHash" "abcdef..."
dotnet user-secrets set "TelegramApi:Phone" "+79991234567"
dotnet user-secrets set "Bot:Token" "123456:ABC..."
dotnet user-secrets set "Llm:ApiKey" "sk-..."
```

Также можно через переменные окружения: `Llm__ApiKey`, `Bot__Token` и т.д.

### Выбор LLM

Подойдёт любой провайдер с OpenAI Chat Completions API: меняете `Llm:BaseUrl`, `Llm:Model`, `Llm:ApiKey`, код трогать не надо.

| Провайдер | BaseUrl | Пример Model | ResponseFormat |
|---|---|---|---|
| OpenAI | `https://api.openai.com/v1` | `gpt-4o-mini` | `json_schema` |
| OpenRouter | `https://openrouter.ai/api/v1` | `anthropic/claude-haiku-4.5`, `google/gemini-2.5-flash`, … | `json_schema` или `json_object` |
| DeepSeek | `https://api.deepseek.com/v1` | `deepseek-chat` | `json_object` |
| Groq | `https://api.groq.com/openai/v1` | `llama-3.3-70b-versatile` | `json_object` |
| Anthropic (OpenAI-compat) | `https://api.anthropic.com/v1/` | `claude-haiku-4-5` | `text` |
| Ollama (локально, бесплатно) | `http://localhost:11434/v1` | `qwen2.5:7b` | `json_object` или `text` |
| LM Studio | `http://localhost:1234/v1` | имя загруженной модели | `text` |

`Llm:ResponseFormat`:
- `json_schema` — строгая JSON-схема (самый надёжный вариант, если провайдер её поддерживает);
- `json_object` — просто «верни JSON», формат описан в промпте;
- `text` — без `response_format`, JSON вытаскивается из текста ответа. Работает с любой моделью.

Если провайдер ругается на `response_format`, переключитесь на `json_object` или `text`.
Если модель ругается на `temperature` (так бывает у reasoning-моделей), поставьте `"Temperature": null`.

Остальное: `Llm:MaxConcurrency` (сколько параллельных запросов к LLM), `Llm:TimeoutSeconds`, `Llm:MaxTokens`.

### Jev вместо LLM

Вместо обычной LLM посты может проверять [Jev](https://docs.aimlapi.com/api-references/decision-models/typesafe/jev) — «System One»-модель TypeSafe. Она не генерирует текст, а отвечает на типизированные вопросы вероятностями, поэтому быстрее и дешевле. Ограничения: причина в `reason` собирается из вероятностей (без пояснений своими словами). Цену числом Jev не возвращает, но отдельно проверяет её против бюджета из критериев (в бюджете / выше / не указана): если цена выше бюджета, пост отклоняется. Район не извлекается, число комнат — да.

```bash
dotnet user-secrets set "Jev:ApiKey" "..."
```

`Jev:BaseUrl` по умолчанию `https://api.aimlapi.com/v1` (запрос идёт на `{BaseUrl}/decisions`), `Jev:Model` — `typesafe/jev` или закреплённая версия `typesafe/jev-1.14`.

Переключаться можно прямо в боте: `/model` покажет кнопки **LLM / Jev** (или `/model jev`, `/model llm`). Выбор сохраняется в базе и действует сразу, без перезапуска. Модель по умолчанию задаётся `App:Classifier` (`llm` или `jev`).

## Запуск

```bash
dotnet run --project src/TgHouseFinder
```

1. При первом запуске в консоли спросят код из Telegram (и пароль 2FA, если он включён). Сессия сохранится в `userbot.session`. **Этот файл даёт полный доступ к аккаунту, никому его не передавайте.**
2. Напишите своему боту `/start`: он ответит вашим user id. Пропишите его в `Bot:OwnerUserId` и перезапустите. После этого бот отвечает только вам.
3. В боте всё доступно кнопками: после `/start` внизу появляется клавиатура (📋 Критерии, 💬 Мои чаты, 🧪 Тест текста, 🔁 Тест последних, 🚫 Отклонённые, 👁 Отслеживаемые, 🎯 Порог, ⏯ Пауза / старт, 📊 Статистика). Если действию нужен текст (критерии, объявление для теста, ссылка на чат), бот попросит прислать его следующим сообщением. Те же действия доступны командами:
   - `/criteria Сдаётся 1-комнатная квартира или студия, до 40 000 ₽/мес, рядом с метро, без комиссии, не агентство`
   - `/test <вставьте текст объявления>` — проверить, как LLM понимает критерии
   - `/testlast 20` — прогнать последние 20 сообщений каждого отслеживаемого чата (или `/testlast 20 @username` для одного чата) и посмотреть вердикт по каждому. Это тестовый прогон, в историю ничего не пишется. Максимум 50 сообщений на чат; каждое сообщение — отдельный запрос к LLM.
   - `/chats` — отметить кнопками группы, за которыми следить (или `/watch @username`)
   - `/rejected 20` — последние 20 отклонённых постов с причиной от LLM (❌ модель сказала «не подходит», 🟡 подходит, но оценка ниже порога, ⚠️ ошибка LLM)
   - `/minscore 60`, `/pause`, `/resume`, `/stats`, `/watched`, `/unwatch`, `/model` (переключить LLM ↔ Jev)

## Как это работает

- Обрабатываются только **новые** сообщения из отслеживаемых чатов. Свои сообщения, личные диалоги и посты короче `App:MinTextLength` пропускаются без запроса к LLM.
- Если тот же текст уже встречался в другой группе (одно объявление часто постят в несколько мест), он помечается как дубликат и в LLM не уходит.
- LLM возвращает `match`, `score` (0–100), `reason`, а также `price`, `rooms` и `district`, если смогла их извлечь. Уведомление приходит, если `match = true` и `score ≥ /minscore`.
- Невалидный JSON: один повтор, после этого пост записывается как ошибка (видно в `/stats`). Сетевые ошибки и 429/5xx SDK повторяет сам.

## Тесты

```bash
dotnet test
```

## Предупреждение

Юзербот — это автоматизация вашего личного аккаунта. Приложение только читает сообщения, но не стоит вступать в сотни чатов за раз: Telegram может ограничить аккаунт.

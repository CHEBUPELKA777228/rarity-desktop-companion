# Контракт 01: Intent, Proposal и IntentReport

Статус: 0.3.2 (реализация типов в `crates/core`, ожидает ревью).
Основание: [ADR-0003](../adr/ADR-0003.md), [ADR-0004](../adr/ADR-0004.md), [ADR-0005](../adr/ADR-0005.md), [ADR-0006](../adr/ADR-0006.md), [00-common.md](./00-common.md).

## 1. Общие правила конверта и версий схем
- Все сообщения на проводе передаются в полном конверте `{ type, schema_version, meta, payload }`.
- В 0.3.2 типы `Envelope` и `Message` в коде не создаются (запланировано на 0.3.3); здесь приводятся примеры полного конверта, а тесты проверяют разбор частей (`meta` как `EnvelopeMeta`, `schema_version` как `SchemaVersion`, `payload` как соответствующий тип).
- Константы версий схем: `INTENT_SCHEMA = 1`, `INTENT_REPORT_SCHEMA = 1`, `PROPOSAL_SCHEMA = 1`. Значения `0`, отрицательные и дробные отклоняются при разборе.

## 2. Intent

### Пример сообщения `intent`
```json
{
  "type": "intent",
  "schema_version": 1,
  "meta": { "at_ms": 1764285000000, "source": "behavior", "correlation_id": null },
  "payload": {
    "id": "7c1e2f4a-3b5d-4e6f-8a9b-0c1d2e3f4a5b",
    "epoch": 3,
    "seq": 17,
    "channel": "expression",
    "kind": "state",
    "priority": "user_direct",
    "ttl_ms": 1500,
    "interruptible": true,
    "group_id": null,
    "request_id": null,
    "payload": { "type": "set_expression", "expression": "neutral" }
  }
}
```

### Каналы (`Channel`)
- Известные каналы (`KnownChannel`): `body`, `expression`.
- Зарезервированные имена каналов: `gaze`, `speech`, `overlay`. До появления поддержки они попадают в `Channel::Other(String)`, а рендерер отвечает `Rejected(Unsupported)`.

### Виды (`IntentKind`)
- `state` — устойчивое состояние (может быть перевыдано после snapshot).
- `action` — однократное действие с завершением.

### Приоритеты (`Priority`)
- Порядок авторитета (от высшего к низшему):
  `system (4) > user_direct (3) > user_requested (2) > reactive (1) > autonomous (0)`.
- Неизвестное значение (`Priority::Other(String)`) возвращает `authority() == None`. Оно обязано трактоваться потребителями как более низкое, чем `autonomous`, и никогда не получает повышенных полномочий.

### Полезная нагрузка (`IntentPayload`)
- `set_body { body: string }`
- `set_expression { expression: string }`
- Неизвестный `type` сохраняется в `Unknown { type, raw }`, где `raw` — весь исходный JSON-объект (включая `type`). При сериализации `raw` воспроизводится без изменений и без дублирования полей; `type` и `raw["type"]` не могут расходиться.
- Имена `body` и `expression` остаются строками до `0.3.4`.

### Контекстные правила для `Intent` (проверяются потребителями)
- `seq` строго возрастает внутри пары `(epoch, channel)`, пропуски допустимы. При новой `Epoch` `seq` сбрасывается.
- `epoch` меньше текущей → `Rejected(stale_epoch)`. `epoch` больше известной → `Rejected(invalid)`. `seq` не больше последнего принятого → `Rejected(stale_seq)`.
- Соответствие канала и `payload`: `set_body` допустим только в `body`, `set_expression` — только в `expression`; иначе `Rejected(invalid)`.
- Неизвестный канал или `payload.type` → `Rejected(unsupported)` с `intent_type = payload.type`.
- `ttl_ms = 0` на полученном `Intent` даёт `Rejected(expired)`, а не ошибку разбора.
- Новый `Intent` при создании обязан иметь положительный TTL (`ttl_ms > 0`); истёкшие `Intent` не отправляются и не исполняются. Бесконечная задержка и повторная доставка не сбрасывают TTL.
- **Арбитраж и `interruptible` (механическое правило, D7):**
  - проверка `interruptible` относится только к тому же каналу;
  - Renderer не сравнивает приоритеты, не выбирает между конкурирующими `Intent` и не вводит неописанных очередей; единственный арбитр приоритетов — Behavior;
  - если текущий `Intent` в канале имеет `interruptible: false`, новый `Intent` получает `Rejected(blocked)`;
  - если текущий `Intent` в канале имеет `interruptible: true`, он получает `Interrupted { by }`, после чего исполняется новый.

## 3. Proposal

### Пример сообщения `proposal`
```json
{
  "type": "proposal",
  "schema_version": 1,
  "meta": { "at_ms": 1764285000000, "source": "ai", "correlation_id": "5d027f18-1111-4222-8333-444444444444" },
  "payload": {
    "id": "11111111-2222-4333-8444-555555555555",
    "request_id": "5d027f18-1111-4222-8333-444444444444",
    "ttl_ms": 2000,
    "actions": [
      {
        "channel": "expression",
        "payload": { "type": "set_expression", "expression": "happy" }
      }
    ]
  }
}
```

### Правила `Proposal`
- Все поля `Proposal` (`id`, `request_id`, `ttl_ms`, `actions`) обязательны.
- `actions` не может быть пустым (пустой массив — ошибка разбора). Верхнего предела на длину `actions` и на TTL нет.
- В `Proposal` нет `IntentId`, `Epoch`, `Seq`, `kind`, `priority`, `interruptible`, `group_id` — их назначает только Behavior.
- Поведение при истечении TTL (контекстное правило):
  - отправитель с остатком `<= 0` не отправляет `Proposal`;
  - получатель (Behavior) считает остаток от момента получения по монотонным часам;
  - `ttl_ms = 0` при получении означает «истёк», а не ошибку разбора;
  - истёкшее предложение отбрасывается: не порождает `Intent`, не считается ошибкой и пишется в лог на уровне `debug` или `info`;
  - отчёта ИИ нет (`ProposalVerdict` отложен);
  - `Intent`, порождённый из `Proposal`, получает свой TTL и не должен жить дольше остатка `Proposal`.

## 4. IntentReport

### Пример сообщения `intent_report`
```json
{
  "type": "intent_report",
  "schema_version": 1,
  "meta": { "at_ms": 1764285000120, "source": "renderer", "correlation_id": null },
  "payload": {
    "intent_id": "7c1e2f4a-3b5d-4e6f-8a9b-0c1d2e3f4a5b",
    "epoch": 3,
    "state": {
      "type": "rejected",
      "reason": "unsupported",
      "intent_type": "set_gaze",
      "detail": null
    }
  }
}
```

### Состояния и контекстные правила отчётов
- **Нетерминальные состояния:** `accepted`, `started`, `degraded`.
- **Терминальные состояния:** `completed`, `interrupted`, `cancelled`, `rejected`.
- Терминальное состояние ровно одно и последнее; отчёты после него игнорируются.
- `accepted` и `started` встречаются не более одного раза; `accepted` идёт раньше `started`, если оба присутствуют. Их обязательность не требуется (отчёт может потеряться, а быстрое действие — завершиться без `started`).
- `degraded` может приходить до или во время исполнения, в том числе первым отчётом и повторно с другой причиной (позиция не фиксируется).
- `rejected` допустим только до `started`. После начала исполнения прекращение — это `interrupted` или `cancelled`.
- Отчёты с чужой или устаревшей `epoch` игнорируются.
- Кто и как инициирует `cancelled`, в `0.3.2` не определено (запрос на отмену появится не раньше `0.3.3`).
- При `Rejected(Unsupported)` поле `intent_type` содержит исходный `payload.type`.
- `detail` — только для диагностики, `AppError` не встраивается.
- Источник отчёта задаёт `meta.source` конверта (например, локальный отчёт ядра `Rejected(Expired)` помечается `source: core`).

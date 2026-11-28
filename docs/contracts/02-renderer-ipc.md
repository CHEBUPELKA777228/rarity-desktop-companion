# Контракт 02: Rust ↔ Renderer IPC (phase 0.6)

Реализация: `src-tauri/src/bridge.rs`, `src/renderer/ipc/rendererIpc.ts`.

## Транспорт

- Rust → WebView: событие Tauri `renderer:intent` с существующим сериализуемым `Intent`.
- WebView → Rust: команды Tauri `renderer_hello`, `renderer_ready`, `renderer_heartbeat`, `submit_intent_report`.
- Команды используют request/response. Курсор, gaze и кадры анимации остаются внутри renderer.
- `Intent` и `IntentReport` не оборачиваются в новые копии доменных структур.

В старых документах 0.3.3 заявлены `Envelope`, `Message` и `RendererUpdate`, однако в коде этих типов не было. Для phase 0.6 используются реализованные `Intent` и `IntentReport` напрямую, а `RendererUpdate` пока не передаётся.

## Handshake и восстановление

1. Renderer устанавливает подписку на событие и вызывает `renderer_hello` с `ProtocolVersion` и фактическими capabilities.
2. Host проверяет major-версию и обязательные возможности `idle`, `neutral`, hit-test `regions`/`alpha`; несовместимость возвращается как `AppError(incompatible_protocol)` без повторов.
3. Host создаёт следующую `Epoch` и возвращает snapshot с последними завершёнными State-intents, у которых ещё не истёк TTL. Snapshot State-intents получают новый UUID и новые `epoch`/`seq`; Action-intents в snapshot не попадают.
4. Renderer применяет snapshot и вызывает `renderer_ready`. До этого момента host отклоняет обычные Intent.
5. Каждые 3 секунды renderer подтверждает сессию. Если heartbeat пропал на 10 секунд, host считает renderer недоступным. Renderer выполняет handshake с ограниченным backoff (5 попыток, 250 мс с удвоением, максимум 4 секунды).

## Intent и отчёты

Host API: `rarity_lib::dispatch_intent`, `current_renderer_epoch` и `next_intent_seq`. Host создаёт `Intent` с уже заполненными доменными полями и вызывает async `dispatch_intent`; функция возвращает полученный terminal `IntentReport` либо `AppError` при timeout/недоступности.

- Host проверяет Ready, epoch, TTL и возрастающий seq для известных каналов.
- Renderer повторно проверяет TTL по `performance.now`, epoch, channel/payload и реальные имена клипов/выражений.
- Поддерживаются `state + body + set_body` и `state + expression + set_expression`.
- Одноразовые Action-intents доходят до renderer и возвращаются как `Rejected(Unsupported)`: runtime исполняет циклические клипы и не имеет конечного завершения Action.
- Для применённого намерения renderer отправляет `Accepted`, `Started`, затем `Completed` после применения и кадра отрисовки. Отклонение получает `Rejected` с причиной и подробностью.
- Host принимает только отчёты текущей epoch с известным pending Intent; `Completed` до `Started` отклоняется.
- Если terminal report не пришёл за 15 секунд, async host call возвращает `AppError(timeout)`.

Неизвестные channel/payload сохраняются контрактом и отклоняются безопасно. Отчёты старой epoch игнорируются с ошибкой `cancelled`.

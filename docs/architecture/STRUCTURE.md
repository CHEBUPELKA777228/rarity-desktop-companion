# Структура проекта Rarity

> [!NOTE]
> **Статус документа:** Реконструкция (восстановлен на этапе 0.3.1 по `Cargo.toml`, `00-common.md` и результатам инвентаризации репозитория). Не является оригинальным историческим текстом.
> **Уровень уверенности:** Высокий для существующей структуры и `crates/core`; `TBD` для ещё не созданных крейтов.

## Дерево репозитория

```text
rarity/
├─ .cargo/
│  └─ config.toml               настройки окружения Cargo (TS_RS_EXPORT_DIR, TS_RS_LARGE_INT)
├─ Cargo.toml                   корневой workspace (members: src-tauri, crates/*)
├─ crates/
│  ├─ core/                     rarity-core: общие типы данных, ошибки, версия (0.3.1+)
│  │  ├─ src/
│  │  └─ tests/
│  └─ desktop/                  [план / TBD] платформенный слой Windows; win32_ffi.rs (#![allow(unsafe_code)])
├─ docs/
│  ├─ adr/                      Architecture Decision Records (ADR-0001 — ADR-0007)
│  ├─ architecture/             архитектурные документы (STRUCTURE.md)
│  └─ contracts/                контракты: общие (0.3), подсистемы (0.9)
├─ src/                         фронтенд / рендерер (React + TypeScript + Vite)
│  └─ shared/
│     └─ generated/             автогенерируемые TS-типы из crates/core (ts-rs)
└─ src-tauri/                   оболочка Tauri (точка входа десктоп-приложения)
```

## Планируемые подсистемы (упомянуты в контрактах и `KnownSource`)
- `behavior` — модуль поведения (использует внедряемые порты ID и `Clock`). *(Точное расположение крейта: TBD)*
- `ai`, `voice`, `memory`, `tools` — доменные модули. *(Точное расположение и границы: TBD)*

## Правила зависимостей
- `crates/core` не зависит от `tauri` и не содержит бизнес-логики (`ADR-0002`).
- `unsafe_code` запрещён на уровне workspace; локально разрешается только в `crates/desktop/src/win32_ffi.rs`.

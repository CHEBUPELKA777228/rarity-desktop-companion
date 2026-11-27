//! Общие поля конверта сообщений (ADR-0003, контракт 00, раздел 6).

use serde::{Deserialize, Serialize};
use ts_rs::TS;

use crate::ids::CorrelationId;
use crate::time::UnixMs;

/// Известные источники сообщений.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(rename_all = "snake_case")]
#[ts(export)]
pub enum KnownSource {
    /// Ядро.
    Core,
    /// Модуль поведения.
    Behavior,
    /// Рендерер (WebView).
    Renderer,
    /// Оболочка Tauri.
    Shell,
    /// Модуль рабочего стола.
    Desktop,
    /// Модуль ИИ.
    Ai,
    /// Голосовой модуль.
    Voice,
    /// Модуль памяти.
    Memory,
    /// Модуль инструментов.
    Tools,
}

/// Источник сообщения. Неизвестный источник сохраняется строкой.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(untagged)]
#[ts(export)]
pub enum Source {
    /// Источник, известный этой версии протокола.
    Known(KnownSource),
    /// Источник из более новой версии: исходная строка.
    Other(String),
}

/// Общие поля конверта. Включается в сообщения явным полем `meta`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct EnvelopeMeta {
    /// Время создания, unix-миллисекунды. Только для логов.
    pub at_ms: UnixMs,
    /// Откуда пришло сообщение.
    pub source: Source,
    /// Связь с исходным запросом, если есть.
    #[serde(default)]
    pub correlation_id: Option<CorrelationId>,
}

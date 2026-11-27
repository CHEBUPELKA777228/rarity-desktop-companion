//! Единая форма ошибки на границе вызовов (ADR-0003, контракт 00, раздел 5).

use serde::{Deserialize, Serialize};
use ts_rs::TS;

use crate::ids::CorrelationId;

/// Известные коды ошибок протокола версии 1.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(rename_all = "snake_case")]
#[ts(export)]
pub enum KnownErrorCode {
    /// Некорректные аргументы запроса.
    InvalidArgument,
    /// Объект не найден.
    NotFound,
    /// Сервис или рендерер сейчас недоступен.
    Unavailable,
    /// Истёк таймаут.
    Timeout,
    /// Операция отменена.
    Cancelled,
    /// Действие не разрешено.
    PermissionDenied,
    /// Несовместимая версия протокола или нет обязательной capability.
    IncompatibleProtocol,
    /// Внутренняя ошибка.
    Internal,
}

impl KnownErrorCode {
    /// Имеет ли смысл повторять операцию по умолчанию.
    pub const fn default_retryable(self) -> bool {
        matches!(self, Self::Unavailable | Self::Timeout)
    }
}

/// Код ошибки. Неизвестный код сохраняется строкой и не теряется при повторной
/// сериализации.
///
/// Сравнивайте значения, полученные из JSON: строка с известным кодом при
/// разборе всегда превращается в `Known`.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(untagged)]
#[ts(export)]
pub enum ErrorCode {
    /// Код, известный этой версии протокола.
    Known(KnownErrorCode),
    /// Код из более новой версии: исходная строка.
    Other(String),
}

impl From<KnownErrorCode> for ErrorCode {
    fn from(code: KnownErrorCode) -> Self {
        Self::Known(code)
    }
}

/// Ошибка на границе любого вызова.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, TS, thiserror::Error)]
#[error("{code:?}: {message}")]
#[ts(export)]
pub struct AppError {
    /// Код ошибки.
    pub code: ErrorCode,
    /// Описание для логов и диагностики, не для показа пользователю.
    pub message: String,
    /// Можно ли повторить операцию.
    pub retryable: bool,
    /// Связь с исходным запросом, если есть.
    #[serde(default)]
    pub correlation_id: Option<CorrelationId>,
}

impl AppError {
    /// Создаёт ошибку с известным кодом. `retryable` берётся по умолчанию из кода.
    pub fn new(code: KnownErrorCode, message: impl Into<String>) -> Self {
        Self {
            code: ErrorCode::Known(code),
            message: message.into(),
            retryable: code.default_retryable(),
            correlation_id: None,
        }
    }

    /// Привязывает ошибку к запросу.
    #[must_use]
    pub fn with_correlation(mut self, id: CorrelationId) -> Self {
        self.correlation_id = Some(id);
        self
    }

    /// Переопределяет признак повторяемости.
    #[must_use]
    pub fn with_retryable(mut self, retryable: bool) -> Self {
        self.retryable = retryable;
        self
    }
}

//! Версии схем отдельных типов сообщений (ADR-0003, контракт 00, раздел 6).

use std::num::NonZeroU32;

use serde::{Deserialize, Serialize};
use ts_rs::TS;

/// Версия схемы конкретного типа сообщения в полном конверте.
///
/// Положительное целое число (`>= 1`). Отличается от [`crate::version::ProtocolVersion`],
/// который задаёт общую совместимость протокола при handshake.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize, TS)]
#[serde(transparent)]
#[ts(export, type = "number")]
pub struct SchemaVersion(NonZeroU32);

impl SchemaVersion {
    /// Создаёт версию схемы из ненулевого `u32`.
    pub const fn new(value: NonZeroU32) -> Self {
        Self(value)
    }

    /// Создаёт версию схемы из `u32`, возвращая `None` при `0`.
    pub const fn try_new(value: u32) -> Option<Self> {
        match NonZeroU32::new(value) {
            Some(v) => Some(Self(v)),
            None => None,
        }
    }

    /// Возвращает числовое значение версии схемы.
    pub const fn get(self) -> u32 {
        self.0.get()
    }
}

/// Текущая версия схемы для сообщений `intent`.
pub const INTENT_SCHEMA: SchemaVersion = SchemaVersion(NonZeroU32::MIN);

/// Текущая версия схемы для сообщений `intent_report`.
pub const INTENT_REPORT_SCHEMA: SchemaVersion = SchemaVersion(NonZeroU32::MIN);

/// Текущая версия схемы для сообщений `proposal`.
pub const PROPOSAL_SCHEMA: SchemaVersion = SchemaVersion(NonZeroU32::MIN);

//! Версия протокола ядро–рендерер (контракт 00, раздел 7).

use serde::{Deserialize, Serialize};
use ts_rs::TS;

/// Версия протокола.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct ProtocolVersion {
    /// Несовместимые изменения.
    pub major: u16,
    /// Совместимые добавления.
    pub minor: u16,
}

impl ProtocolVersion {
    /// Совместимы ли стороны: major должен совпасть, minor может отличаться.
    pub const fn is_compatible_with(self, other: ProtocolVersion) -> bool {
        self.major == other.major
    }
}

/// Версия протокола, которую реализует эта сборка.
pub const PROTOCOL_VERSION: ProtocolVersion = ProtocolVersion { major: 1, minor: 0 };

//! Время в сообщениях (контракт 00, раздел 3).

use serde::{Deserialize, Deserializer, Serialize, Serializer};
use ts_rs::TS;

/// Unix-время в миллисекундах. Только для логов и диагностики, в расчёте
/// жизни сообщений не участвует.
///
/// Значение ограничено диапазоном `[MIN_SAFE_JS, MAX_SAFE_JS]`, который точно
/// представим в JavaScript `number` (`Number.MIN_SAFE_INTEGER..=Number.MAX_SAFE_INTEGER`),
/// чтобы избежать молчаливой потери точности при передаче в TypeScript.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, TS)]
#[ts(export, type = "number")]
pub struct UnixMs(i64);

impl UnixMs {
    /// Минимальное целое число, точно представимое в JavaScript `number` (`-(2^53 - 1)`).
    pub const MIN_SAFE_JS: i64 = -9_007_199_254_740_991;
    /// Максимальное целое число, точно представимое в JavaScript `number` (`2^53 - 1`).
    pub const MAX_SAFE_JS: i64 = 9_007_199_254_740_991;

    /// Проверяет, попадает ли значение в безопасный целочисленный диапазон JS `number`.
    pub const fn is_safe_js(value: i64) -> bool {
        value >= Self::MIN_SAFE_JS && value <= Self::MAX_SAFE_JS
    }

    /// Создаёт `UnixMs`, если значение безопасно представимо в JavaScript `number`.
    pub const fn try_new(value: i64) -> Option<Self> {
        if Self::is_safe_js(value) {
            Some(Self(value))
        } else {
            None
        }
    }

    /// Возвращает внутреннее значение в миллисекундах.
    pub const fn get(self) -> i64 {
        self.0
    }
}

impl Serialize for UnixMs {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        if !Self::is_safe_js(self.0) {
            return Err(serde::ser::Error::custom(
                "UnixMs is outside JavaScript safe integer range",
            ));
        }
        serializer.serialize_i64(self.0)
    }
}

impl<'de> Deserialize<'de> for UnixMs {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let value = i64::deserialize(deserializer)?;
        Self::try_new(value).ok_or_else(|| {
            serde::de::Error::custom("UnixMs is outside JavaScript safe integer range")
        })
    }
}

num_type! {
    /// Остаток времени жизни сообщения в миллисекундах на момент отправки.
    ///
    /// Отсчёт идёт от создания сообщения и включает время в очередях.
    /// Исходное значение по сети не передаётся. Повторная доставка TTL не сбрасывает.
    TtlMs, u32
}

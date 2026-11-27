//! Отчёты об исполнении намерений (`IntentReport`) (ADR-0004, контракт 01).

use serde::{Deserialize, Deserializer, Serialize, Serializer};
use serde_json::Value;
use ts_rs::TS;

use crate::ids::{Epoch, IntentId};

/// Известные причины отклонения намерения (`Rejected`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(rename_all = "snake_case")]
#[ts(export)]
pub enum KnownRejectReason {
    /// Истёк TTL.
    Expired,
    /// Неподдерживаемый канал или `payload.type`.
    Unsupported,
    /// Устаревшая `epoch`.
    StaleEpoch,
    /// Устаревший `seq`.
    StaleSeq,
    /// Некорректное сочетание полей (например, несовпадение канала и payload или future epoch).
    Invalid,
    /// В канале уже исполняется непрерываемое намерение (`interruptible: false`).
    Blocked,
}

/// Причина отклонения намерения. Неизвестная причина сохраняется строкой.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(untagged)]
#[ts(export)]
pub enum RejectReason {
    /// Известная причина.
    Known(KnownRejectReason),
    /// Причина из более новой версии протокола: исходная строка.
    Other(String),
}

/// Известные причины деградации исполнения (`Degraded`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(rename_all = "snake_case")]
#[ts(export)]
pub enum KnownDegradeReason {
    /// Отсутствует необязательная capability.
    MissingCapability,
    /// Использован запасной вариант исполнения.
    FallbackUsed,
}

/// Причина деградации. Неизвестная причина сохраняется строкой.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(untagged)]
#[ts(export)]
pub enum DegradeReason {
    /// Известная причина.
    Known(KnownDegradeReason),
    /// Причина из более новой версии протокола: исходная строка.
    Other(String),
}

/// Отчёт о ходе или результате исполнения одного намерения (`Intent`).
///
/// Источник отчёта задаётся полем `meta.source` конверта (например, `core`
/// для локального `Rejected(Expired)` или `renderer` для отчётов рендерера).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct IntentReport {
    /// Идентификатор намерения, к которому относится отчёт.
    pub intent_id: IntentId,
    /// Сессия рендерера, в которой сформирован отчёт.
    pub epoch: Epoch,
    /// Состояние исполнения намерения.
    pub state: IntentState,
}

#[derive(TS)]
#[ts(tag = "type", rename_all = "snake_case")]
#[allow(dead_code)]
enum KnownIntentStateTs {
    Accepted,
    Started,
    Completed,
    Interrupted {
        by: Option<IntentId>,
    },
    Cancelled,
    Rejected {
        reason: RejectReason,
        intent_type: Option<String>,
        detail: Option<String>,
    },
    Degraded {
        reason: DegradeReason,
        detail: Option<String>,
    },
}

#[derive(TS)]
#[ts(type = "({ type: string } & Record<string, unknown>)")]
#[allow(dead_code)]
struct UnknownIntentStateTs;

#[derive(TS)]
#[ts(untagged)]
#[allow(dead_code)]
enum IntentStateTs {
    Known(KnownIntentStateTs),
    Unknown(UnknownIntentStateTs),
}

/// Состояние исполнения намерения.
///
/// Неизвестный `type` сохраняется в [`IntentState::Unknown`] вместе с полным
/// исходным JSON-объектом `raw` (включая поле `type`), чтобы при повторной
/// сериализации воспроизвести исходный объект без потерь и дублирования.
#[derive(Debug, Clone, PartialEq, TS)]
#[ts(export, as = "IntentStateTs")]
pub enum IntentState {
    /// Намерение принято к исполнению.
    Accepted,
    /// Исполнение началось.
    Started,
    /// Исполнение завершено.
    Completed,
    /// Исполнение прервано другим намерением.
    Interrupted {
        /// Идентификатор прервавшего намерения, если известен.
        by: Option<IntentId>,
    },
    /// Исполнение отменено.
    Cancelled,
    /// Намерение отклонено до начала исполнения.
    Rejected {
        /// Причина отклонения.
        reason: RejectReason,
        /// Исходный `payload.type` при `Unsupported`, если применимо.
        intent_type: Option<String>,
        /// Диагностическая подробность, не для показа пользователю.
        detail: Option<String>,
    },
    /// Исполнение прошло в упрощённом виде.
    Degraded {
        /// Причина деградации.
        reason: DegradeReason,
        /// Диагностическая подробность, не для показа пользователю.
        detail: Option<String>,
    },
    /// Неизвестное состояние из более новой версии протокола.
    Unknown {
        /// Значение поля `type` из исходного объекта (должно совпадать с `raw["type"]`).
        r#type: String,
        /// Полный исходный JSON-объект, включая поле `type`.
        raw: Value,
    },
}

#[derive(Deserialize)]
struct InterruptedFields {
    #[serde(default)]
    by: Option<IntentId>,
}

#[derive(Deserialize)]
struct RejectedFields {
    reason: RejectReason,
    #[serde(default)]
    intent_type: Option<String>,
    #[serde(default)]
    detail: Option<String>,
}

#[derive(Deserialize)]
struct DegradedFields {
    reason: DegradeReason,
    #[serde(default)]
    detail: Option<String>,
}

impl Serialize for IntentState {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        #[derive(Serialize)]
        #[serde(tag = "type", rename_all = "snake_case")]
        enum KnownStateRef<'a> {
            Accepted,
            Started,
            Completed,
            Interrupted {
                by: Option<IntentId>,
            },
            Cancelled,
            Rejected {
                reason: &'a RejectReason,
                intent_type: Option<&'a str>,
                detail: Option<&'a str>,
            },
            Degraded {
                reason: &'a DegradeReason,
                detail: Option<&'a str>,
            },
        }

        match self {
            Self::Accepted => KnownStateRef::Accepted.serialize(serializer),
            Self::Started => KnownStateRef::Started.serialize(serializer),
            Self::Completed => KnownStateRef::Completed.serialize(serializer),
            Self::Interrupted { by } => {
                KnownStateRef::Interrupted { by: *by }.serialize(serializer)
            }
            Self::Cancelled => KnownStateRef::Cancelled.serialize(serializer),
            Self::Rejected {
                reason,
                intent_type,
                detail,
            } => KnownStateRef::Rejected {
                reason,
                intent_type: intent_type.as_deref(),
                detail: detail.as_deref(),
            }
            .serialize(serializer),
            Self::Degraded { reason, detail } => KnownStateRef::Degraded {
                reason,
                detail: detail.as_deref(),
            }
            .serialize(serializer),
            Self::Unknown { r#type, raw } => {
                let raw_type = raw
                    .as_object()
                    .and_then(|m| m.get("type"))
                    .and_then(Value::as_str);
                if raw_type != Some(r#type.as_str()) {
                    return Err(serde::ser::Error::custom(
                        "IntentState::Unknown requires raw to be an object whose 'type' matches `type`",
                    ));
                }
                raw.serialize(serializer)
            }
        }
    }
}

impl<'de> Deserialize<'de> for IntentState {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let value = Value::deserialize(deserializer)?;
        let obj = value
            .as_object()
            .ok_or_else(|| serde::de::Error::custom("IntentState must be a JSON object"))?;
        let type_str = obj
            .get("type")
            .and_then(Value::as_str)
            .ok_or_else(|| serde::de::Error::custom("IntentState requires string 'type' field"))?
            .to_owned();

        match type_str.as_str() {
            "accepted" => Ok(Self::Accepted),
            "started" => Ok(Self::Started),
            "completed" => Ok(Self::Completed),
            "interrupted" => {
                let fields: InterruptedFields =
                    serde_json::from_value(value).map_err(serde::de::Error::custom)?;
                Ok(Self::Interrupted { by: fields.by })
            }
            "cancelled" => Ok(Self::Cancelled),
            "rejected" => {
                let fields: RejectedFields =
                    serde_json::from_value(value).map_err(serde::de::Error::custom)?;
                Ok(Self::Rejected {
                    reason: fields.reason,
                    intent_type: fields.intent_type,
                    detail: fields.detail,
                })
            }
            "degraded" => {
                let fields: DegradedFields =
                    serde_json::from_value(value).map_err(serde::de::Error::custom)?;
                Ok(Self::Degraded {
                    reason: fields.reason,
                    detail: fields.detail,
                })
            }
            _ => Ok(Self::Unknown {
                r#type: type_str,
                raw: value,
            }),
        }
    }
}

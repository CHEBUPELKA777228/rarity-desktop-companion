//! Намерения (`Intent`), каналы, приоритеты и полезная нагрузка (ADR-0004, контракт 01).

use serde::{Deserialize, Deserializer, Serialize, Serializer};
use serde_json::Value;
use ts_rs::TS;

use crate::ids::{Epoch, GroupId, IntentId, RequestId, Seq};
use crate::time::TtlMs;

/// Известные каналы исполнения намерений.
///
/// Имена `gaze`, `speech` и `overlay` зарезервированы в документации и до
/// поддержки попадают в [`Channel::Other`].
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(rename_all = "snake_case")]
#[ts(export)]
pub enum KnownChannel {
    /// Поза и движение тела персонажа.
    Body,
    /// Выражение лица / эмоции персонажа.
    Expression,
}

/// Канал намерения. Неизвестный канал сохраняется строкой.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(untagged)]
#[ts(export)]
pub enum Channel {
    /// Канал, известный этой версии контракта.
    Known(KnownChannel),
    /// Зарезервированный или будущий канал: исходная строка.
    Other(String),
}

/// Характер намерения.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(rename_all = "snake_case")]
#[ts(export)]
pub enum IntentKind {
    /// Устойчивое состояние (может быть перевыдано после snapshot).
    State,
    /// Однократное действие с завершением.
    Action,
}

/// Известные уровни приоритета намерений, перечислены от высшего авторитета к низшему.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(rename_all = "snake_case")]
#[ts(export)]
pub enum KnownPriority {
    /// Системный приоритет (высший авторитет).
    System,
    /// Прямое действие пользователя.
    UserDirect,
    /// Запрос пользователя (например, через чат/команду).
    UserRequested,
    /// Реакция на событие среды.
    Reactive,
    /// Автономная инициатива персонажа (низший известный авторитет).
    Autonomous,
}

impl KnownPriority {
    /// Числовой уровень авторитета: `System = 4` … `Autonomous = 0`.
    pub const fn authority(self) -> u8 {
        match self {
            Self::System => 4,
            Self::UserDirect => 3,
            Self::UserRequested => 2,
            Self::Reactive => 1,
            Self::Autonomous => 0,
        }
    }
}

/// Приоритет намерения. Неизвестное значение сохраняется строкой.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[serde(untagged)]
#[ts(export)]
pub enum Priority {
    /// Приоритет, известный этой версии контракта.
    Known(KnownPriority),
    /// Неизвестное значение из более новой версии: исходная строка.
    Other(String),
}

impl Priority {
    /// Возвращает уровень авторитета для известного приоритета и `None` для `Other`.
    ///
    /// Значение `None` обязано трактоваться потребителями как более низкое,
    /// чем `Autonomous` (`0`): повышенных полномочий неизвестное значение не получает.
    pub const fn authority(&self) -> Option<u8> {
        match self {
            Self::Known(known) => Some(known.authority()),
            Self::Other(_) => None,
        }
    }
}

/// Намерение, направляемое из Behavior в рендерер (ADR-0004, контракт 01).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct Intent {
    /// Уникальный идентификатор намерения.
    pub id: IntentId,
    /// Номер сессии рендерера.
    pub epoch: Epoch,
    /// Монотонный номер намерения внутри пары `(epoch, channel)`.
    pub seq: Seq,
    /// Целевой канал.
    pub channel: Channel,
    /// Вид намерения (`state` или `action`).
    pub kind: IntentKind,
    /// Приоритет намерения.
    pub priority: Priority,
    /// Остаток времени жизни в миллисекундах на момент отправки.
    pub ttl_ms: TtlMs,
    /// Можно ли прервать текущее намерение в этом же канале новым намерением.
    pub interruptible: bool,
    /// Группа связанных намерений разных каналов, если есть.
    #[serde(default)]
    pub group_id: Option<GroupId>,
    /// Исходный запрос пользователя или инициатива ИИ, если есть.
    #[serde(default)]
    pub request_id: Option<RequestId>,
    /// Полезная нагрузка намерения.
    pub payload: IntentPayload,
}

/// Полезная нагрузка намерения.
///
/// Неизвестный `type` сохраняется в [`IntentPayload::Unknown`] вместе с полным
/// исходным JSON-объектом `raw` (включая поле `type`), чтобы при повторной
/// сериализации воспроизвести исходный объект без потерь и дублирования.
#[derive(Debug, Clone, PartialEq, TS)]
#[ts(
    export,
    type = "{ type: \"set_body\"; body: string } | { type: \"set_expression\"; expression: string } | ({ type: string } & Record<string, unknown>)"
)]
pub enum IntentPayload {
    /// Установить позу/состояние тела (имя остаётся строкой до 0.3.4).
    SetBody {
        /// Имя состояния тела.
        body: String,
    },
    /// Установить выражение лица (имя остаётся строкой до 0.3.4).
    SetExpression {
        /// Имя выражения.
        expression: String,
    },
    /// Неизвестный вариант из более новой версии протокола.
    Unknown {
        /// Значение поля `type` из исходного объекта (должно совпадать с `raw["type"]`).
        r#type: String,
        /// Полный исходный JSON-объект, включая поле `type`.
        raw: Value,
    },
}

#[derive(Deserialize)]
struct SetBodyFields {
    body: String,
}

#[derive(Deserialize)]
struct SetExpressionFields {
    expression: String,
}

impl Serialize for IntentPayload {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        #[derive(Serialize)]
        #[serde(tag = "type", rename_all = "snake_case")]
        enum KnownPayloadRef<'a> {
            SetBody { body: &'a str },
            SetExpression { expression: &'a str },
        }

        match self {
            Self::SetBody { body } => KnownPayloadRef::SetBody { body }.serialize(serializer),
            Self::SetExpression { expression } => {
                KnownPayloadRef::SetExpression { expression }.serialize(serializer)
            }
            Self::Unknown { r#type, raw } => {
                let raw_type = raw
                    .as_object()
                    .and_then(|m| m.get("type"))
                    .and_then(Value::as_str);
                if raw_type != Some(r#type.as_str()) {
                    return Err(serde::ser::Error::custom(
                        "IntentPayload::Unknown requires raw to be an object whose 'type' matches `type`",
                    ));
                }
                raw.serialize(serializer)
            }
        }
    }
}

impl<'de> Deserialize<'de> for IntentPayload {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let value = Value::deserialize(deserializer)?;
        let obj = value
            .as_object()
            .ok_or_else(|| serde::de::Error::custom("IntentPayload must be a JSON object"))?;
        let type_str = obj
            .get("type")
            .and_then(Value::as_str)
            .ok_or_else(|| serde::de::Error::custom("IntentPayload requires string 'type' field"))?
            .to_owned();

        match type_str.as_str() {
            "set_body" => {
                let fields: SetBodyFields =
                    serde_json::from_value(value).map_err(serde::de::Error::custom)?;
                Ok(Self::SetBody { body: fields.body })
            }
            "set_expression" => {
                let fields: SetExpressionFields =
                    serde_json::from_value(value).map_err(serde::de::Error::custom)?;
                Ok(Self::SetExpression {
                    expression: fields.expression,
                })
            }
            _ => Ok(Self::Unknown {
                r#type: type_str,
                raw: value,
            }),
        }
    }
}

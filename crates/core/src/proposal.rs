//! Предложения ИИ (`Proposal`) для модуля поведения (ADR-0004, контракт 01).

use serde::{Deserialize, Deserializer, Serialize};
use ts_rs::TS;

use crate::ids::{ProposalId, RequestId};
use crate::intent::{Channel, IntentPayload};
use crate::time::TtlMs;

fn deserialize_non_empty_actions<'de, D: Deserializer<'de>>(
    deserializer: D,
) -> Result<Vec<ProposedAction>, D::Error> {
    let actions = Vec::<ProposedAction>::deserialize(deserializer)?;
    if actions.is_empty() {
        return Err(serde::de::Error::custom(
            "Proposal actions must not be empty",
        ));
    }
    Ok(actions)
}

/// Одно предлагаемое действие внутри [`Proposal`].
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct ProposedAction {
    /// Целевой канал.
    pub channel: Channel,
    /// Предлагаемая полезная нагрузка.
    pub payload: IntentPayload,
}

/// Предложение ИИ, поступающее в Behavior.
///
/// Не содержит `IntentId`, `Epoch`, `Seq`, `kind`, `priority`, `interruptible`
/// и `group_id` — их назначает только Behavior при превращении в `Intent`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct Proposal {
    /// Уникальный идентификатор предложения.
    pub id: ProposalId,
    /// Обязательная связь с запросом пользователя или инициативой ИИ.
    pub request_id: RequestId,
    /// Остаток времени жизни предложения в миллисекундах на момент отправки.
    pub ttl_ms: TtlMs,
    /// Непустой список предлагаемых действий.
    #[serde(deserialize_with = "deserialize_non_empty_actions")]
    pub actions: Vec<ProposedAction>,
}

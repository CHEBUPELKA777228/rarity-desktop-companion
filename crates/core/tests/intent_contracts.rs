//! Тесты контрактов Intent, Proposal, IntentReport и SchemaVersion (контракт 01).
#![allow(clippy::unwrap_used, clippy::expect_used)]

use rarity_core::envelope::{EnvelopeMeta, KnownSource, Source};
use rarity_core::ids::{Epoch, GroupId, IntentId, ProposalId, RequestId, Seq};
use rarity_core::intent::{
    Channel, Intent, IntentKind, IntentPayload, KnownChannel, KnownPriority, Priority,
};
use rarity_core::proposal::{Proposal, ProposedAction};
use rarity_core::report::{
    DegradeReason, IntentReport, IntentState, KnownDegradeReason, KnownRejectReason, RejectReason,
};
use rarity_core::schema::{SchemaVersion, INTENT_REPORT_SCHEMA, INTENT_SCHEMA, PROPOSAL_SCHEMA};
use rarity_core::time::{TtlMs, UnixMs};
use serde_json::{from_value, json, to_value};
use uuid::Uuid;

const UUID_1: &str = "7c1e2f4a-3b5d-4e6f-8a9b-0c1d2e3f4a5b";
const UUID_2: &str = "11111111-2222-4333-8444-555555555555";
const UUID_3: &str = "5d027f18-1111-4222-8333-444444444444";

fn uuid(s: &str) -> Uuid {
    Uuid::parse_str(s).unwrap()
}

// --- SchemaVersion ---

#[test]
fn schema_version_constants_and_validation() {
    assert_eq!(INTENT_SCHEMA.get(), 1);
    assert_eq!(INTENT_REPORT_SCHEMA.get(), 1);
    assert_eq!(PROPOSAL_SCHEMA.get(), 1);
    assert_eq!(to_value(INTENT_SCHEMA).unwrap(), json!(1));

    let v2: SchemaVersion = from_value(json!(2)).unwrap();
    assert_eq!(v2.get(), 2);

    assert!(SchemaVersion::try_new(0).is_none());
    assert!(from_value::<SchemaVersion>(json!(0)).is_err());
    assert!(from_value::<SchemaVersion>(json!(-1)).is_err());
    assert!(from_value::<SchemaVersion>(json!(1.5)).is_err());
}

// --- Priority & Channel ---

#[test]
fn priority_authority_order_and_other() {
    let sys = Priority::Known(KnownPriority::System);
    let ud = Priority::Known(KnownPriority::UserDirect);
    let ur = Priority::Known(KnownPriority::UserRequested);
    let rea = Priority::Known(KnownPriority::Reactive);
    let aut = Priority::Known(KnownPriority::Autonomous);
    let other = Priority::Other("custom_high".to_string());

    assert_eq!(sys.authority(), Some(4));
    assert_eq!(ud.authority(), Some(3));
    assert_eq!(ur.authority(), Some(2));
    assert_eq!(rea.authority(), Some(1));
    assert_eq!(aut.authority(), Some(0));
    assert_eq!(other.authority(), None);

    assert!(sys.authority() > ud.authority());
    assert!(ud.authority() > ur.authority());
    assert!(ur.authority() > rea.authority());
    assert!(rea.authority() > aut.authority());
}

#[test]
fn other_variants_preserve_original_strings() {
    let ch: Channel = from_value(json!("gaze")).unwrap();
    assert_eq!(ch, Channel::Other("gaze".to_string()));
    assert_eq!(to_value(&ch).unwrap(), json!("gaze"));

    let pr: Priority = from_value(json!("super_urgent")).unwrap();
    assert_eq!(pr, Priority::Other("super_urgent".to_string()));
    assert_eq!(to_value(&pr).unwrap(), json!("super_urgent"));

    let rr: RejectReason = from_value(json!("rate_limited")).unwrap();
    assert_eq!(rr, RejectReason::Other("rate_limited".to_string()));
    assert_eq!(to_value(&rr).unwrap(), json!("rate_limited"));

    let dr: DegradeReason = from_value(json!("cpu_throttled")).unwrap();
    assert_eq!(dr, DegradeReason::Other("cpu_throttled".to_string()));
    assert_eq!(to_value(&dr).unwrap(), json!("cpu_throttled"));
}

// --- Intent & IntentPayload ---

#[test]
fn intent_roundtrip_and_envelope_example() {
    let doc_example = json!({
        "type": "intent",
        "schema_version": 1,
        "meta": { "at_ms": 1_764_285_000_000_i64, "source": "behavior", "correlation_id": null },
        "payload": {
            "id": UUID_1,
            "epoch": 3,
            "seq": 17,
            "channel": "expression",
            "kind": "state",
            "priority": "user_direct",
            "ttl_ms": 1500,
            "interruptible": true,
            "group_id": null,
            "request_id": null,
            "payload": { "type": "set_expression", "expression": "neutral" }
        }
    });

    let schema: SchemaVersion = from_value(doc_example["schema_version"].clone()).unwrap();
    assert_eq!(schema, INTENT_SCHEMA);

    let meta: EnvelopeMeta = from_value(doc_example["meta"].clone()).unwrap();
    assert_eq!(meta.source, Source::Known(KnownSource::Behavior));
    assert_eq!(meta.at_ms, UnixMs::try_new(1_764_285_000_000).unwrap());

    let intent: Intent = from_value(doc_example["payload"].clone()).unwrap();
    assert_eq!(
        intent,
        Intent {
            id: IntentId::from_uuid(uuid(UUID_1)),
            epoch: Epoch::new(3),
            seq: Seq::new(17),
            channel: Channel::Known(KnownChannel::Expression),
            kind: IntentKind::State,
            priority: Priority::Known(KnownPriority::UserDirect),
            ttl_ms: TtlMs::new(1500),
            interruptible: true,
            group_id: None,
            request_id: None,
            payload: IntentPayload::SetExpression {
                expression: "neutral".to_string(),
            },
        }
    );
    assert_eq!(to_value(&intent).unwrap(), doc_example["payload"]);
}

#[test]
fn intent_accepts_missing_optional_ids_and_zero_ttl_and_unknown_fields() {
    let raw = json!({
        "id": UUID_1,
        "epoch": 1,
        "seq": 0,
        "channel": "body",
        "kind": "action",
        "priority": "reactive",
        "ttl_ms": 0,
        "interruptible": false,
        "future_field": "ignored",
        "payload": { "type": "set_body", "body": "wave", "extra": 123 }
    });
    let intent: Intent = from_value(raw).unwrap();
    assert_eq!(intent.ttl_ms, TtlMs::new(0));
    assert_eq!(intent.group_id, None);
    assert_eq!(intent.request_id, None);
    assert_eq!(
        intent.payload,
        IntentPayload::SetBody {
            body: "wave".to_string(),
        }
    );
}

#[test]
fn intent_with_group_and_request_id_roundtrip() {
    let raw = json!({
        "id": UUID_1,
        "epoch": 2,
        "seq": 5,
        "channel": "body",
        "kind": "action",
        "priority": "system",
        "ttl_ms": 500,
        "interruptible": false,
        "group_id": UUID_2,
        "request_id": UUID_3,
        "payload": { "type": "set_body", "body": "idle" }
    });
    let intent: Intent = from_value(raw.clone()).unwrap();
    assert_eq!(intent.group_id, Some(GroupId::from_uuid(uuid(UUID_2))));
    assert_eq!(intent.request_id, Some(RequestId::from_uuid(uuid(UUID_3))));
    assert_eq!(to_value(&intent).unwrap(), raw);
}

#[test]
fn intent_rejects_missing_required_fields() {
    let missing_channel = json!({
        "id": UUID_1,
        "epoch": 1,
        "seq": 1,
        "kind": "state",
        "priority": "autonomous",
        "ttl_ms": 100,
        "interruptible": true,
        "payload": { "type": "set_body", "body": "idle" }
    });
    assert!(from_value::<Intent>(missing_channel).is_err());
}

#[test]
fn intent_payload_unknown_preserves_exact_object_and_rejects_bad_types() {
    let unknown_json = json!({
        "type": "set_gaze",
        "target": { "x": 10, "y": 20 },
        "speed": 0.5
    });
    let payload: IntentPayload = from_value(unknown_json.clone()).unwrap();
    match &payload {
        IntentPayload::Unknown { r#type, raw } => {
            assert_eq!(r#type, "set_gaze");
            assert_eq!(raw, &unknown_json);
        }
        other => panic!("expected Unknown, got {other:?}"),
    }
    assert_eq!(to_value(&payload).unwrap(), unknown_json);

    // Ошибка: нет поля type или оно не строка
    assert!(from_value::<IntentPayload>(json!({ "body": "idle" })).is_err());
    assert!(from_value::<IntentPayload>(json!({ "type": 123 })).is_err());
    assert!(from_value::<IntentPayload>(json!("set_body")).is_err());

    // Ошибка: известный type с неверными полями
    assert!(from_value::<IntentPayload>(json!({ "type": "set_body" })).is_err());
    assert!(from_value::<IntentPayload>(json!({ "type": "set_body", "body": 42 })).is_err());
    assert!(from_value::<IntentPayload>(json!({ "type": "set_expression" })).is_err());

    // Ошибка при сериализации, если raw["type"] не совпадает с type
    let mismatched = IntentPayload::Unknown {
        r#type: "a".to_string(),
        raw: json!({ "type": "b" }),
    };
    assert!(to_value(&mismatched).is_err());
}

// --- Proposal ---

#[test]
fn proposal_roundtrip_and_envelope_example() {
    let doc_example = json!({
        "type": "proposal",
        "schema_version": 1,
        "meta": { "at_ms": 1_764_285_000_000_i64, "source": "ai", "correlation_id": UUID_3 },
        "payload": {
            "id": UUID_2,
            "request_id": UUID_3,
            "ttl_ms": 2000,
            "actions": [
                {
                    "channel": "expression",
                    "payload": { "type": "set_expression", "expression": "happy" }
                }
            ]
        }
    });

    let schema: SchemaVersion = from_value(doc_example["schema_version"].clone()).unwrap();
    assert_eq!(schema, PROPOSAL_SCHEMA);

    let meta: EnvelopeMeta = from_value(doc_example["meta"].clone()).unwrap();
    assert_eq!(meta.source, Source::Known(KnownSource::Ai));

    let proposal: Proposal = from_value(doc_example["payload"].clone()).unwrap();
    assert_eq!(
        proposal,
        Proposal {
            id: ProposalId::from_uuid(uuid(UUID_2)),
            request_id: RequestId::from_uuid(uuid(UUID_3)),
            ttl_ms: TtlMs::new(2000),
            actions: vec![ProposedAction {
                channel: Channel::Known(KnownChannel::Expression),
                payload: IntentPayload::SetExpression {
                    expression: "happy".to_string(),
                },
            }],
        }
    );
    assert_eq!(to_value(&proposal).unwrap(), doc_example["payload"]);
}

#[test]
fn proposal_rejects_empty_actions_and_missing_request_id() {
    let empty_actions = json!({
        "id": UUID_2,
        "request_id": UUID_3,
        "ttl_ms": 1000,
        "actions": []
    });
    assert!(from_value::<Proposal>(empty_actions).is_err());

    let missing_request_id = json!({
        "id": UUID_2,
        "ttl_ms": 1000,
        "actions": [{ "channel": "body", "payload": { "type": "set_body", "body": "idle" } }]
    });
    assert!(from_value::<Proposal>(missing_request_id).is_err());
}

// --- IntentReport & IntentState ---

#[test]
fn intent_report_roundtrip_and_envelope_example() {
    let doc_example = json!({
        "type": "intent_report",
        "schema_version": 1,
        "meta": { "at_ms": 1_764_285_000_120_i64, "source": "renderer", "correlation_id": null },
        "payload": {
            "intent_id": UUID_1,
            "epoch": 3,
            "state": {
                "type": "rejected",
                "reason": "unsupported",
                "intent_type": "set_gaze",
                "detail": null
            }
        }
    });

    let schema: SchemaVersion = from_value(doc_example["schema_version"].clone()).unwrap();
    assert_eq!(schema, INTENT_REPORT_SCHEMA);

    let meta: EnvelopeMeta = from_value(doc_example["meta"].clone()).unwrap();
    assert_eq!(meta.source, Source::Known(KnownSource::Renderer));

    let report: IntentReport = from_value(doc_example["payload"].clone()).unwrap();
    assert_eq!(
        report,
        IntentReport {
            intent_id: IntentId::from_uuid(uuid(UUID_1)),
            epoch: Epoch::new(3),
            state: IntentState::Rejected {
                reason: RejectReason::Known(KnownRejectReason::Unsupported),
                intent_type: Some("set_gaze".to_string()),
                detail: None,
            },
        }
    );
    assert_eq!(to_value(&report).unwrap(), doc_example["payload"]);
}

#[test]
fn intent_state_all_known_variants_roundtrip() {
    let variants = vec![
        (IntentState::Accepted, json!({ "type": "accepted" })),
        (IntentState::Started, json!({ "type": "started" })),
        (IntentState::Completed, json!({ "type": "completed" })),
        (IntentState::Cancelled, json!({ "type": "cancelled" })),
        (
            IntentState::Interrupted {
                by: Some(IntentId::from_uuid(uuid(UUID_2))),
            },
            json!({ "type": "interrupted", "by": UUID_2 }),
        ),
        (
            IntentState::Interrupted { by: None },
            json!({ "type": "interrupted", "by": null }),
        ),
        (
            IntentState::Rejected {
                reason: RejectReason::Known(KnownRejectReason::Blocked),
                intent_type: None,
                detail: Some("busy".to_string()),
            },
            json!({ "type": "rejected", "reason": "blocked", "intent_type": null, "detail": "busy" }),
        ),
        (
            IntentState::Degraded {
                reason: DegradeReason::Known(KnownDegradeReason::FallbackUsed),
                detail: None,
            },
            json!({ "type": "degraded", "reason": "fallback_used", "detail": null }),
        ),
    ];

    for (state, expected) in variants {
        assert_eq!(to_value(&state).unwrap(), expected);
        let back: IntentState = from_value(expected).unwrap();
        assert_eq!(back, state);
    }
}

#[test]
fn intent_state_unknown_preserves_exact_object_and_rejects_bad_inputs() {
    let unknown_json = json!({
        "type": "paused",
        "progress": 0.42,
        "reason": "focus_lost"
    });
    let state: IntentState = from_value(unknown_json.clone()).unwrap();
    match &state {
        IntentState::Unknown { r#type, raw } => {
            assert_eq!(r#type, "paused");
            assert_eq!(raw, &unknown_json);
        }
        other => panic!("expected Unknown, got {other:?}"),
    }
    assert_eq!(to_value(&state).unwrap(), unknown_json);

    assert!(from_value::<IntentState>(json!({ "reason": "x" })).is_err());
    assert!(from_value::<IntentState>(json!({ "type": 1 })).is_err());
    assert!(from_value::<IntentState>(json!({ "type": "rejected" })).is_err());
    assert!(from_value::<IntentState>(json!({ "type": "degraded", "reason": 5 })).is_err());

    let mismatched = IntentState::Unknown {
        r#type: "a".to_string(),
        raw: json!({ "type": "b" }),
    };
    assert!(to_value(&mismatched).is_err());
}

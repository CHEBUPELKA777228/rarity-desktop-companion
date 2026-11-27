//! Тесты сериализации базовых типов (контракт 00).
#![allow(clippy::unwrap_used, clippy::expect_used)]

use rarity_core::envelope::{EnvelopeMeta, KnownSource, Source};
use rarity_core::error::{AppError, ErrorCode, KnownErrorCode};
use rarity_core::geometry::{LocalPoint, ScreenPoint, Velocity, WindowPoint};
use rarity_core::ids::{CorrelationId, Epoch, IntentId, Seq};
use rarity_core::time::{TtlMs, UnixMs};
use rarity_core::version::{ProtocolVersion, PROTOCOL_VERSION};
use serde_json::{from_value, json, to_value};
use uuid::Uuid;

const UUID_A: &str = "7c1e2f4a-3b5d-4e6f-8a9b-0c1d2e3f4a5b";

fn uuid_a() -> Uuid {
    Uuid::parse_str(UUID_A).unwrap()
}

// --- идентификаторы и счётчики ---

#[test]
fn id_serializes_as_plain_string() {
    let id = IntentId::from_uuid(uuid_a());
    assert_eq!(id.as_uuid(), uuid_a());
    assert_eq!(id.to_string(), UUID_A);
    assert_eq!(to_value(id).unwrap(), json!(UUID_A));
    let back: IntentId = from_value(json!(UUID_A)).unwrap();
    assert_eq!(back, id);
}

#[test]
fn id_rejects_non_uuid() {
    assert!(from_value::<IntentId>(json!("not-a-uuid")).is_err());
    assert!(from_value::<IntentId>(json!(42)).is_err());
}

#[test]
fn counters_are_plain_numbers() {
    assert_eq!(to_value(Epoch::new(3)).unwrap(), json!(3));
    assert_eq!(to_value(Seq::new(41)).unwrap(), json!(41));
    assert_eq!(to_value(TtlMs::new(2000)).unwrap(), json!(2000));
    let ts = UnixMs::try_new(1_764_285_000_000).unwrap();
    assert_eq!(to_value(ts).unwrap(), json!(1_764_285_000_000_i64));
    let ttl: TtlMs = from_value(json!(2000)).unwrap();
    assert_eq!(ttl.get(), 2000);
}

#[test]
fn counters_reject_out_of_range() {
    assert!(from_value::<Seq>(json!(-1)).is_err());
    assert!(from_value::<Seq>(json!(4_294_967_296_u64)).is_err());
    assert!(from_value::<Seq>(json!("1")).is_err());
}

#[test]
fn unix_ms_enforces_js_safe_integer_range() {
    let min = UnixMs::try_new(UnixMs::MIN_SAFE_JS).unwrap();
    let max = UnixMs::try_new(UnixMs::MAX_SAFE_JS).unwrap();
    assert_eq!(from_value::<UnixMs>(to_value(min).unwrap()).unwrap(), min);
    assert_eq!(from_value::<UnixMs>(to_value(max).unwrap()).unwrap(), max);

    assert!(UnixMs::try_new(UnixMs::MIN_SAFE_JS - 1).is_none());
    assert!(UnixMs::try_new(UnixMs::MAX_SAFE_JS + 1).is_none());
    assert!(from_value::<UnixMs>(json!(UnixMs::MIN_SAFE_JS - 1)).is_err());
    assert!(from_value::<UnixMs>(json!(UnixMs::MAX_SAFE_JS + 1)).is_err());
}

// --- геометрия ---

#[test]
fn screen_point_uses_integers() {
    let p = ScreenPoint { x: -5, y: 10 };
    assert_eq!(to_value(p).unwrap(), json!({ "x": -5, "y": 10 }));
    assert!(from_value::<ScreenPoint>(json!({ "x": 1.5, "y": 2 })).is_err());
}

#[test]
fn float_points_roundtrip() {
    let w = WindowPoint { x: 1.5, y: 0.25 };
    assert_eq!(to_value(w).unwrap(), json!({ "x": 1.5, "y": 0.25 }));
    let back: WindowPoint = from_value(to_value(w).unwrap()).unwrap();
    assert_eq!(back, w);

    let l = LocalPoint { x: -2.0, y: 4.5 };
    let back: LocalPoint = from_value(to_value(l).unwrap()).unwrap();
    assert_eq!(back, l);

    let v = Velocity { x: 120.0, y: 0.0 };
    let back: Velocity = from_value(to_value(v).unwrap()).unwrap();
    assert_eq!(back, v);
}

#[test]
fn non_finite_f32_is_rejected_on_serialize_and_deserialize() {
    assert!(to_value(WindowPoint {
        x: f32::NAN,
        y: 0.0
    })
    .is_err());
    assert!(to_value(WindowPoint {
        x: 0.0,
        y: f32::INFINITY
    })
    .is_err());
    assert!(to_value(LocalPoint {
        x: f32::NEG_INFINITY,
        y: 0.0
    })
    .is_err());
    assert!(to_value(Velocity {
        x: 0.0,
        y: f32::NAN
    })
    .is_err());

    assert!(from_value::<WindowPoint>(json!({ "x": 1e40, "y": 0.0 })).is_err());
    assert!(from_value::<LocalPoint>(json!({ "x": 0.0, "y": -1e40 })).is_err());
    assert!(from_value::<Velocity>(json!({ "x": null, "y": 0.0 })).is_err());
}

#[test]
fn unknown_fields_are_ignored_missing_fields_rejected() {
    let p: ScreenPoint = from_value(json!({ "x": 1, "y": 2, "z": 9 })).unwrap();
    assert_eq!(p, ScreenPoint { x: 1, y: 2 });
    assert!(from_value::<ScreenPoint>(json!({ "x": 1 })).is_err());
}

// --- ошибки ---

#[test]
fn known_error_code_parses() {
    let code: ErrorCode = from_value(json!("unavailable")).unwrap();
    assert_eq!(code, ErrorCode::Known(KnownErrorCode::Unavailable));
}

#[test]
fn unknown_error_code_is_preserved() {
    let code: ErrorCode = from_value(json!("quota_exceeded")).unwrap();
    assert_eq!(code, ErrorCode::Other("quota_exceeded".to_string()));
    assert_eq!(to_value(&code).unwrap(), json!("quota_exceeded"));
    assert!(from_value::<ErrorCode>(json!(7)).is_err());
}

#[test]
fn app_error_matches_contract_example() {
    let err = AppError::new(KnownErrorCode::Unavailable, "renderer not ready")
        .with_correlation(CorrelationId::from_uuid(uuid_a()));
    let expected = json!({
        "code": "unavailable",
        "message": "renderer not ready",
        "retryable": true,
        "correlation_id": UUID_A
    });
    assert_eq!(to_value(&err).unwrap(), expected);
    let back: AppError = from_value(expected).unwrap();
    assert_eq!(back, err);
}

#[test]
fn app_error_retryable_defaults_and_override() {
    assert!(AppError::new(KnownErrorCode::Timeout, "t").retryable);
    assert!(!AppError::new(KnownErrorCode::InvalidArgument, "a").retryable);
    assert!(
        AppError::new(KnownErrorCode::Internal, "i")
            .with_retryable(true)
            .retryable
    );
}

#[test]
fn app_error_tolerates_missing_optional_and_unknown_fields() {
    let err: AppError = from_value(json!({
        "code": "future_code",
        "message": "x",
        "retryable": false,
        "added_in_minor": 1
    }))
    .unwrap();
    assert_eq!(err.correlation_id, None);
    assert_eq!(err.code, ErrorCode::Other("future_code".to_string()));
}

// --- конверт ---

#[test]
fn envelope_meta_roundtrip() {
    let meta = EnvelopeMeta {
        at_ms: UnixMs::try_new(1_764_285_000_000).unwrap(),
        source: Source::Known(KnownSource::Behavior),
        correlation_id: None,
    };
    let expected = json!({
        "at_ms": 1_764_285_000_000_i64,
        "source": "behavior",
        "correlation_id": null
    });
    assert_eq!(to_value(&meta).unwrap(), expected);
    let back: EnvelopeMeta = from_value(expected).unwrap();
    assert_eq!(back, meta);
}

#[test]
fn unknown_source_is_preserved() {
    let src: Source = from_value(json!("analytics")).unwrap();
    assert_eq!(src, Source::Other("analytics".to_string()));
    assert_eq!(to_value(&src).unwrap(), json!("analytics"));
}

// --- версия протокола ---

#[test]
fn protocol_version_serializes_and_checks_compatibility() {
    assert_eq!(
        to_value(PROTOCOL_VERSION).unwrap(),
        json!({ "major": 1, "minor": 0 })
    );
    assert!(PROTOCOL_VERSION.is_compatible_with(ProtocolVersion { major: 1, minor: 7 }));
    assert!(!PROTOCOL_VERSION.is_compatible_with(ProtocolVersion { major: 2, minor: 0 }));
}

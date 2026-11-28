use std::{
    collections::HashMap,
    sync::{mpsc, Mutex},
    time::{Duration, Instant},
};

use rarity_core::{
    error::{AppError, KnownErrorCode},
    ids::{Epoch, IntentId, Seq},
    intent::{Channel, Intent, IntentKind, KnownChannel},
    renderer::{RendererHello, RendererSnapshot},
    report::{IntentReport, IntentState, KnownRejectReason},
    version::PROTOCOL_VERSION,
};
use tauri::{AppHandle, Emitter, Manager};
use uuid::Uuid;

const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);
const INTENT_REPORT_TIMEOUT: Duration = Duration::from_secs(15);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
enum Phase {
    #[default]
    Offline,
    Handshaking(Epoch),
    Ready(Epoch),
}

struct Pending {
    intent: Intent,
    sent_at: Instant,
    started: bool,
    reply: Option<mpsc::Sender<IntentReport>>,
}

#[derive(Default)]
struct Inner {
    epoch: u32,
    phase: Phase,
    handshake_deadline: Option<Instant>,
    last_heartbeat: Option<Instant>,
    seq: [u32; 2],
    last_seq: [Option<u32>; 2],
    pending: HashMap<IntentId, Pending>,
    states: HashMap<KnownChannel, Pending>,
}

#[derive(Default)]
pub struct RendererBridge(Mutex<Inner>);

struct PendingGuard {
    app: AppHandle,
    id: IntentId,
}

impl Drop for PendingGuard {
    fn drop(&mut self) {
        if let Some(bridge) = self.app.try_state::<RendererBridge>() {
            let _ = bridge.discard_pending(self.id);
        }
    }
}

impl RendererBridge {
    fn is_offline(&self) -> bool {
        self.0
            .lock()
            .is_ok_and(|inner| matches!(inner.phase, Phase::Offline))
    }

    pub(super) fn expire_heartbeat(&self, now: Instant) -> bool {
        let Ok(mut inner) = self.0.lock() else {
            return false;
        };
        if matches!(inner.phase, Phase::Ready(_))
            && inner
                .last_heartbeat
                .is_some_and(|last| now.saturating_duration_since(last) >= HANDSHAKE_TIMEOUT)
        {
            if let Phase::Ready(epoch) = inner.phase {
                eprintln!("[renderer-ipc] epoch={} stage=offline reason=heartbeat_timeout", epoch.get());
            }
            inner.phase = Phase::Offline;
            inner.last_heartbeat = None;
            inner.pending.clear();
            return true;
        }
        false
    }

    fn hello(&self, hello: RendererHello) -> Result<RendererSnapshot, AppError> {
        if !PROTOCOL_VERSION.is_compatible_with(hello.protocol_version) {
            return Err(AppError::new(
                KnownErrorCode::IncompatibleProtocol,
                format!(
                    "renderer protocol {}.{} is incompatible with host {}.{}",
                    hello.protocol_version.major,
                    hello.protocol_version.minor,
                    PROTOCOL_VERSION.major,
                    PROTOCOL_VERSION.minor
                ),
            )
            .with_retryable(false));
        }
        let caps = hello.capabilities;
        if !caps.bodies.iter().any(|v| v == "idle")
            || !caps.expressions.iter().any(|v| v == "neutral")
            || !(caps.hit_test_modes.iter().any(|v| v == "regions")
                || caps.hit_test_modes.iter().any(|v| v == "alpha"))
        {
            return Err(AppError::new(
                KnownErrorCode::IncompatibleProtocol,
                "renderer is missing a required capability",
            )
            .with_retryable(false));
        }
        let mut inner = self
            .0
            .lock()
            .map_err(|_| internal("renderer bridge lock poisoned"))?;
        inner.epoch = inner
            .epoch
            .checked_add(1)
            .ok_or_else(|| internal("renderer epoch exhausted"))?;
        let epoch = Epoch::new(inner.epoch);
        inner.phase = Phase::Handshaking(epoch);
        inner.handshake_deadline = Some(Instant::now() + HANDSHAKE_TIMEOUT);
        inner.pending.clear();
        inner.last_seq = [None, None];

        let saved_states: Vec<(Intent, u32)> = inner
            .states
            .values()
            .map(|old| {
                let elapsed = old.sent_at.elapsed().as_millis().min(u128::from(u32::MAX)) as u32;
                (
                    old.intent.clone(),
                    old.intent.ttl_ms.get().saturating_sub(elapsed),
                )
            })
            .collect();
        let mut state_intents = Vec::new();
        for (mut intent, remaining) in saved_states {
            if remaining == 0 {
                continue;
            }
            intent.id = IntentId::from_uuid(Uuid::new_v4());
            intent.epoch = epoch;
            intent.ttl_ms = rarity_core::time::TtlMs::new(remaining);
            let index = channel_index(&intent.channel)?;
            inner.seq[index] = inner.seq[index].saturating_add(1);
            intent.seq = Seq::new(inner.seq[index]);
            inner.last_seq[index] = Some(inner.seq[index]);
            state_intents.push(intent);
        }
        Ok(RendererSnapshot {
            epoch,
            state_intents,
        })
    }

    fn ready(&self, epoch: Epoch) -> Result<(), AppError> {
        let mut inner = self
            .0
            .lock()
            .map_err(|_| internal("renderer bridge lock poisoned"))?;
        match inner.phase {
            Phase::Handshaking(current) if current == epoch => {
                if inner.handshake_deadline.is_some_and(|d| Instant::now() > d) {
                    eprintln!("[renderer-ipc] epoch={} stage=offline reason=handshake_timeout", epoch.get());
                    inner.phase = Phase::Offline;
                    return Err(AppError::new(
                        KnownErrorCode::Timeout,
                        "renderer handshake timed out",
                    ));
                }
                inner.phase = Phase::Ready(epoch);
                inner.handshake_deadline = None;
                inner.last_heartbeat = Some(Instant::now());
                Ok(())
            }
            _ => Err(AppError::new(
                KnownErrorCode::Unavailable,
                "renderer session is stale or not handshaking",
            )),
        }
    }

    fn heartbeat(&self, epoch: Epoch) -> Result<(), AppError> {
        let mut inner = self
            .0
            .lock()
            .map_err(|_| internal("renderer bridge lock poisoned"))?;
        if inner.phase != Phase::Ready(epoch) {
            return Err(AppError::new(
                KnownErrorCode::Unavailable,
                "renderer heartbeat belongs to an inactive session",
            ));
        }
        inner.last_heartbeat = Some(Instant::now());
        Ok(())
    }

    fn dispatch(
        &self,
        app: &AppHandle,
        intent: Intent,
        reply: mpsc::Sender<IntentReport>,
    ) -> Result<(), AppError> {
        let intent = self.prepare_with_reply(intent, Some(reply))?;
        if let Err(error) = app.emit("renderer:intent", &intent) {
            self.delivery_failed(intent.id)?;
            return Err(AppError::new(
                KnownErrorCode::Unavailable,
                format!("unable to deliver intent to renderer: {error}"),
            ));
        }
        Ok(())
    }

    #[cfg(test)]
    fn prepare(&self, intent: Intent) -> Result<Intent, AppError> {
        self.prepare_with_reply(intent, None)
    }

    fn prepare_with_reply(
        &self,
        mut intent: Intent,
        reply: Option<mpsc::Sender<IntentReport>>,
    ) -> Result<Intent, AppError> {
        let mut inner = self
            .0
            .lock()
            .map_err(|_| internal("renderer bridge lock poisoned"))?;
        let epoch = match inner.phase {
            Phase::Ready(epoch) => epoch,
            _ => {
                return Err(AppError::new(
                    KnownErrorCode::Unavailable,
                    "renderer is not ready",
                ))
            }
        };
        if inner
            .last_heartbeat
            .is_some_and(|last| last.elapsed() > HANDSHAKE_TIMEOUT)
        {
            eprintln!("[renderer-ipc] epoch={} stage=offline reason=heartbeat_timeout_during_dispatch", epoch.get());
            inner.phase = Phase::Offline;
            return Err(AppError::new(
                KnownErrorCode::Unavailable,
                "renderer heartbeat expired",
            ));
        }
        if intent.epoch != epoch {
            return Err(rejected(
                &intent,
                KnownRejectReason::StaleEpoch,
                "intent belongs to an old renderer session",
            ));
        }
        if intent.ttl_ms.get() == 0 {
            return Err(rejected(
                &intent,
                KnownRejectReason::Expired,
                "intent TTL has expired",
            ));
        }
        let seq = intent.seq.get();
        if let Ok(index) = channel_index(&intent.channel) {
            if inner.last_seq[index].is_some_and(|last| seq <= last) {
                return Err(rejected(
                    &intent,
                    KnownRejectReason::StaleSeq,
                    "intent sequence is stale",
                ));
            }
            inner.last_seq[index] = Some(seq);
            inner.seq[index] = inner.seq[index].max(seq);
        }
        intent.epoch = epoch;
        inner.pending.insert(
            intent.id,
            Pending {
                intent: intent.clone(),
                sent_at: Instant::now(),
                started: false,
                reply,
            },
        );
        Ok(intent)
    }

    fn delivery_failed(&self, id: IntentId) -> Result<(), AppError> {
        self.0
            .lock()
            .map_err(|_| internal("renderer bridge lock poisoned"))?
            .pending
            .remove(&id);
        Ok(())
    }

    fn discard_pending(&self, id: IntentId) -> Result<(), AppError> {
        self.0
            .lock()
            .map_err(|_| internal("renderer bridge lock poisoned"))?
            .pending
            .remove(&id);
        Ok(())
    }

    fn report(&self, report: IntentReport) -> Result<(), AppError> {
        let mut inner = self
            .0
            .lock()
            .map_err(|_| internal("renderer bridge lock poisoned"))?;
        let current_epoch = match inner.phase {
            Phase::Handshaking(epoch) | Phase::Ready(epoch) => epoch,
            Phase::Offline => {
                return Err(AppError::new(
                    KnownErrorCode::Unavailable,
                    "renderer is offline",
                ))
            }
        };
        if report.epoch != current_epoch {
            return Err(AppError::new(
                KnownErrorCode::Cancelled,
                "report belongs to a stale renderer session",
            ));
        }
        let Some(pending) = inner.pending.get_mut(&report.intent_id) else {
            return Err(AppError::new(
                KnownErrorCode::NotFound,
                "intent report has no matching pending intent",
            ));
        };
        if matches!(&report.state, IntentState::Accepted) {
            return Ok(());
        }
        if matches!(&report.state, IntentState::Started) {
            pending.started = true;
            return Ok(());
        }
        if matches!(&report.state, IntentState::Completed) && !pending.started {
            return Err(AppError::new(
                KnownErrorCode::InvalidArgument,
                "completed report arrived before started",
            ));
        }
        let Some(pending) = inner.pending.remove(&report.intent_id) else {
            return Err(AppError::new(
                KnownErrorCode::NotFound,
                "intent is no longer pending",
            ));
        };
        let reply = pending.reply.clone();
        if matches!(&report.state, IntentState::Completed)
            && pending.intent.kind == IntentKind::State
        {
            if let (Ok(index), Channel::Known(channel)) = (
                channel_index(&pending.intent.channel),
                pending.intent.channel.clone(),
            ) {
                inner.states.insert(
                    channel,
                    Pending {
                        reply: None,
                        ..pending
                    },
                );
                inner.seq[index] = inner.seq[index].max(inner.last_seq[index].unwrap_or(0));
            }
        }
        if let Some(reply) = reply {
            let _ = reply.send(report);
        }
        Ok(())
    }
}

/// Current renderer session, available to the host when constructing intents.
pub fn current_renderer_epoch(app: &AppHandle) -> Result<Epoch, AppError> {
    let bridge = app.try_state::<RendererBridge>().ok_or_else(|| {
        AppError::new(
            KnownErrorCode::Unavailable,
            "renderer bridge is unavailable",
        )
    })?;
    let inner = bridge
        .0
        .lock()
        .map_err(|_| internal("renderer bridge lock poisoned"))?;
    match inner.phase {
        Phase::Ready(epoch) => Ok(epoch),
        _ => Err(AppError::new(
            KnownErrorCode::Unavailable,
            "renderer is not ready",
        )),
    }
}

/// Whether the bridge is actually Offline (as opposed to Handshaking or Ready).
pub fn renderer_is_offline(app: &AppHandle) -> bool {
    app.try_state::<RendererBridge>()
        .is_none_or(|bridge| bridge.is_offline())
}

/// Allocate the next channel-local sequence number for a host-created intent.
pub fn next_intent_seq(app: &AppHandle, channel: Channel) -> Result<Seq, AppError> {
    let bridge = app.try_state::<RendererBridge>().ok_or_else(|| {
        AppError::new(
            KnownErrorCode::Unavailable,
            "renderer bridge is unavailable",
        )
    })?;
    let mut inner = bridge
        .0
        .lock()
        .map_err(|_| internal("renderer bridge lock poisoned"))?;
    if !matches!(inner.phase, Phase::Ready(_)) {
        return Err(AppError::new(
            KnownErrorCode::Unavailable,
            "renderer is not ready",
        ));
    }
    let index = channel_index(&channel)?;
    inner.seq[index] = inner.seq[index]
        .checked_add(1)
        .ok_or_else(|| internal("intent sequence exhausted"))?;
    Ok(Seq::new(inner.seq[index]))
}

fn channel_index(channel: &Channel) -> Result<usize, AppError> {
    match channel {
        Channel::Known(KnownChannel::Body) => Ok(0),
        Channel::Known(KnownChannel::Expression) => Ok(1),
        Channel::Other(_) => Err(AppError::new(
            KnownErrorCode::InvalidArgument,
            "unknown channel",
        )),
    }
}
fn internal(message: &str) -> AppError {
    AppError::new(KnownErrorCode::Internal, message)
}
fn rejected(_intent: &Intent, reason: KnownRejectReason, detail: &str) -> AppError {
    AppError::new(
        KnownErrorCode::InvalidArgument,
        format!("{reason:?}: {detail}"),
    )
}

#[tauri::command]
pub fn renderer_hello(
    app: AppHandle,
    bridge: tauri::State<'_, RendererBridge>,
    hello: RendererHello,
) -> Result<RendererSnapshot, AppError> {
    let capabilities = hello.capabilities.clone();
    let snapshot = bridge.hello(hello)?;
    crate::behavior::renderer_handshaking(&app, snapshot.epoch, capabilities);
    Ok(snapshot)
}

#[tauri::command]
pub fn renderer_ready(
    app: AppHandle,
    bridge: tauri::State<'_, RendererBridge>,
    ready: rarity_core::renderer::RendererReady,
) -> Result<(), AppError> {
    if let Err(error) = bridge.ready(ready.epoch) {
        eprintln!("[renderer-ipc] epoch={} stage=ready:rejected reason={}", ready.epoch.get(), error.message);
        return Err(error);
    }
    eprintln!("[renderer-ipc] epoch={} stage=ready:accepted", ready.epoch.get());
    crate::behavior::renderer_ready(&app, ready.epoch);
    Ok(())
}

#[tauri::command]
pub fn renderer_heartbeat(
    bridge: tauri::State<'_, RendererBridge>,
    epoch: Epoch,
) -> Result<(), AppError> {
    match bridge.heartbeat(epoch) {
        Ok(()) => {
            eprintln!("[renderer-ipc] epoch={} stage=heartbeat:accepted", epoch.get());
            Ok(())
        }
        Err(error) => {
            eprintln!("[renderer-ipc] epoch={} stage=heartbeat:rejected reason={}", epoch.get(), error.message);
            Err(error)
        }
    }
}

#[tauri::command]
pub fn submit_intent_report(
    bridge: tauri::State<'_, RendererBridge>,
    report: IntentReport,
) -> Result<(), AppError> {
    bridge.report(report)
}

/// Submit an Intent from the host/application layer. This is deliberately not
/// registered as a WebView command: Rust remains the authority on intent source.
pub async fn dispatch_intent(app: &AppHandle, intent: Intent) -> Result<IntentReport, AppError> {
    let bridge = app.try_state::<RendererBridge>().ok_or_else(|| {
        AppError::new(
            KnownErrorCode::Unavailable,
            "renderer bridge is unavailable",
        )
    })?;
    let (reply, response) = mpsc::channel();
    let intent_id = intent.id;
    bridge.dispatch(app, intent, reply)?;
    let _pending_guard = PendingGuard {
        app: app.clone(),
        id: intent_id,
    };
    match tauri::async_runtime::spawn_blocking(move || {
        receive_intent_report(response, INTENT_REPORT_TIMEOUT)
    })
    .await
    {
        Ok(Ok(report)) => Ok(report),
        Ok(Err(mpsc::RecvTimeoutError::Timeout)) => {
            bridge.discard_pending(intent_id)?;
            Err(AppError::new(
                KnownErrorCode::Timeout,
                "renderer did not report an intent result within 15 seconds",
            ))
        }
        Ok(Err(mpsc::RecvTimeoutError::Disconnected)) => Err(AppError::new(
            KnownErrorCode::Unavailable,
            "renderer report channel closed",
        )),
        Err(error) => Err(AppError::new(
            KnownErrorCode::Internal,
            format!("renderer report waiter failed: {error}"),
        )),
    }
}

fn receive_intent_report(
    response: mpsc::Receiver<IntentReport>,
    timeout: Duration,
) -> Result<IntentReport, mpsc::RecvTimeoutError> {
    response.recv_timeout(timeout)
}

#[cfg(test)]
mod tests {
    use super::*;
    use rarity_core::{
        ids::{GroupId, RequestId},
        intent::{IntentPayload, KnownPriority, Priority},
        renderer::{RendererCapabilities, RendererHello},
        time::TtlMs,
        version::ProtocolVersion,
    };

    fn hello() -> RendererHello {
        RendererHello {
            protocol_version: PROTOCOL_VERSION,
            capabilities: RendererCapabilities {
                bodies: vec!["idle".into()],
                expressions: vec!["neutral".into()],
                hit_test_modes: vec!["alpha".into()],
            },
        }
    }
    fn intent(
        epoch: u32,
        seq: u32,
        kind: IntentKind,
        ttl: u32,
        channel: Channel,
        payload: IntentPayload,
    ) -> Intent {
        Intent {
            id: IntentId::from_uuid(Uuid::new_v4()),
            epoch: Epoch::new(epoch),
            seq: Seq::new(seq),
            channel,
            kind,
            priority: Priority::Known(KnownPriority::UserRequested),
            ttl_ms: TtlMs::new(ttl),
            interruptible: true,
            group_id: None::<GroupId>,
            request_id: None::<RequestId>,
            payload,
        }
    }
    fn ready_bridge() -> (RendererBridge, Epoch) {
        let bridge = RendererBridge::default();
        let snapshot = bridge.hello(hello()).expect("compatible hello");
        bridge.ready(snapshot.epoch).expect("ready");
        (bridge, snapshot.epoch)
    }

    #[test]
    fn successful_handshake_and_incompatible_version() {
        let bridge = RendererBridge::default();
        assert!(bridge.is_offline());
        let snapshot = bridge.hello(hello()).expect("handshake");
        assert_eq!(snapshot.epoch.get(), 1);
        assert!(!bridge.is_offline());
        bridge.ready(snapshot.epoch).expect("ready");
        assert!(!bridge.is_offline());
        let mut bad = hello();
        bad.protocol_version = ProtocolVersion {
            major: 99,
            minor: 0,
        };
        assert!(matches!(
            bridge.hello(bad).unwrap_err().code,
            rarity_core::error::ErrorCode::Known(KnownErrorCode::IncompatibleProtocol)
        ));
    }

    #[test]
    fn intent_before_ready_is_rejected() {
        let bridge = RendererBridge::default();
        let snap = bridge.hello(hello()).unwrap();
        assert!(bridge
            .prepare(intent(
                snap.epoch.get(),
                1,
                IntentKind::State,
                1000,
                Channel::Known(KnownChannel::Body),
                IntentPayload::SetBody {
                    body: "idle".into()
                }
            ))
            .is_err());
    }

    #[test]
    fn expired_intent_and_stale_epoch_are_rejected() {
        let (bridge, epoch) = ready_bridge();
        assert!(bridge
            .prepare(intent(
                epoch.get(),
                1,
                IntentKind::State,
                0,
                Channel::Known(KnownChannel::Body),
                IntentPayload::SetBody {
                    body: "idle".into()
                }
            ))
            .is_err());
        assert!(bridge
            .prepare(intent(
                epoch.get() + 1,
                1,
                IntentKind::State,
                1000,
                Channel::Known(KnownChannel::Body),
                IntentPayload::SetBody {
                    body: "idle".into()
                }
            ))
            .is_err());
    }

    #[test]
    fn completed_report_is_retained_and_restart_replays_only_state_with_new_identity() {
        let (bridge, epoch) = ready_bridge();
        let outgoing = bridge
            .prepare(intent(
                epoch.get(),
                1,
                IntentKind::State,
                5000,
                Channel::Known(KnownChannel::Expression),
                IntentPayload::SetExpression {
                    expression: "happy".into(),
                },
            ))
            .unwrap();
        bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Accepted,
            })
            .unwrap();
        bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Started,
            })
            .unwrap();
        bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Completed,
            })
            .unwrap();
        let restored = bridge.hello(hello()).unwrap();
        assert_eq!(restored.state_intents.len(), 1);
        assert_ne!(restored.state_intents[0].id, outgoing.id);
        assert_ne!(restored.epoch, outgoing.epoch);
        assert_eq!(restored.state_intents[0].kind, IntentKind::State);
    }

    #[test]
    fn action_unknown_payload_and_stale_seq_are_rejected() {
        let (bridge, epoch) = ready_bridge();
        let action = intent(
            epoch.get(),
            1,
            IntentKind::Action,
            1000,
            Channel::Known(KnownChannel::Body),
            IntentPayload::SetBody {
                body: "idle".into(),
            },
        );
        let action = bridge.prepare(action).unwrap();
        bridge
            .report(IntentReport {
                intent_id: action.id,
                epoch,
                state: IntentState::Accepted,
            })
            .unwrap();
        bridge
            .report(IntentReport {
                intent_id: action.id,
                epoch,
                state: IntentState::Started,
            })
            .unwrap();
        bridge
            .report(IntentReport {
                intent_id: action.id,
                epoch,
                state: IntentState::Rejected {
                    reason: rarity_core::report::RejectReason::Known(
                        KnownRejectReason::Unsupported,
                    ),
                    intent_type: Some("set_body".into()),
                    detail: Some("action unsupported".into()),
                },
            })
            .unwrap();
        let unknown = intent(
            epoch.get(),
            1,
            IntentKind::State,
            1000,
            Channel::Known(KnownChannel::Expression),
            IntentPayload::Unknown {
                r#type: "future".into(),
                raw: serde_json::json!({"type":"future"}),
            },
        );
        let unknown = bridge.prepare(unknown).unwrap();
        bridge
            .report(IntentReport {
                intent_id: unknown.id,
                epoch,
                state: IntentState::Rejected {
                    reason: rarity_core::report::RejectReason::Known(
                        KnownRejectReason::Unsupported,
                    ),
                    intent_type: Some("future".into()),
                    detail: Some("unknown payload".into()),
                },
            })
            .unwrap();
        let first = bridge
            .prepare(intent(
                epoch.get(),
                2,
                IntentKind::State,
                1000,
                Channel::Known(KnownChannel::Body),
                IntentPayload::SetBody {
                    body: "idle".into(),
                },
            ))
            .unwrap();
        bridge.delivery_failed(first.id).unwrap();
        assert!(bridge
            .prepare(intent(
                epoch.get(),
                2,
                IntentKind::State,
                1000,
                Channel::Known(KnownChannel::Body),
                IntentPayload::SetBody {
                    body: "idle".into()
                }
            ))
            .is_err());
    }

    #[test]
    fn renderer_report_rejects_out_of_order_and_old_epoch() {
        let (bridge, epoch) = ready_bridge();
        let outgoing = bridge
            .prepare(intent(
                epoch.get(),
                1,
                IntentKind::State,
                1000,
                Channel::Known(KnownChannel::Body),
                IntentPayload::SetBody {
                    body: "idle".into(),
                },
            ))
            .unwrap();
        assert!(bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Completed
            })
            .is_err());
        bridge.hello(hello()).unwrap();
        assert!(bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Started
            })
            .is_err());
    }

    #[test]
    fn invalid_report_does_not_consume_pending_intent() {
        let (bridge, epoch) = ready_bridge();
        let (reply, response) = mpsc::channel();
        let outgoing = bridge
            .prepare_with_reply(
                intent(
                    epoch.get(),
                    1,
                    IntentKind::State,
                    1000,
                    Channel::Known(KnownChannel::Body),
                    IntentPayload::SetBody {
                        body: "idle".into(),
                    },
                ),
                Some(reply),
            )
            .unwrap();

        assert!(bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Completed,
            })
            .is_err());
        bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Started,
            })
            .unwrap();
        bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Completed,
            })
            .unwrap();
        assert!(matches!(
            response.try_recv().unwrap().state,
            IntentState::Completed
        ));
    }

    #[test]
    fn new_epoch_invalidates_pending_waiter_and_rejects_late_report() {
        let (bridge, epoch) = ready_bridge();
        let (reply, response) = mpsc::channel();
        let outgoing = bridge
            .prepare_with_reply(
                intent(
                    epoch.get(),
                    1,
                    IntentKind::State,
                    1000,
                    Channel::Known(KnownChannel::Body),
                    IntentPayload::SetBody {
                        body: "idle".into(),
                    },
                ),
                Some(reply),
            )
            .unwrap();

        let new_snapshot = bridge.hello(hello()).unwrap();
        assert_ne!(new_snapshot.epoch, epoch);
        assert_eq!(response.try_recv(), Err(mpsc::TryRecvError::Disconnected));
        assert!(bridge
            .report(IntentReport {
                intent_id: outgoing.id,
                epoch,
                state: IntentState::Started,
            })
            .is_err());
    }

    #[test]
    fn missing_report_times_out_and_delayed_report_is_returned() {
        let (_reply, missing) = mpsc::channel();
        assert_eq!(
            receive_intent_report(missing, Duration::from_millis(1)),
            Err(mpsc::RecvTimeoutError::Timeout)
        );

        let (reply, delayed) = mpsc::channel();
        let report = IntentReport {
            intent_id: IntentId::from_uuid(Uuid::from_u128(400)),
            epoch: Epoch::new(1),
            state: IntentState::Completed,
        };
        let delayed_report = report.clone();
        let sender = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(5));
            reply.send(delayed_report).unwrap();
        });
        assert_eq!(
            receive_intent_report(delayed, Duration::from_millis(100)).unwrap(),
            report
        );
        sender.join().unwrap();
    }

    #[test]
    fn timed_out_intent_cannot_overwrite_a_later_state_update() {
        let (bridge, epoch) = ready_bridge();
        let (first_reply, first_waiter) = mpsc::channel();
        let first = bridge
            .prepare_with_reply(
                intent(
                    epoch.get(),
                    1,
                    IntentKind::State,
                    1000,
                    Channel::Known(KnownChannel::Body),
                    IntentPayload::SetBody { body: "old".into() },
                ),
                Some(first_reply),
            )
            .unwrap();
        assert_eq!(
            receive_intent_report(first_waiter, Duration::from_millis(1)),
            Err(mpsc::RecvTimeoutError::Timeout)
        );
        bridge.discard_pending(first.id).unwrap();

        let second = bridge
            .prepare(intent(
                epoch.get(),
                2,
                IntentKind::State,
                1000,
                Channel::Known(KnownChannel::Body),
                IntentPayload::SetBody { body: "new".into() },
            ))
            .unwrap();
        assert!(bridge
            .report(IntentReport {
                intent_id: first.id,
                epoch,
                state: IntentState::Started,
            })
            .is_err());
        bridge
            .report(IntentReport {
                intent_id: second.id,
                epoch,
                state: IntentState::Started,
            })
            .unwrap();
        bridge
            .report(IntentReport {
                intent_id: second.id,
                epoch,
                state: IntentState::Completed,
            })
            .unwrap();
        assert!(matches!(
            bridge.0.lock().unwrap().states[&KnownChannel::Body]
                .intent
                .payload,
            IntentPayload::SetBody { ref body } if body == "new"
        ));
    }

    #[test]
    fn handshake_timeout_is_reported() {
        let bridge = RendererBridge::default();
        let snapshot = bridge.hello(hello()).unwrap();
        bridge.0.lock().unwrap().handshake_deadline =
            Some(Instant::now() - Duration::from_millis(1));
        assert!(matches!(
            bridge.ready(snapshot.epoch).unwrap_err().code,
            rarity_core::error::ErrorCode::Known(KnownErrorCode::Timeout)
        ));
    }

    #[test]
    fn missed_heartbeat_marks_renderer_offline() {
        let (bridge, epoch) = ready_bridge();
        bridge.0.lock().unwrap().last_heartbeat =
            Some(Instant::now() - HANDSHAKE_TIMEOUT - Duration::from_millis(1));
        assert!(bridge
            .prepare(intent(
                epoch.get(),
                1,
                IntentKind::State,
                1000,
                Channel::Known(KnownChannel::Body),
                IntentPayload::SetBody {
                    body: "idle".into()
                }
            ))
            .is_err());
        assert_eq!(bridge.0.lock().unwrap().phase, Phase::Offline);
    }

    #[test]
    fn heartbeat_from_an_old_epoch_is_rejected_after_rehandshake() {
        let bridge = RendererBridge::default();
        let old = bridge.hello(hello()).unwrap();
        bridge.ready(old.epoch).unwrap();
        let current = bridge.hello(hello()).unwrap();
        bridge.ready(current.epoch).unwrap();

        assert!(bridge.heartbeat(old.epoch).is_err());
        assert!(bridge.heartbeat(current.epoch).is_ok());
    }

    #[test]
    fn behavior_selected_intent_crosses_bridge_and_report_returns_to_behavior() {
        use rarity_behavior::{BehaviorCore, BehaviorEvent, ProposalSeed};
        use rarity_core::{ids::ProposalId, proposal::Proposal};

        let (bridge, epoch) = ready_bridge();
        let now = Instant::now();
        let proposal_id = ProposalId::from_uuid(Uuid::from_u128(100));
        let request_id = RequestId::from_uuid(Uuid::from_u128(101));
        let action = rarity_core::proposal::ProposedAction {
            channel: Channel::Known(KnownChannel::Expression),
            payload: IntentPayload::SetExpression {
                expression: "neutral".into(),
            },
        };
        let proposal = Proposal {
            id: proposal_id,
            request_id,
            ttl_ms: TtlMs::new(2_000),
            actions: vec![action.clone()],
        };
        let seed = ProposalSeed {
            actions: vec![action],
            priority: Priority::Known(KnownPriority::System),
            interruptible: true,
            cooldown_key: "integration".into(),
            cooldown: Duration::ZERO,
            ttl: Duration::from_secs(2),
        };
        let mut behavior = BehaviorCore::new();
        behavior.handle_event(BehaviorEvent::Handshaking(epoch));
        behavior.handle_event(BehaviorEvent::Ready {
            epoch,
            capabilities: hello().capabilities,
        });
        behavior
            .submit(proposal, seed, now)
            .expect("proposal accepted");
        let selected = behavior
            .select_next(now)
            .selected
            .expect("ready proposal selected");
        let mut intent_id = 200;
        let generated = selected
            .materialize(
                now,
                epoch,
                || {
                    intent_id += 1;
                    IntentId::from_uuid(Uuid::from_u128(intent_id))
                },
                || GroupId::from_uuid(Uuid::from_u128(300)),
                |_| Ok::<_, ()>(Seq::new(1)),
            )
            .expect("proposal converted to Intent");
        let (reply, response) = mpsc::channel();
        let outgoing = bridge
            .prepare_with_reply(
                generated.into_iter().next().expect("one renderer action"),
                Some(reply),
            )
            .expect("bridge accepts current epoch");
        for state in [
            IntentState::Accepted,
            IntentState::Started,
            IntentState::Completed,
        ] {
            bridge
                .report(IntentReport {
                    intent_id: outgoing.id,
                    epoch,
                    state,
                })
                .expect("bridge accepts renderer report");
        }
        let report = response
            .try_recv()
            .expect("terminal report returned to Behavior adapter");
        assert_eq!(report.intent_id, outgoing.id);
        assert_eq!(report.epoch, epoch);
        assert!(matches!(report.state, IntentState::Completed));
        behavior.record_report(proposal_id, report.clone());
        let routed = behavior.take_reports();
        assert_eq!(routed.len(), 1);
        assert_eq!(routed[0].proposal_id, proposal_id);
        assert_eq!(routed[0].report, report);
        assert!(bridge
            .0
            .lock()
            .unwrap()
            .states
            .contains_key(&KnownChannel::Expression));
    }

    #[test]
    fn heartbeat_expiry_is_deterministic_and_clears_pending_session() {
        let (bridge, _) = ready_bridge();
        let last = Instant::now() - HANDSHAKE_TIMEOUT - Duration::from_secs(1);
        bridge.0.lock().unwrap().last_heartbeat = Some(last);
        assert!(bridge.expire_heartbeat(last + HANDSHAKE_TIMEOUT));
        assert_eq!(bridge.0.lock().unwrap().phase, Phase::Offline);
        assert!(!bridge.expire_heartbeat(last + HANDSHAKE_TIMEOUT + Duration::from_secs(1)));
        assert!(bridge.is_offline());
    }
}

//! Tauri adapter that turns Behavior Core selections into bridge intents.

use std::{
    sync::{
        atomic::{AtomicBool, Ordering},
        Mutex,
    },
    time::Instant,
};

use crate::bridge::{
    current_renderer_epoch, dispatch_intent, next_intent_seq, renderer_is_offline,
};
use rarity_behavior::{BehaviorCore, BehaviorEvent, ProposalSeed, SelectedProposal};
use rarity_core::{
    ids::{GroupId, IntentId, ProposalId, RequestId},
    proposal::Proposal,
    renderer::RendererCapabilities,
    time::TtlMs,
};
use tauri::{AppHandle, Manager};
use uuid::Uuid;

/// Application-scoped behavior state. The core stays independent of Tauri.
pub struct BehaviorService {
    core: Mutex<BehaviorCore>,
    capabilities: Mutex<Option<RendererCapabilities>>,
    dispatching: AtomicBool,
}

impl Default for BehaviorService {
    fn default() -> Self {
        Self {
            core: Mutex::new(BehaviorCore::new()),
            capabilities: Mutex::new(None),
            dispatching: AtomicBool::new(false),
        }
    }
}

/// Updates Behavior when the renderer starts a new handshake.
pub fn renderer_handshaking(
    app: &AppHandle,
    epoch: rarity_core::ids::Epoch,
    capabilities: RendererCapabilities,
) {
    if let Some(service) = app.try_state::<BehaviorService>() {
        if let Ok(mut stored) = service.capabilities.lock() {
            *stored = Some(capabilities);
        }
        if let Ok(mut core) = service.core.lock() {
            core.handle_event(BehaviorEvent::Handshaking(epoch));
        }
    }
}

/// Updates Behavior after the bridge has accepted the renderer as ready.
pub fn renderer_ready(app: &AppHandle, epoch: rarity_core::ids::Epoch) {
    let Some(service) = app.try_state::<BehaviorService>() else {
        return;
    };
    let capabilities = service
        .capabilities
        .lock()
        .ok()
        .and_then(|caps| caps.clone());
    let Some(capabilities) = capabilities else {
        return;
    };
    handle_event(
        app,
        BehaviorEvent::Ready {
            epoch,
            capabilities,
        },
    );
}

/// Updates Behavior after heartbeat expiry or another host-side disconnect.
pub fn renderer_offline(app: &AppHandle) {
    if let Some(service) = app.try_state::<BehaviorService>() {
        if let Ok(mut stored) = service.capabilities.lock() {
            *stored = None;
        }
    }
    handle_event(app, BehaviorEvent::Offline);
}

/// Submits an application system event. This is an internal Rust API, not a WebView command.
pub fn handle_event(app: &AppHandle, event: BehaviorEvent) {
    let Some(service) = app.try_state::<BehaviorService>() else {
        return;
    };
    let now = Instant::now();
    if let Ok(mut core) = service.core.lock() {
        let output = core.handle_event(event);
        for seed in output.proposals {
            let mut next_id = Uuid::new_v4;
            let proposal = proposal_from_seed(&seed, &mut next_id);
            if let Err(reason) = core.submit(proposal, seed, now) {
                eprintln!("behavior proposal rejected before arbitration: {reason:?}");
            }
        }
    }
    start_dispatch(app);
}

/// Queues a Proposal from another trusted Rust subsystem for Behavior arbitration.
pub fn submit_proposal(
    app: &AppHandle,
    proposal: Proposal,
    seed: ProposalSeed,
) -> Result<(), rarity_behavior::Rejection> {
    let service = app
        .try_state::<BehaviorService>()
        .ok_or(rarity_behavior::Rejection::Invalid)?;
    service
        .core
        .lock()
        .map_err(|_| rarity_behavior::Rejection::Invalid)?
        .submit(proposal, seed, Instant::now())?;
    start_dispatch(app);
    Ok(())
}

/// Drains reports returned by the renderer with their originating Proposal IDs.
pub fn drain_reports(app: &AppHandle) -> Vec<rarity_behavior::ObservedReport> {
    app.try_state::<BehaviorService>()
        .and_then(|service| service.core.lock().ok().map(|mut core| core.take_reports()))
        .unwrap_or_default()
}

/// Periodic host wake-up allows candidates held by cooldown to become eligible.
pub fn wake_dispatcher(app: &AppHandle) {
    start_dispatch(app);
}

fn proposal_from_seed(seed: &ProposalSeed, next_id: &mut impl FnMut() -> Uuid) -> Proposal {
    Proposal {
        id: ProposalId::from_uuid(next_id()),
        request_id: RequestId::from_uuid(next_id()),
        ttl_ms: TtlMs::new(seed.ttl.as_millis().min(u128::from(u32::MAX)) as u32),
        actions: seed.actions.clone(),
    }
}

fn start_dispatch(app: &AppHandle) {
    let Some(service) = app.try_state::<BehaviorService>() else {
        return;
    };
    if service
        .dispatching
        .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
        .is_err()
    {
        return;
    }
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        loop {
            let Some(service) = app.try_state::<BehaviorService>() else {
                break;
            };
            let selection = match service.core.lock() {
                Ok(mut core) => core.select_next(Instant::now()),
                Err(_) => break,
            };
            for (proposal_id, reason) in selection.rejected {
                eprintln!("behavior dropped proposal {proposal_id}: {reason:?}");
            }
            let Some(selected) = selection.selected else {
                break;
            };
            let expected_epoch = selection.epoch;
            if let Err(error) = dispatch_selected(&app, expected_epoch, &selected).await {
                eprintln!(
                    "behavior dispatch failed for proposal {}: {error}",
                    selected.proposal.id
                );
                if renderer_is_offline(&app) {
                    renderer_offline(&app);
                }
            }
        }
        if let Some(service) = app.try_state::<BehaviorService>() {
            service.dispatching.store(false, Ordering::Release);
            let ready_work = service
                .core
                .lock()
                .is_ok_and(|core| core.has_eligible_candidate(Instant::now()));
            if ready_work {
                start_dispatch(&app);
            }
        }
    });
}

async fn dispatch_selected(
    app: &AppHandle,
    expected_epoch: Option<rarity_core::ids::Epoch>,
    selected: &SelectedProposal,
) -> Result<(), String> {
    // Dispatch remains serialized through the terminal report. The current renderer bridge has
    // no cancel command, so `interruptible` cannot safely stop an already-running state update.
    // Candidates submitted during this wait stay queued; the next selection is priority ordered.
    let epoch = current_renderer_epoch(app).map_err(|error| error.to_string())?;
    if expected_epoch != Some(epoch) {
        return Err("renderer epoch changed after Behavior arbitration".into());
    }
    let intents = selected
        .materialize(
            Instant::now(),
            epoch,
            || IntentId::from_uuid(Uuid::new_v4()),
            || GroupId::from_uuid(Uuid::new_v4()),
            |channel| next_intent_seq(app, channel.clone()).map_err(|error| error.to_string()),
        )
        .map_err(|error| format!("unable to create renderer intent: {error:?}"))?;
    for mut intent in intents {
        let remaining = selected
            .remaining_ttl_ms(Instant::now())
            .ok_or_else(|| "proposal expired before dispatch".to_string())?;
        intent.ttl_ms = TtlMs::new(remaining);
        if current_renderer_epoch(app).map_err(|error| error.to_string())? != intent.epoch {
            return Err("renderer epoch changed before dispatch".into());
        }
        let report = dispatch_intent(app, intent)
            .await
            .map_err(|error| error.to_string())?;
        if let Some(service) = app.try_state::<BehaviorService>() {
            if let Ok(mut core) = service.core.lock() {
                core.record_report(selected.proposal.id, report);
            }
        }
    }
    Ok(())
}

//! Deterministic event handling and arbitration for renderer state intents.

use std::{
    collections::HashMap,
    time::{Duration, Instant},
};

use rarity_core::{
    ids::{Epoch, GroupId, IntentId, Seq},
    intent::{Channel, Intent, IntentKind, IntentPayload, KnownChannel, KnownPriority, Priority},
    proposal::{Proposal, ProposedAction},
    renderer::RendererCapabilities,
    report::IntentReport,
    time::TtlMs,
};

/// Renderer lifecycle events delivered by the host bridge.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum BehaviorEvent {
    /// A renderer has started a handshake for a fresh epoch.
    Handshaking(Epoch),
    /// A renderer has restored its snapshot and is ready for state intents.
    Ready {
        /// Newly accepted renderer epoch.
        epoch: Epoch,
        /// Capabilities reported by this renderer session.
        capabilities: RendererCapabilities,
    },
    /// The renderer heartbeat expired or its session was otherwise lost.
    Offline,
    /// The application window gained or lost focus.
    WindowFocusChanged(bool),
}

/// Coarse behavior state used by local rules.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum BehaviorState {
    /// No renderer can currently receive intents.
    #[default]
    Offline,
    /// Renderer handshake is in progress.
    Handshaking(Epoch),
    /// Renderer is ready and the character is in its baseline state.
    Idle(Epoch),
    /// Renderer is ready and the window is focused.
    Focused(Epoch),
}

/// A local rule output before Behavior assigns proposal identity.
#[derive(Debug, Clone, PartialEq)]
pub struct ProposalSeed {
    /// Actions composing this state proposal.
    pub actions: Vec<ProposedAction>,
    /// Priority assigned by the Behavior rule.
    pub priority: Priority,
    /// Whether renderer-side interruption is allowed by the contract. The current bridge has no
    /// cancellation command, so active intents remain serialized until a terminal report/timeout.
    pub interruptible: bool,
    /// Cooldown bucket for this rule.
    pub cooldown_key: String,
    /// Cooldown duration after arbitration selects this proposal.
    pub cooldown: Duration,
    /// Proposal lifetime from receipt.
    pub ttl: Duration,
}

/// Why a proposal was not dispatched.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Rejection {
    /// Proposal was already expired at receipt or arbitration time.
    Expired,
    /// Proposal contained no actions or a non-state renderer operation.
    Invalid,
    /// The ready renderer does not advertise every requested state.
    Unsupported,
}

/// Result of processing an event, including proposals rejected while pruning.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct EventOutput {
    /// Local rules triggered by the event.
    pub proposals: Vec<ProposalSeed>,
}

#[derive(Debug, Clone)]
struct Candidate {
    proposal: Proposal,
    priority: Priority,
    interruptible: bool,
    cooldown_key: String,
    cooldown: Duration,
    received_at: Instant,
    order: u64,
}

/// Selected proposal plus monotonic receipt time, used to re-check TTL just before dispatch.
#[derive(Debug, Clone)]
pub struct SelectedProposal {
    /// Source proposal and request linkage.
    pub proposal: Proposal,
    /// Arbitration priority.
    pub priority: Priority,
    /// Interruptibility copied into its generated intents.
    pub interruptible: bool,
    /// Time proposal entered Behavior.
    pub received_at: Instant,
}

impl SelectedProposal {
    /// Remaining proposal TTL at the supplied monotonic time.
    pub fn remaining_ttl_ms(&self, now: Instant) -> Option<u32> {
        remaining_ttl(&self.proposal, self.received_at, now)
    }

    /// Builds renderer State intents using caller-injected IDs, epoch, and channel sequence numbers.
    pub fn materialize<E>(
        &self,
        now: Instant,
        epoch: Epoch,
        mut next_intent_id: impl FnMut() -> IntentId,
        mut next_group_id: impl FnMut() -> GroupId,
        mut next_seq: impl FnMut(&Channel) -> Result<Seq, E>,
    ) -> Result<Vec<Intent>, MaterializeError<E>> {
        let remaining = remaining_ttl(&self.proposal, self.received_at, now)
            .ok_or(MaterializeError::Expired)?;
        if self.proposal.actions.is_empty() {
            return Err(MaterializeError::Invalid);
        }
        let group_id = (self.proposal.actions.len() > 1).then(&mut next_group_id);
        let mut intents = Vec::with_capacity(self.proposal.actions.len());
        for action in &self.proposal.actions {
            if !is_supported_shape(&action.channel, &action.payload) {
                return Err(MaterializeError::Invalid);
            }
            intents.push(Intent {
                id: next_intent_id(),
                epoch,
                seq: next_seq(&action.channel).map_err(MaterializeError::Sequence)?,
                channel: action.channel.clone(),
                kind: IntentKind::State,
                priority: self.priority.clone(),
                ttl_ms: TtlMs::new(remaining),
                interruptible: self.interruptible,
                group_id,
                request_id: Some(self.proposal.request_id),
                payload: action.payload.clone(),
            });
        }
        Ok(intents)
    }
}

/// Failure while converting a selected proposal into wire intents.
#[derive(Debug, PartialEq, Eq)]
pub enum MaterializeError<E> {
    /// Proposal TTL elapsed after selection.
    Expired,
    /// Action is not a supported renderer state operation.
    Invalid,
    /// The renderer bridge could not allocate a sequence number.
    Sequence(E),
}

/// One report routed back to the proposal that created its intent.
#[derive(Debug, Clone, PartialEq)]
pub struct ObservedReport {
    /// Source Proposal identity.
    pub proposal_id: rarity_core::ids::ProposalId,
    /// Renderer terminal or progress report.
    pub report: IntentReport,
}

/// Minimal Behavior Core. It owns candidate ordering and cooldowns; the renderer bridge remains
/// the authority for actual session validity, sequence allocation, and transport.
#[derive(Debug, Default)]
pub struct BehaviorCore {
    state: BehaviorState,
    capabilities: Option<RendererCapabilities>,
    candidates: Vec<Candidate>,
    cooldown_until: HashMap<String, Instant>,
    next_order: u64,
    reports: Vec<ObservedReport>,
    window_focused: Option<bool>,
    has_been_ready: bool,
    last_ready_focus: Option<bool>,
}

impl BehaviorCore {
    /// Creates an offline Behavior Core.
    pub fn new() -> Self {
        Self::default()
    }

    /// Current behavior state.
    pub fn state(&self) -> BehaviorState {
        self.state
    }

    /// Handles lifecycle and window events, producing small local rule outputs.
    pub fn handle_event(&mut self, event: BehaviorEvent) -> EventOutput {
        match event {
            BehaviorEvent::Handshaking(epoch) => {
                // Candidates belong to the session that produced them. Keep durable application
                // state (such as focus) separately and regenerate fresh proposals after Ready.
                self.candidates.clear();
                self.state = BehaviorState::Handshaking(epoch);
                self.capabilities = None;
                EventOutput::default()
            }
            BehaviorEvent::Ready {
                epoch,
                capabilities,
            } => {
                // Only proposals derived from the accepted session state may run after Ready.
                self.candidates.clear();
                self.capabilities = Some(capabilities);
                let mut proposals = Vec::new();
                if !self.has_been_ready {
                    proposals.push(baseline_seed());
                    self.has_been_ready = true;
                    if self.window_focused == Some(true) {
                        if let Some(seed) = self.focus_seed() {
                            proposals.push(seed);
                        }
                    }
                } else {
                    // Rebuild the desired renderer state from durable application state. Never
                    // resurrect a proposal from the previous renderer session.
                    if self.window_focused == Some(true) {
                        if let Some(seed) = self.focus_seed() {
                            proposals.push(seed);
                        }
                    } else {
                        proposals.push(neutral_seed());
                    }
                }
                self.last_ready_focus = self.window_focused;
                self.state = if self.window_focused == Some(true) {
                    BehaviorState::Focused(epoch)
                } else {
                    BehaviorState::Idle(epoch)
                };
                EventOutput { proposals }
            }
            BehaviorEvent::Offline => {
                self.candidates.clear();
                self.state = BehaviorState::Offline;
                self.capabilities = None;
                EventOutput::default()
            }
            BehaviorEvent::WindowFocusChanged(focused) => {
                if self.window_focused == Some(focused) {
                    return EventOutput::default();
                }
                self.window_focused = Some(focused);
                let epoch = match self.state {
                    BehaviorState::Idle(epoch) | BehaviorState::Focused(epoch) => epoch,
                    BehaviorState::Offline | BehaviorState::Handshaking(_) => {
                        return EventOutput::default()
                    }
                };
                self.last_ready_focus = Some(focused);
                if focused {
                    self.state = BehaviorState::Focused(epoch);
                    self.focus_seed()
                        .map(|seed| EventOutput {
                            proposals: vec![seed],
                        })
                        .unwrap_or_default()
                } else {
                    self.state = BehaviorState::Idle(epoch);
                    EventOutput {
                        proposals: vec![neutral_seed()],
                    }
                }
            }
        }
    }

    /// Enqueues a core Proposal with rule metadata and its monotonic receipt time.
    pub fn submit(
        &mut self,
        proposal: Proposal,
        seed: ProposalSeed,
        received_at: Instant,
    ) -> Result<(), Rejection> {
        if proposal.actions.is_empty() {
            return Err(Rejection::Invalid);
        }
        if proposal.ttl_ms.get() == 0 || seed.ttl.is_zero() {
            return Err(Rejection::Expired);
        }
        if proposal.actions != seed.actions {
            return Err(Rejection::Invalid);
        }
        self.next_order = self.next_order.saturating_add(1);
        self.candidates.push(Candidate {
            proposal,
            priority: seed.priority,
            interruptible: seed.interruptible,
            cooldown_key: seed.cooldown_key,
            cooldown: seed.cooldown,
            received_at,
            order: self.next_order,
        });
        Ok(())
    }

    /// Selects exactly one eligible proposal. Proposals are retained while renderer is not Ready.
    pub fn select_next(&mut self, now: Instant) -> Selection {
        let epoch = match self.state {
            BehaviorState::Idle(epoch) | BehaviorState::Focused(epoch) => epoch,
            BehaviorState::Offline | BehaviorState::Handshaking(_) => return Selection::default(),
        };
        let mut rejected = Vec::new();
        let mut eligible = Vec::new();
        self.candidates.retain(|candidate| {
            if remaining_ttl(&candidate.proposal, candidate.received_at, now).is_none() {
                rejected.push((candidate.proposal.id, Rejection::Expired));
                return false;
            }
            if !candidate.proposal.actions.iter().all(|a| {
                self.capabilities
                    .as_ref()
                    .is_some_and(|caps| supports(caps, &a.channel, &a.payload))
            }) {
                rejected.push((candidate.proposal.id, Rejection::Unsupported));
                return false;
            }
            if self
                .cooldown_until
                .get(&candidate.cooldown_key)
                .is_some_and(|until| now < *until)
            {
                return true;
            }
            eligible.push(candidate.order);
            true
        });
        let winner_order = self
            .candidates
            .iter()
            .filter(|c| eligible.contains(&c.order))
            .min_by(|a, b| {
                priority_rank(&b.priority)
                    .cmp(&priority_rank(&a.priority))
                    .then(a.order.cmp(&b.order))
            })
            .map(|c| c.order);
        let selected = winner_order.and_then(|order| {
            let index = self
                .candidates
                .iter()
                .position(|candidate| candidate.order == order)?;
            let candidate = self.candidates.remove(index);
            self.cooldown_until
                .insert(candidate.cooldown_key, now + candidate.cooldown);
            Some(SelectedProposal {
                proposal: candidate.proposal,
                priority: candidate.priority,
                interruptible: candidate.interruptible,
                received_at: candidate.received_at,
            })
        });
        Selection {
            epoch: Some(epoch),
            selected,
            rejected,
        }
    }

    /// Routes an IPC report to Behavior together with its originating Proposal ID.
    pub fn record_report(
        &mut self,
        proposal_id: rarity_core::ids::ProposalId,
        report: IntentReport,
    ) {
        self.reports.push(ObservedReport {
            proposal_id,
            report,
        });
    }

    /// Drains reports that were returned by the renderer dispatch adapter.
    pub fn take_reports(&mut self) -> Vec<ObservedReport> {
        std::mem::take(&mut self.reports)
    }

    /// Whether queued work can be selected now (used to wake the host dispatcher after cooldown).
    pub fn has_eligible_candidate(&self, now: Instant) -> bool {
        let Some(caps) = &self.capabilities else {
            return false;
        };
        let ready = matches!(
            self.state,
            BehaviorState::Idle(_) | BehaviorState::Focused(_)
        );
        ready
            && self.candidates.iter().any(|candidate| {
                remaining_ttl(&candidate.proposal, candidate.received_at, now).is_some()
                    && candidate
                        .proposal
                        .actions
                        .iter()
                        .all(|a| supports(caps, &a.channel, &a.payload))
                    && !self
                        .cooldown_until
                        .get(&candidate.cooldown_key)
                        .is_some_and(|until| now < *until)
            })
    }

    fn focus_seed(&self) -> Option<ProposalSeed> {
        let expression = self
            .capabilities
            .as_ref()?
            .expressions
            .iter()
            .find(|name| name.as_str() != "neutral")?
            .clone();
        Some(ProposalSeed {
            actions: vec![ProposedAction {
                channel: Channel::Known(KnownChannel::Expression),
                payload: IntentPayload::SetExpression { expression },
            }],
            priority: Priority::Known(KnownPriority::Reactive),
            interruptible: true,
            cooldown_key: "window-focus-reaction".into(),
            cooldown: Duration::from_secs(1),
            ttl: Duration::from_secs(3),
        })
    }
}

/// Arbitration result; invalid/expired candidates are returned for diagnostics.
#[derive(Debug, Clone, Default)]
pub struct Selection {
    /// Current ready epoch, if dispatch is allowed.
    pub epoch: Option<Epoch>,
    /// Highest-authority eligible proposal; ties use FIFO receipt order.
    pub selected: Option<SelectedProposal>,
    /// Candidates removed during eligibility checks.
    pub rejected: Vec<(rarity_core::ids::ProposalId, Rejection)>,
}

fn priority_rank(priority: &Priority) -> i16 {
    priority.authority().map(i16::from).unwrap_or(-1)
}

fn remaining_ttl(proposal: &Proposal, received_at: Instant, now: Instant) -> Option<u32> {
    let elapsed = now
        .saturating_duration_since(received_at)
        .as_millis()
        .min(u128::from(u32::MAX)) as u32;
    let remaining = proposal.ttl_ms.get().saturating_sub(elapsed);
    (remaining > 0).then_some(remaining)
}

fn is_supported_shape(channel: &Channel, payload: &IntentPayload) -> bool {
    matches!(
        (channel, payload),
        (
            Channel::Known(KnownChannel::Body),
            IntentPayload::SetBody { .. }
        ) | (
            Channel::Known(KnownChannel::Expression),
            IntentPayload::SetExpression { .. }
        )
    )
}

fn supports(caps: &RendererCapabilities, channel: &Channel, payload: &IntentPayload) -> bool {
    match (channel, payload) {
        (Channel::Known(KnownChannel::Body), IntentPayload::SetBody { body }) => {
            caps.bodies.contains(body)
        }
        (Channel::Known(KnownChannel::Expression), IntentPayload::SetExpression { expression }) => {
            caps.expressions.contains(expression)
        }
        _ => false,
    }
}

fn baseline_seed() -> ProposalSeed {
    ProposalSeed {
        actions: vec![
            ProposedAction {
                channel: Channel::Known(KnownChannel::Body),
                payload: IntentPayload::SetBody {
                    body: "idle".into(),
                },
            },
            ProposedAction {
                channel: Channel::Known(KnownChannel::Expression),
                payload: IntentPayload::SetExpression {
                    expression: "neutral".into(),
                },
            },
        ],
        priority: Priority::Known(KnownPriority::System),
        interruptible: true,
        cooldown_key: "renderer-ready-baseline".into(),
        cooldown: Duration::from_millis(500),
        ttl: Duration::from_secs(5),
    }
}

fn neutral_seed() -> ProposalSeed {
    ProposalSeed {
        actions: vec![ProposedAction {
            channel: Channel::Known(KnownChannel::Expression),
            payload: IntentPayload::SetExpression {
                expression: "neutral".into(),
            },
        }],
        priority: Priority::Known(KnownPriority::System),
        interruptible: true,
        cooldown_key: "return-to-neutral".into(),
        cooldown: Duration::from_millis(250),
        ttl: Duration::from_secs(3),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use rarity_core::ids::{ProposalId, RequestId};
    use uuid::Uuid;

    fn id(n: u128) -> Uuid {
        Uuid::from_u128(n)
    }
    fn proposal(n: u128, body: &str, ttl: u32) -> Proposal {
        Proposal {
            id: ProposalId::from_uuid(id(n)),
            request_id: RequestId::from_uuid(id(n + 100)),
            ttl_ms: TtlMs::new(ttl),
            actions: vec![ProposedAction {
                channel: Channel::Known(KnownChannel::Body),
                payload: IntentPayload::SetBody { body: body.into() },
            }],
        }
    }
    fn seed(
        body: &str,
        priority: KnownPriority,
        cooldown_key: &str,
        cooldown: Duration,
    ) -> ProposalSeed {
        ProposalSeed {
            actions: vec![ProposedAction {
                channel: Channel::Known(KnownChannel::Body),
                payload: IntentPayload::SetBody { body: body.into() },
            }],
            priority: Priority::Known(priority),
            interruptible: true,
            cooldown_key: cooldown_key.into(),
            cooldown,
            ttl: Duration::from_millis(10_000),
        }
    }
    fn ready(core: &mut BehaviorCore, epoch: u32) {
        core.handle_event(BehaviorEvent::Ready {
            epoch: Epoch::new(epoch),
            capabilities: RendererCapabilities {
                bodies: vec!["idle".into(), "tilt".into()],
                expressions: vec!["neutral".into(), "happy".into()],
                hit_test_modes: vec!["alpha".into()],
            },
        });
    }

    #[test]
    fn offline_handshake_and_ready_gate_dispatch() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        core.submit(
            proposal(1, "idle", 2_000),
            seed("idle", KnownPriority::Autonomous, "a", Duration::ZERO),
            now,
        )
        .unwrap();
        assert!(core.select_next(now).epoch.is_none());
        core.handle_event(BehaviorEvent::Handshaking(Epoch::new(1)));
        assert!(core.select_next(now).epoch.is_none());
        ready(&mut core, 2);
        assert_eq!(core.state(), BehaviorState::Idle(Epoch::new(2)));
        assert!(core.select_next(now).selected.is_none());
        core.submit(
            proposal(2, "idle", 2_000),
            seed("idle", KnownPriority::Autonomous, "fresh", Duration::ZERO),
            now,
        )
        .unwrap();
        assert_eq!(
            core.select_next(now).selected.unwrap().proposal.id,
            ProposalId::from_uuid(id(2))
        );
    }

    #[test]
    fn priority_order_then_fifo_breaks_ties() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        ready(&mut core, 1);
        core.submit(
            proposal(1, "idle", 5_000),
            seed("idle", KnownPriority::Reactive, "r", Duration::ZERO),
            now,
        )
        .unwrap();
        core.submit(
            proposal(2, "tilt", 5_000),
            seed("tilt", KnownPriority::System, "s", Duration::ZERO),
            now,
        )
        .unwrap();
        core.submit(
            proposal(3, "idle", 5_000),
            seed("idle", KnownPriority::System, "s2", Duration::ZERO),
            now,
        )
        .unwrap();
        let first = core.select_next(now).selected.unwrap();
        let second = core.select_next(now).selected.unwrap();
        assert_eq!(first.proposal.id, ProposalId::from_uuid(id(2)));
        assert_eq!(second.proposal.id, ProposalId::from_uuid(id(3)));
    }

    #[test]
    fn cooldown_blocks_until_deadline_then_releases_candidate() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        ready(&mut core, 1);
        core.submit(
            proposal(1, "idle", 5000),
            seed(
                "idle",
                KnownPriority::System,
                "same",
                Duration::from_millis(50),
            ),
            now,
        )
        .unwrap();
        core.submit(
            proposal(2, "tilt", 5000),
            seed("tilt", KnownPriority::System, "same", Duration::ZERO),
            now,
        )
        .unwrap();
        assert_eq!(
            core.select_next(now).selected.unwrap().proposal.id,
            ProposalId::from_uuid(id(1))
        );
        assert!(core
            .select_next(now + Duration::from_millis(49))
            .selected
            .is_none());
        assert_eq!(
            core.select_next(now + Duration::from_millis(50))
                .selected
                .unwrap()
                .proposal
                .id,
            ProposalId::from_uuid(id(2))
        );
    }

    #[test]
    fn expired_proposals_are_dropped_and_ttl_is_rechecked_before_materialize() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        ready(&mut core, 1);
        core.submit(
            proposal(1, "idle", 20),
            seed("idle", KnownPriority::System, "a", Duration::ZERO),
            now,
        )
        .unwrap();
        assert_eq!(
            core.select_next(now + Duration::from_millis(20)).rejected,
            vec![(ProposalId::from_uuid(id(1)), Rejection::Expired)]
        );
        core.submit(
            proposal(2, "idle", 10),
            seed("idle", KnownPriority::System, "b", Duration::ZERO),
            now,
        )
        .unwrap();
        let selected = core.select_next(now).selected.unwrap();
        let result = selected.materialize(
            now + Duration::from_millis(10),
            Epoch::new(1),
            || IntentId::from_uuid(id(90)),
            || GroupId::from_uuid(id(91)),
            |_| Ok::<_, ()>(Seq::new(1)),
        );
        assert_eq!(result, Err(MaterializeError::Expired));
    }

    #[test]
    fn unsupported_renderer_intents_never_leave_behavior() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        ready(&mut core, 1);
        core.submit(
            proposal(1, "walk", 1000),
            seed("walk", KnownPriority::System, "a", Duration::ZERO),
            now,
        )
        .unwrap();
        assert_eq!(
            core.select_next(now).rejected,
            vec![(ProposalId::from_uuid(id(1)), Rejection::Unsupported)]
        );
    }

    #[test]
    fn recovery_uses_new_epoch_without_replaying_materialized_intents() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        ready(&mut core, 1);
        core.submit(
            proposal(1, "idle", 5000),
            seed("idle", KnownPriority::System, "a", Duration::ZERO),
            now,
        )
        .unwrap();
        let selected = core.select_next(now).selected.unwrap();
        let old = selected
            .materialize(
                now,
                Epoch::new(1),
                || IntentId::from_uuid(id(3)),
                || GroupId::from_uuid(id(4)),
                |_| Ok::<_, ()>(Seq::new(1)),
            )
            .unwrap();
        core.handle_event(BehaviorEvent::Offline);
        core.handle_event(BehaviorEvent::Handshaking(Epoch::new(2)));
        assert!(core.select_next(now).selected.is_none());
        let recovery = core.handle_event(BehaviorEvent::Ready {
            epoch: Epoch::new(2),
            capabilities: RendererCapabilities {
                bodies: vec!["idle".into()],
                expressions: vec!["neutral".into()],
                hit_test_modes: vec!["alpha".into()],
            },
        });
        assert_eq!(recovery.proposals.len(), 1);
        assert_eq!(
            recovery.proposals[0].actions[0].payload,
            IntentPayload::SetExpression {
                expression: "neutral".into()
            }
        );
        assert_eq!(old[0].epoch, Epoch::new(1));
    }

    #[test]
    fn queued_proposals_are_cleared_on_offline_and_new_handshake() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        ready(&mut core, 1);
        core.submit(
            proposal(1, "idle", 5_000),
            seed("idle", KnownPriority::Reactive, "old", Duration::ZERO),
            now,
        )
        .unwrap();
        core.handle_event(BehaviorEvent::Offline);
        ready(&mut core, 2);
        assert!(core.select_next(now).selected.is_none());

        core.submit(
            proposal(2, "idle", 5_000),
            seed("idle", KnownPriority::Reactive, "handshake", Duration::ZERO),
            now,
        )
        .unwrap();
        core.handle_event(BehaviorEvent::Handshaking(Epoch::new(3)));
        ready(&mut core, 3);
        assert!(core.select_next(now).selected.is_none());
    }

    #[test]
    fn higher_priority_waits_for_active_intent_then_wins_serial_dispatch_queue() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        ready(&mut core, 1);
        core.submit(
            proposal(1, "idle", 5_000),
            seed("idle", KnownPriority::Reactive, "active", Duration::ZERO),
            now,
        )
        .unwrap();
        let active = core.select_next(now).selected.unwrap();
        assert!(active.interruptible);

        core.submit(
            proposal(2, "idle", 5_000),
            seed(
                "idle",
                KnownPriority::Reactive,
                "queued-low",
                Duration::ZERO,
            ),
            now,
        )
        .unwrap();
        core.submit(
            proposal(3, "idle", 5_000),
            seed("idle", KnownPriority::System, "queued-high", Duration::ZERO),
            now,
        )
        .unwrap();

        // The bridge has no cancellation command. The in-flight intent remains the sole active
        // operation until its terminal report/timeout; once free, queued work is prioritized.
        let next = core.select_next(now).selected.unwrap();
        assert_eq!(next.proposal.id, ProposalId::from_uuid(id(3)));
    }

    #[test]
    fn recovery_turns_offline_focus_change_into_a_fresh_neutral_proposal() {
        let mut core = BehaviorCore::new();
        let caps = RendererCapabilities {
            bodies: vec!["idle".into()],
            expressions: vec!["neutral".into(), "happy".into()],
            hit_test_modes: vec!["alpha".into()],
        };
        core.handle_event(BehaviorEvent::Handshaking(Epoch::new(1)));
        core.handle_event(BehaviorEvent::Ready {
            epoch: Epoch::new(1),
            capabilities: caps.clone(),
        });
        assert_eq!(
            core.handle_event(BehaviorEvent::WindowFocusChanged(true))
                .proposals[0]
                .actions[0]
                .payload,
            IntentPayload::SetExpression {
                expression: "happy".into()
            }
        );
        core.handle_event(BehaviorEvent::Offline);
        assert!(core
            .handle_event(BehaviorEvent::WindowFocusChanged(false))
            .proposals
            .is_empty());
        core.handle_event(BehaviorEvent::Handshaking(Epoch::new(2)));
        let resumed = core.handle_event(BehaviorEvent::Ready {
            epoch: Epoch::new(2),
            capabilities: caps,
        });
        assert_eq!(resumed.proposals.len(), 1);
        assert_eq!(
            resumed.proposals[0].actions[0].payload,
            IntentPayload::SetExpression {
                expression: "neutral".into()
            }
        );
    }

    #[test]
    fn ready_and_focus_events_create_only_supported_state_proposals() {
        let mut core = BehaviorCore::new();
        assert!(core
            .handle_event(BehaviorEvent::WindowFocusChanged(true))
            .proposals
            .is_empty());
        let ready_out = core.handle_event(BehaviorEvent::Ready {
            epoch: Epoch::new(1),
            capabilities: RendererCapabilities {
                bodies: vec!["idle".into()],
                expressions: vec!["neutral".into(), "happy".into()],
                hit_test_modes: vec![],
            },
        });
        assert_eq!(ready_out.proposals.len(), 2);
        assert_eq!(ready_out.proposals[0].actions.len(), 2);
        assert_eq!(
            ready_out.proposals[1].actions[0].payload,
            IntentPayload::SetExpression {
                expression: "happy".into()
            }
        );
        let focus = core.handle_event(BehaviorEvent::WindowFocusChanged(true));
        assert!(focus.proposals.is_empty());
        let blur = core.handle_event(BehaviorEvent::WindowFocusChanged(false));
        assert_eq!(
            blur.proposals[0].actions[0].payload,
            IntentPayload::SetExpression {
                expression: "neutral".into()
            }
        );
    }

    #[test]
    fn proposal_becomes_state_intents_with_request_epoch_priority_and_group() {
        let mut core = BehaviorCore::new();
        let now = Instant::now();
        ready(&mut core, 7);
        let p = Proposal {
            id: ProposalId::from_uuid(id(1)),
            request_id: RequestId::from_uuid(id(2)),
            ttl_ms: TtlMs::new(2000),
            actions: vec![
                ProposedAction {
                    channel: Channel::Known(KnownChannel::Body),
                    payload: IntentPayload::SetBody {
                        body: "idle".into(),
                    },
                },
                ProposedAction {
                    channel: Channel::Known(KnownChannel::Expression),
                    payload: IntentPayload::SetExpression {
                        expression: "neutral".into(),
                    },
                },
            ],
        };
        let s = ProposalSeed {
            actions: p.actions.clone(),
            priority: Priority::Known(KnownPriority::System),
            interruptible: false,
            cooldown_key: "x".into(),
            cooldown: Duration::ZERO,
            ttl: Duration::from_secs(2),
        };
        core.submit(p.clone(), s, now).unwrap();
        let winner = core.select_next(now).selected.unwrap();
        let mut seq = 0;
        let intents = winner
            .materialize(
                now + Duration::from_millis(5),
                Epoch::new(7),
                {
                    let mut n = 10;
                    move || {
                        n += 1;
                        IntentId::from_uuid(id(n))
                    }
                },
                || GroupId::from_uuid(id(99)),
                |_| {
                    seq += 1;
                    Ok::<_, ()>(Seq::new(seq))
                },
            )
            .unwrap();
        assert_eq!(intents.len(), 2);
        assert_eq!(intents[0].ttl_ms.get(), 1995);
        assert_eq!(intents[0].kind, IntentKind::State);
        assert_eq!(intents[0].priority, Priority::Known(KnownPriority::System));
        assert!(!intents[0].interruptible);
        assert_eq!(intents[0].epoch, Epoch::new(7));
        assert_eq!(intents[1].seq, Seq::new(2));
        assert_eq!(intents[0].request_id, Some(p.request_id));
        assert_eq!(intents[0].group_id, Some(GroupId::from_uuid(id(99))));
    }

    #[test]
    fn report_is_routed_back_to_originating_proposal() {
        let mut core = BehaviorCore::new();
        let proposal_id = ProposalId::from_uuid(id(1));
        let intent_id = IntentId::from_uuid(id(2));
        let report = IntentReport {
            intent_id,
            epoch: Epoch::new(3),
            state: rarity_core::report::IntentState::Completed,
        };
        core.record_report(proposal_id, report.clone());
        let routed = core.take_reports();
        assert_eq!(
            routed,
            vec![ObservedReport {
                proposal_id,
                report
            }]
        );
        assert!(core.take_reports().is_empty());
    }
}

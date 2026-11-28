//! Handshake contracts for the replaceable renderer process.

use serde::{Deserialize, Serialize};
use ts_rs::TS;

use crate::{ids::Epoch, intent::Intent, version::ProtocolVersion};

/// Capabilities advertised by the renderer at startup.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct RendererCapabilities {
    /// Body clips supported by this renderer.
    pub bodies: Vec<String>,
    /// Facial expressions supported by this renderer.
    pub expressions: Vec<String>,
    /// Hit-testing implementations available in this renderer.
    pub hit_test_modes: Vec<String>,
}

/// Renderer handshake request. Capabilities are descriptive; the host checks
/// the minimum contract before allocating a session.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct RendererHello {
    /// Renderer protocol compatibility version.
    pub protocol_version: ProtocolVersion,
    /// Features available after the character is loaded.
    pub capabilities: RendererCapabilities,
}

/// Authoritative host snapshot for a newly allocated renderer epoch.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct RendererSnapshot {
    /// Fresh session number allocated by the host.
    pub epoch: Epoch,
    /// Latest unexpired state intents to restore before readiness.
    pub state_intents: Vec<Intent>,
}

/// Renderer readiness acknowledgement for the supplied host snapshot.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct RendererReady {
    /// Session whose snapshot has been restored.
    pub epoch: Epoch,
}

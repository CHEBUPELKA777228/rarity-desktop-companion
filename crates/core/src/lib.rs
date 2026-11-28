//! Общие типы данных Rarity: идентификаторы, геометрия, время, ошибки,
//! конверт и версия протокола.
//!
//! Крейт содержит только данные, без бизнес-логики и без зависимости от Tauri
//! (ADR-0002, STRUCTURE.md). Контракт: `docs/contracts/00-common.md`.

#[macro_use]
mod macros;

pub mod envelope;
pub mod error;
pub mod geometry;
pub mod ids;
pub mod intent;
pub mod proposal;
pub mod renderer;
pub mod report;
pub mod schema;
pub mod time;
pub mod version;

//! Точки в трёх системах координат (ADR-0007). Это разные типы, чтобы
//! координаты разных систем нельзя было перепутать.

use serde::{Deserialize, Deserializer, Serialize, Serializer};
use ts_rs::TS;

fn serialize_finite_f32<S: Serializer>(value: &f32, serializer: S) -> Result<S::Ok, S::Error> {
    if !value.is_finite() {
        return Err(serde::ser::Error::custom(
            "non-finite f32 (NaN or infinity) is forbidden",
        ));
    }
    serializer.serialize_f32(*value)
}

fn deserialize_finite_f32<'de, D: Deserializer<'de>>(deserializer: D) -> Result<f32, D::Error> {
    let value = f32::deserialize(deserializer)?;
    if !value.is_finite() {
        return Err(serde::de::Error::custom(
            "non-finite f32 (NaN or infinity) is forbidden",
        ));
    }
    Ok(value)
}

/// Точка на виртуальном рабочем столе Windows, физические пиксели.
/// Возможны отрицательные значения. Ядро и Behavior знают только эту систему.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct ScreenPoint {
    /// Координата X, физические пиксели.
    pub x: i32,
    /// Координата Y, физические пиксели.
    pub y: i32,
}

/// Точка в клиентской области окна WebView, CSS-пиксели.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct WindowPoint {
    /// Координата X, CSS-пиксели.
    #[serde(
        serialize_with = "serialize_finite_f32",
        deserialize_with = "deserialize_finite_f32"
    )]
    pub x: f32,
    /// Координата Y, CSS-пиксели.
    #[serde(
        serialize_with = "serialize_finite_f32",
        deserialize_with = "deserialize_finite_f32"
    )]
    pub y: f32,
}

/// Точка в пространстве персонажа. Начало: якорь «ноги/земля», X вправо,
/// Y вниз, единицы арта при масштабе 1.0.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct LocalPoint {
    /// Координата X, единицы арта.
    #[serde(
        serialize_with = "serialize_finite_f32",
        deserialize_with = "deserialize_finite_f32"
    )]
    pub x: f32,
    /// Координата Y, единицы арта.
    #[serde(
        serialize_with = "serialize_finite_f32",
        deserialize_with = "deserialize_finite_f32"
    )]
    pub y: f32,
}

/// Скорость в системе Screen, физические пиксели в секунду.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize, TS)]
#[ts(export)]
pub struct Velocity {
    /// Скорость по X, пикселей в секунду.
    #[serde(
        serialize_with = "serialize_finite_f32",
        deserialize_with = "deserialize_finite_f32"
    )]
    pub x: f32,
    /// Скорость по Y, пикселей в секунду.
    #[serde(
        serialize_with = "serialize_finite_f32",
        deserialize_with = "deserialize_finite_f32"
    )]
    pub y: f32,
}

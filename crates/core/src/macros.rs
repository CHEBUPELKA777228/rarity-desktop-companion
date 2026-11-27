//! Внутренние макросы для однотипных обёрток. Наружу не экспортируются.

/// Обёртка над UUID, которая в JSON и TypeScript выглядит как строка.
///
/// Генерация новых ID (UUID v4) выполняется потребителем через внедряемый порт,
/// а не внутри `rarity-core`. При десериализации принимается любой корректный UUID.
macro_rules! id_type {
    ($(#[$meta:meta])* $name:ident) => {
        $(#[$meta])*
        #[derive(
            Debug, Clone, Copy, PartialEq, Eq, Hash,
            ::serde::Serialize, ::serde::Deserialize, ::ts_rs::TS
        )]
        #[serde(transparent)]
        #[ts(export, type = "string")]
        pub struct $name(::uuid::Uuid);

        impl $name {
            /// Создаёт идентификатор из готового UUID (детерминированный путь).
            pub const fn from_uuid(uuid: ::uuid::Uuid) -> Self {
                Self(uuid)
            }

            /// Возвращает внутренний UUID.
            pub const fn as_uuid(&self) -> ::uuid::Uuid {
                self.0
            }
        }

        impl ::std::fmt::Display for $name {
            fn fmt(&self, f: &mut ::std::fmt::Formatter<'_>) -> ::std::fmt::Result {
                ::std::write!(f, "{}", self.0)
            }
        }
    };
}

/// Числовая обёртка, которая в JSON и TypeScript выглядит как число.
macro_rules! num_type {
    ($(#[$meta:meta])* $name:ident, $inner:ty) => {
        $(#[$meta])*
        #[derive(
            Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash,
            ::serde::Serialize, ::serde::Deserialize, ::ts_rs::TS
        )]
        #[serde(transparent)]
        #[ts(export, type = "number")]
        pub struct $name($inner);

        impl $name {
            /// Создаёт значение.
            pub const fn new(value: $inner) -> Self {
                Self(value)
            }

            /// Возвращает внутреннее значение.
            pub const fn get(self) -> $inner {
                self.0
            }
        }
    };
}

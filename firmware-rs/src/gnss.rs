//! GNSS (u-blox MAX-M10S) over I2C, using the `ublox` crate for UBX parsing.
//!
//! - `ubx`: adapter (our `Fix` type, NAV-PVT conversion, startup config message)
//! - `driver`: talks to the module over any `embedded_hal::i2c::I2c`
//! - `task`: Embassy task that keeps the module configured and publishes fixes

pub mod driver;
pub mod task;
pub mod ubx;

pub use task::{LATEST_FIX, gnss_task};
pub use ubx::Fix;

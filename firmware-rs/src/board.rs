//! Board support: everything that differs between the two builds.
//!
//! | Cargo feature        | Board             | MCU         | Used for               |
//! |----------------------|-------------------|-------------|------------------------|
//! | `hardware` (default) | NUCLEO-F446ZE     | STM32F446ZE | flashing real hardware |
//! | `emulation`          | STM32F4-Discovery | STM32F407VG | Renode                 |
//!
//! Both board files export the same names (`init()` and the `Gnss*` type
//! aliases), so `main.rs` and the GNSS code are identical for both builds.

use embassy_stm32::Peri;
use embassy_stm32::gpio::AnyPin;

#[cfg(all(feature = "hardware", feature = "emulation"))]
compile_error!("Enable only one of `hardware` or `emulation`. Use `cargo build-emu` for emulation builds.");

#[cfg(not(any(feature = "hardware", feature = "emulation")))]
compile_error!("Enable `hardware` (the default) or `emulation`.");

#[cfg(feature = "hardware")]
mod hardware;
#[cfg(feature = "hardware")]
pub use hardware::*;

#[cfg(feature = "emulation")]
mod emulation;
#[cfg(feature = "emulation")]
pub use emulation::*;

/// What the board hands to the application after `init()`.
pub struct Board {
    /// User LED.
    pub led: Peri<'static, AnyPin>,
    /// Peripherals wired to the MAX-M10S GNSS module.
    pub gnss: GnssPeripherals,
}

/// The I2C bus and pins connected to the GNSS module (address 0x42).
pub struct GnssPeripherals {
    pub i2c: Peri<'static, GnssI2c>,
    pub scl: Peri<'static, GnssScl>,
    pub sda: Peri<'static, GnssSda>,
}

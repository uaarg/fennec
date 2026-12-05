//! STM32F4-Discovery (STM32F407VG) as emulated by Renode (`renode/discovery.repl`).
//!
//! Logs are plain text on USART2 so Renode can show them. Never flash this build.

use embassy_stm32::peripherals;
use embassy_stm32::usart::{Config, UartTx};

use super::{Board, GnssPeripherals};

// GNSS model sits on I2C2 at 0x42 in renode/discovery.repl (same bus number as the hardware build).
// On the F407, I2C2 is SCL = PB10, SDA = PB11.
pub type GnssI2c = peripherals::I2C2;
pub type GnssScl = peripherals::PB10;
pub type GnssSda = peripherals::PB11;

pub fn init() -> Board {
    let p = embassy_stm32::init(Default::default());

    // ASSUMPTION: USART2 TX (PA2) is the emulation log port.
    match UartTx::new_blocking(p.USART2, p.PA2, Config::default()) {
        Ok(tx) => crate::log::init(tx),
        Err(_) => defmt::warn!("log UART config failed"),
    }

    Board {
        led: p.PD12.into(), // LD4, green
        gnss: GnssPeripherals {
            i2c: p.I2C2,
            scl: p.PB10,
            sda: p.PB11,
        },
    }
}

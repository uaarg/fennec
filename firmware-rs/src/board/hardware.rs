//! NUCLEO-F446ZE (STM32F446ZE): the build you flash to real hardware.
//!
//! Pins from Zephyr's `nucleo_f446ze` board definition; check against UM1974.
//! Logs go over defmt/RTT through the ST-LINK (shown by `cargo run`).

use embassy_stm32::peripherals;

use super::{Board, GnssPeripherals};

// GNSS over I2C2, per the hardware team's "UAARG Tracker PCB Components" wiring:
// SCL = PF1 (CN9, D69), SDA = PF0 (CN9, D68), via the breakout's Qwiic I2C.
pub type GnssI2c = peripherals::I2C2;
pub type GnssScl = peripherals::PF1;
pub type GnssSda = peripherals::PF0;

pub fn init() -> Board {
    let p = embassy_stm32::init(Default::default());

    Board {
        led: p.PB0.into(), // LD1, green
        gnss: GnssPeripherals {
            i2c: p.I2C2,
            scl: p.PF1,
            sda: p.PF0,
        },
    }
}

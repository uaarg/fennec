//! Fennec firmware: blinks the board's green user LED and tracks position with the GNSS module.
//!
//! Board-specific setup (chip, pins, logging) lives in `src/board/`, so this
//! file is the same for the hardware and emulation builds.

#![no_std]
#![no_main]

use defmt_rtt as _;
use embassy_executor::Spawner;
use embassy_stm32::Peri;
use embassy_stm32::gpio::{AnyPin, Level, Output, Speed};
use embassy_time::Timer;
use fennec_fw::info;
#[cfg(feature = "hardware")]
use panic_probe as _;

const BLINK_HALF_PERIOD_MS: u64 = 1000;

#[embassy_executor::main]
async fn main(spawner: Spawner) {
    let board = fennec_fw::board::init();

    // Tasks can't be generic, so the pin is passed as AnyPin. The unwrap only
    // fails if the task is already running (its pool size is 1).
    spawner.spawn(led_task(board.led).unwrap());
    spawner.spawn(fennec_fw::gnss::gnss_task(board.gnss).unwrap());
}

#[embassy_executor::task]
async fn led_task(led_pin: Peri<'static, AnyPin>) {
    info!("Fennec blinky starting");
    let mut led = Output::new(led_pin, Level::Low, Speed::Low);
    let mut count: u32 = 0;

    loop {
        led.toggle();
        count = count.wrapping_add(1);
        info!("blink {}", count);
        Timer::after_millis(BLINK_HALF_PERIOD_MS).await;
    }
}

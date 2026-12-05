//! Embassy task: owns the GNSS I2C bus, keeps the module configured, and publishes fixes.

use embassy_stm32::i2c::{Config, I2c};
use embassy_sync::blocking_mutex::raw::CriticalSectionRawMutex;
use embassy_sync::watch::Watch;
use embassy_time::{Duration, Instant, Timer};

use super::driver::{Event, Gnss};
use super::ubx::{Fix, FixError};
use crate::board::GnssPeripherals;
use crate::{info, warn};

/// Latest good fix, for other tasks (radio, logger). Up to 2 receivers.
pub static LATEST_FIX: Watch<CriticalSectionRawMutex, Fix, 2> = Watch::new();

/// How often to read the module. Well under the 1 s epoch so data never piles up.
const POLL_PERIOD_MS: u64 = 100;
/// How long to wait for ACK after sending the configuration.
const ACK_TIMEOUT: Duration = Duration::from_millis(1000);
/// Wait between failed configuration attempts.
const CONFIG_RETRY_DELAY: Duration = Duration::from_millis(1000);
/// No NAV-PVT for this long means the module lost its settings (e.g. brownout) or stopped
/// talking, so the task reconfigures it.
const NAV_PVT_TIMEOUT: Duration = Duration::from_secs(5);

#[embassy_executor::task]
pub async fn gnss_task(p: GnssPeripherals) {
    // Blocking I2C keeps this simple: each transfer is at most 64 bytes (~6 ms at 100 kHz), and
    // the task sleeps between polls so other tasks still run.
    let i2c = I2c::new_blocking(p.i2c, p.scl, p.sda, Config::default());
    let mut gnss = Gnss::new(i2c);

    loop {
        configure(&mut gnss).await;
        track(&mut gnss).await;
        warn!("GNSS: no NAV-PVT for {} s, reconfiguring", NAV_PVT_TIMEOUT.as_secs());
    }
}

/// Sends the configuration until the module ACKs it. Never gives up: GNSS failing must not stop
/// the rest of the firmware, and the module may simply not be powered yet.
async fn configure<I: embedded_hal::i2c::I2c>(gnss: &mut Gnss<I>) {
    let mut attempt: u32 = 0;
    loop {
        attempt += 1;
        if gnss.send_config().is_err() {
            warn!("GNSS: config write failed (attempt {}), is the module connected?", attempt);
            Timer::after(CONFIG_RETRY_DELAY).await;
            continue;
        }

        let deadline = Instant::now() + ACK_TIMEOUT;
        while Instant::now() < deadline {
            Timer::after_millis(POLL_PERIOD_MS).await;
            let mut answer = None;
            let _ = gnss.poll(|event| match event {
                Event::ConfigAccepted => answer = Some(true),
                Event::ConfigRejected => answer = Some(false),
                _ => {}
            });
            match answer {
                Some(true) => {
                    info!("GNSS: configured (attempt {})", attempt);
                    return;
                }
                Some(false) => {
                    warn!("GNSS: config rejected (NAK), attempt {}", attempt);
                    break;
                }
                None => {}
            }
        }
        warn!("GNSS: no config ACK (attempt {})", attempt);
        Timer::after(CONFIG_RETRY_DELAY).await;
    }
}

/// Reads NAV-PVT messages until they stop arriving.
async fn track<I: embedded_hal::i2c::I2c>(gnss: &mut Gnss<I>) {
    let sender = LATEST_FIX.sender();
    let mut last_pvt = Instant::now();

    loop {
        Timer::after_millis(POLL_PERIOD_MS).await;

        let result = gnss.poll(|event| match event {
            Event::Fix(fix) => {
                last_pvt = Instant::now();
                log_fix(&fix);
                sender.send(fix);
            }
            Event::NoFix(why) => {
                last_pvt = Instant::now();
                match why {
                    FixError::NoFix(_) => info!("GNSS: no fix yet"),
                    FixError::FixNotOk => info!("GNSS: fix not trusted yet"),
                }
            }
            Event::Malformed => warn!("GNSS: malformed UBX frame skipped"),
            Event::ConfigAccepted | Event::ConfigRejected => {}
        });
        if result.is_err() {
            warn!("GNSS: I2C read failed");
        }

        if Instant::now() - last_pvt > NAV_PVT_TIMEOUT {
            return;
        }
    }
}

fn log_fix(fix: &Fix) {
    info!(
        "GNSS: fix lat {} lon {} alt {} m acc {} m sats {} speed {} m/s",
        fix.latitude_deg,
        fix.longitude_deg,
        fix.altitude_msl_m,
        fix.horizontal_accuracy_m,
        fix.satellites,
        fix.ground_speed_mps,
    );
}

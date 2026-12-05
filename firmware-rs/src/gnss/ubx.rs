//! Adapter over the `ublox` crate.
//!
//! - [`Fix`]: our own position type, so nothing outside `gnss/` depends on `ublox` types.
//! - `TryFrom<&NavPvtRef>`: turns a UBX-NAV-PVT message into a `Fix`, or says why it can't.
//! - [`build_config`]: the UBX-CFG-VALSET message sent at startup.

use ublox::GnssFixType;
use ublox::cfg_val::CfgVal;
use ublox::nav_pvt::common::{NavPvtFlags, NavPvtValidFlags};
use ublox::nav_pvt::proto33::NavPvtRef;
use ublox::packets::cfg_val::{CfgLayerSet, CfgValSetBuilder};

/// A usable GNSS position.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Fix {
    pub latitude_deg: f64,
    pub longitude_deg: f64,
    /// Height above mean sea level.
    pub altitude_msl_m: f64,
    /// Receiver's own estimate of horizontal position error.
    pub horizontal_accuracy_m: f64,
    pub ground_speed_mps: f32,
    /// Direction of motion, degrees clockwise from north.
    pub heading_deg: f32,
    pub satellites: u8,
    /// `None` if the receiver doesn't have a valid date and time yet.
    pub utc: Option<UtcTime>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct UtcTime {
    pub year: u16,
    pub month: u8,
    pub day: u8,
    pub hour: u8,
    pub minute: u8,
    pub second: u8,
}

/// Why a NAV-PVT message didn't give a usable position.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FixError {
    /// Fix type isn't a 3D position (e.g. still acquiring after a cold start).
    NoFix(GnssFixType),
    /// Fix type says 3D, but the receiver's "gnssFixOK" flag is not set, so it doesn't trust it.
    FixNotOk,
}

impl TryFrom<&NavPvtRef<'_>> for Fix {
    type Error = FixError;

    fn try_from(pvt: &NavPvtRef<'_>) -> Result<Self, Self::Error> {
        match pvt.fix_type() {
            GnssFixType::Fix3D | GnssFixType::GPSPlusDeadReckoning => {}
            other => return Err(FixError::NoFix(other)),
        }
        if !pvt.flags().contains(NavPvtFlags::GPS_FIX_OK) {
            return Err(FixError::FixNotOk);
        }

        let time_valid = pvt
            .valid()
            .contains(NavPvtValidFlags::VALID_DATE | NavPvtValidFlags::VALID_TIME);
        let utc = time_valid.then(|| UtcTime {
            year: pvt.year(),
            month: pvt.month(),
            day: pvt.day(),
            hour: pvt.hour(),
            minute: pvt.min(),
            second: pvt.sec(),
        });

        Ok(Self {
            latitude_deg: pvt.latitude(),
            longitude_deg: pvt.longitude(),
            altitude_msl_m: pvt.height_msl(),
            horizontal_accuracy_m: pvt.horizontal_accuracy(),
            // f32 is plenty for speed/heading and is what the Cortex-M4 FPU handles in hardware.
            ground_speed_mps: pvt.ground_speed_2d() as f32,
            heading_deg: pvt.heading_motion() as f32,
            satellites: pvt.num_satellites(),
            utc,
        })
    }
}

/// Settings sent to the module at startup. They live in RAM on the module, so they're lost on
/// power loss and must be re-sent after every boot or brownout (the task does this).
const CONFIG: [CfgVal; 4] = [
    CfgVal::I2cOutProtUbx(true),
    CfgVal::I2cOutProtNmea(false), // NMEA is on by default (data sheet 5.3); we only parse UBX
    CfgVal::MsgOutUbxNavPvtI2c(1), // one NAV-PVT per navigation epoch
    CfgVal::RateMeas(NAV_PERIOD_MS),
];

/// Navigation epoch period (1 Hz).
pub const NAV_PERIOD_MS: u16 = 1000;

/// Room for the CFG-VALSET frame: 8 bytes framing + 4 header + 4 keys of up to 6 bytes.
pub const CONFIG_MSG_CAPACITY: usize = 64;

/// Builds the UBX-CFG-VALSET message that switches the module's I2C output to UBX NAV-PVT only.
pub fn build_config() -> heapless::Vec<u8, CONFIG_MSG_CAPACITY> {
    let mut msg = heapless::Vec::new();
    CfgValSetBuilder {
        version: 0,
        layers: CfgLayerSet::RAM,
        reserved1: 0,
        cfg_data: &CONFIG,
    }
    .extend_to(&mut msg);
    msg
}

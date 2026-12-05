//! I2C driver for the MAX-M10S, generic over `embedded_hal::i2c::I2c`.
//!
//! u-blox I2C ("DDC") interface, from the u-blox M10 interface description (UBX-20053845):
//! - register 0xFD/0xFE: number of bytes waiting to be read (big-endian u16)
//! - register 0xFF: the output byte stream
//! - writing 2+ bytes sends a message to the module; writing 1 byte only sets the register address
//!
//! The driver doesn't know about time or Embassy, so it can be tested with a fake I2C bus.
//! Timeouts and retries are the task's job.

use embedded_hal::i2c::I2c;
use ublox::packets::cfg_val::CfgValSet;
use ublox::{FixedBuffer, Parser, ParserBuilder, UbxPacket, proto33::PacketRef};

use super::ubx::{self, Fix, FixError};

/// 7-bit I2C address of the module (data sheet 5.3, Table 16).
pub const I2C_ADDRESS: u8 = 0x42;

const REG_BYTES_AVAILABLE: u8 = 0xFD;
const REG_DATA_STREAM: u8 = 0xFF;

/// Bytes read per I2C transfer.
const READ_CHUNK_BYTES: usize = 64;
/// Upper limit per `poll()` so one call can't hold the bus for long.
const MAX_BYTES_PER_POLL: usize = 512;
/// Parser buffer; must hold the largest message we care about (NAV-PVT is 100 bytes).
const PARSER_BUFFER_BYTES: usize = 1024;

/// Something the module told us.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Event {
    Fix(Fix),
    NoFix(FixError),
    /// The module accepted our configuration (ACK-ACK for CFG-VALSET).
    ConfigAccepted,
    /// The module rejected our configuration (ACK-NAK for CFG-VALSET).
    ConfigRejected,
    /// A UBX frame failed to parse (bad checksum, truncated, ...). Harmless; it's skipped.
    Malformed,
}

pub struct Gnss<I> {
    i2c: I,
    parser: Parser<FixedBuffer<PARSER_BUFFER_BYTES>>,
}

impl<I: I2c> Gnss<I> {
    pub fn new(i2c: I) -> Self {
        Self {
            i2c,
            parser: ParserBuilder::new().with_fixed_buffer::<PARSER_BUFFER_BYTES>(),
        }
    }

    /// Sends the startup configuration. The answer arrives later as
    /// `Event::ConfigAccepted` / `Event::ConfigRejected` from `poll()`.
    pub fn send_config(&mut self) -> Result<(), I::Error> {
        self.i2c.write(I2C_ADDRESS, &ubx::build_config())
    }

    /// Number of bytes the module has waiting for us.
    pub fn bytes_available(&mut self) -> Result<u16, I::Error> {
        let mut count = [0u8; 2];
        self.i2c.write_read(I2C_ADDRESS, &[REG_BYTES_AVAILABLE], &mut count)?;
        Ok(u16::from_be_bytes(count))
    }

    /// Reads whatever the module has buffered and reports each message through `on_event`.
    /// Returns the number of bytes read.
    pub fn poll(&mut self, mut on_event: impl FnMut(Event)) -> Result<usize, I::Error> {
        let to_read = usize::from(self.bytes_available()?).min(MAX_BYTES_PER_POLL);
        let mut done = 0;
        let mut chunk = [0u8; READ_CHUNK_BYTES];

        while done < to_read {
            let n = (to_read - done).min(READ_CHUNK_BYTES);
            self.i2c.write_read(I2C_ADDRESS, &[REG_DATA_STREAM], &mut chunk[..n])?;
            self.feed(&chunk[..n], &mut on_event);
            done += n;
        }
        Ok(done)
    }

    fn feed(&mut self, bytes: &[u8], on_event: &mut impl FnMut(Event)) {
        let mut packets = self.parser.consume_ubx(bytes);
        while let Some(result) = packets.next() {
            let event = match result {
                Ok(UbxPacket::Proto33(PacketRef::NavPvt(pvt))) => match Fix::try_from(&pvt) {
                    Ok(fix) => Event::Fix(fix),
                    Err(why) => Event::NoFix(why),
                },
                Ok(UbxPacket::Proto33(PacketRef::AckAck(ack))) if ack.is_ack_for::<CfgValSet>() => {
                    Event::ConfigAccepted
                }
                Ok(UbxPacket::Proto33(PacketRef::AckNak(nak))) if nak.is_nak_for::<CfgValSet>() => {
                    Event::ConfigRejected
                }
                Ok(_) => continue, // other messages: not used yet
                Err(_) => Event::Malformed,
            };
            on_event(event);
        }
    }
}

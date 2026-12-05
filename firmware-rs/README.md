# Fennec firmware (Rust, experimental)

This is an experimental Rust version of the Fennec firmware, developed alongside the team's C/STM32CubeMX firmware in [`../firmware/`](../firmware/). Nothing here touches the C project.

It currently contains a **blinky** (plus the start of a GNSS driver) built in two versions from the same code:

| Version | Board | MCU | Cargo feature | Board file |
|---|---|---|---|---|
| **Hardware** (default) | NUCLEO-F446ZE | STM32F446ZE | `hardware` | `src/board/hardware.rs` |
| **Emulation** | STM32F4-Discovery, in Renode | STM32F407VG | `emulation` | `src/board/emulation.rs` |

Both are dev boards: **neither is the final Fennec MCU**, which the team hasn't chosen yet.

Built with [Embassy](https://embassy.dev) (async HAL and executor), [defmt](https://defmt.ferrous-systems.com) (logging) and [probe-rs](https://probe.rs) (flashing), and emulated with [Renode](https://renode.io).

## Quick start

Run all commands from this folder (`firmware-rs/`).

```bash
# Hardware version, on the NUCLEO-F446ZE (plugged in over USB):
cargo run

# Emulation version, in Renode (no hardware needed):
cargo run-emu

# Automated emulator tests:
cargo build-emu && renode-test renode/tests/firmware.robot renode/tests/gnss_model.robot
```

First time? Do [Setup](#setup) first.

---

## Setup

These steps are for Ubuntu 24.04 (x86_64). You only need to do them once.

### 1. Rust toolchain

Install Rust from <https://rustup.rs> if you don't have it. Then:

```bash
rustup target add thumbv7em-none-eabihf
rustup component add llvm-tools
cargo install probe-rs-tools flip-link cargo-binutils
```

`rust-toolchain.toml` also asks rustup for the target and components automatically, but `cargo install` must be run by hand.

| Tool | What it's for |
|---|---|
| `thumbv7em-none-eabihf` | Compile target for the Cortex-M4F with hardware floating point |
| `probe-rs` | Flashes the board and shows defmt logs (used by `cargo run`) |
| `flip-link` | Linker wrapper that turns stack overflows into a clean crash |
| `cargo-binutils` | `cargo size`, `cargo nm`, `cargo objdump` |

### 2. Board access (hardware only)

Linux needs permission to talk to the board's ST-LINK without `sudo`. Ubuntu's `openocd` package installs udev rules that usually cover this (`sudo apt install openocd`). If `probe-rs list` shows nothing while the board is plugged in, follow the probe-rs [probe setup guide](https://probe.rs/docs/getting-started/probe-setup/).

### 3. Renode (emulation only)

Download `renode_<version>_amd64.deb` from the [Renode releases](https://github.com/renode/renode/releases) and install it:

```bash
sudo apt install ./renode_<version>_amd64.deb
```

The automated tests need some Python packages. Ubuntu 24.04 requires a virtual environment for these:

```bash
python3 -m venv ~/.venvs/renode
~/.venvs/renode/bin/pip install -r /opt/renode/tests/requirements.txt
```

Activate it (`source ~/.venvs/renode/bin/activate`) in any terminal where you run `renode-test`.

### 4. Optional: OpenOCD + GDB

Only needed for the GDB fallback below:

```bash
sudo apt install openocd gdb-multiarch
```

---

## Running on the NUCLEO-F446ZE (hardware version)

1. Plug the board in through the USB port on its **ST-LINK** end (the top section of the board).
2. Check that the probe is detected:
   ```bash
   probe-rs list
   ```
3. Build, flash and watch the logs:
   ```bash
   cargo run
   ```

The green LED (LD1) toggles every second, and the terminal should print something like:

```
0.000000 [INFO ] Fennec blinky starting
0.000061 [INFO ] blink 1
0.100320 [INFO ] GNSS: configured (attempt 1)
1.000000 [INFO ] GNSS: no fix yet
...
31.00000 [INFO ] GNSS: fix lat 53.52... lon -113.52... alt 670 m acc 2.3 m sats 9 speed 0.04 m/s
```

### Testing the GNSS on the real board

1. Wire the SparkFun MAX-M10S breakout as in [Wiring](#wiring-for-your-firmware): Qwiic/I2C to **PF1 (SCL, D69)** and **PF0 (SDA, D68)** on CN9, plus 3V3 and GND.
2. Connect the GNSS antenna and put it near a window, or better, outside. A fix needs open sky.
3. `cargo run`. Within about a second you should see `GNSS: configured (attempt 1)`. If you see `config write failed` or `no config ACK` instead, check the wiring and power (see [Troubleshooting](#troubleshooting)).
4. Wait for a fix: about 30 s from a cold start in good conditions (data sheet §1.2), often longer indoors. Until then you'll see `GNSS: no fix yet` once per second.
5. Power-glitch test: unplug the breakout's power for a moment and reconnect it. Within about 5 s the firmware logs `no NAV-PVT for 5 s, reconfiguring`, then `configured` again.

Ctrl+C stops the log viewer, but the board keeps running. The firmware is stored in flash, so it restarts on its own after a reset or power cycle.

To watch logs from a board that's already running, without reflashing:

```bash
probe-rs attach --chip STM32F446ZE target/thumbv7em-none-eabihf/debug/fennec-fw
```

The ELF must be the same build that's on the board, because log text is decoded from it.

### Board pins (NUCLEO-F446ZE)

| What | Pin | Notes |
|---|---|---|
| Green LED LD1 | PB0 | used by blinky |
| GNSS I2C | **I2C2**: SCL = PF1 (CN9, D69), SDA = PF0 (CN9, D68) | from the hardware team's "UAARG Tracker PCB Components" wiring |
| ST-LINK USB serial port | USART3: TX = PD8, RX = PD9 | |

LED and ST-LINK pins are from Zephyr's `nucleo_f446ze` board definition. Check against ST's UM1974 (Nucleo-144 user manual).

### Release builds

```bash
cargo run --release    # smaller and faster
cargo size             # flash (text + data) and RAM (data + bss) usage
```

---

## Running in Renode

Renode runs the **emulation build**. It's the same firmware, except logs are sent as plain text on USART2 instead of through the debug probe, because Renode can't read defmt's RTT output. Emulation builds go to `target/emulation/` so they're never mixed up with hardware builds.

> **Never flash an emulation build to the real device.**

### Interactive

```bash
cargo run-emu
```

This builds the emulation version and starts Renode with it. A **usart2** window shows the log lines:

```
0.000 INFO Fennec blinky starting
0.000 INFO blink 1
0.100 INFO GNSS: configured (attempt 1)
1.000 INFO GNSS: no fix yet
1.000 INFO blink 2
...
29.000 INFO GNSS: fix lat 53.523199999999996 lon -113.52629999999999 alt 670 m acc 2 m sats 9 speed 0 m/s
```

The emulated module takes 29 s (emulated time) to get a fix, like a real cold start. Type `sysbus.i2c2.gnss ColdStartSeconds 2` in the monitor right away to skip most of that.

Equivalent manual steps:

```bash
cargo build-emu
renode renode/discovery.resc
```

Useful commands in the Renode monitor:

```
(discovery) sysbus.gpioPortD.UserLED State   # green LED: True / False
(discovery) pause
(discovery) start
(discovery) machine Reset
(discovery) quit
```

### Headless (no windows, e.g. over SSH)

```bash
cargo build-emu
renode --console --disable-xwt -e 'mach create "discovery"; machine LoadPlatformDescription @renode/discovery.repl; sysbus LoadELF @target/emulation/thumbv7em-none-eabihf/debug/fennec-fw; sysbus.usart2 CreateFileBackend @/tmp/fennec-uart.txt true; start'
# in another terminal:
tail -f /tmp/fennec-uart.txt
```

### Automated tests

```bash
cargo build-emu
source ~/.venvs/renode/bin/activate
renode-test renode/tests/firmware.robot renode/tests/gnss_model.robot
```

- `firmware.robot` runs the real firmware and checks:
  - the LED blinks (1 s on / 1 s off) and the other LEDs stay off
  - the startup and `blink N` log lines appear with the right timing
  - the GNSS driver configures the module, reports no-fix, then the right fix, and follows position changes and fix loss
  - it **reconfigures the module after a power cycle** (simulated brownout)
  - the LED task keeps running when the GNSS goes silent (unplugged module)
- `gnss_model.robot` checks the emulated GNSS module by itself, with the CPU halted (see [Emulated GNSS](#emulated-gnss-max-m10s)).

A pass ends with `Tests finished successfully :)`. Results are written to `log.html` / `report.html` (git-ignored).

---

## Emulated GNSS (MAX-M10S)

`renode/models/UbloxMaxM10S.cs` emulates the u-blox MAX-M10S on the [SparkFun GNSS Receiver Breakout](https://cdn.sparkfun.com/assets/7/5/9/a/a/MAX-M10S_DataSheet_UBX-20035208.pdf). It's declared in `renode/discovery.repl` as `sysbus.i2c2.gnss`: on **I2C2 at address 0x42**, like the real wiring, with its UART port also wired to USART3. It's present in every Renode run.

The two ports are configured independently, as on the real module. Both start with NMEA output, and the firmware switches the I2C port to UBX NAV-PVT.

### I2C interface (used by the firmware)

| Register | Meaning |
|---|---|
| `0xFD`, `0xFE` | Number of bytes waiting to be read (big-endian `u16`) |
| `0xFF` | Output stream: each read returns the next byte, or `0xFF` if empty |
| write of 1 byte | Sets the register address |
| write of 2+ bytes | A message to the module (e.g. a UBX frame) |

This register map is from the u-blox M10 interface description (UBX-20053845), **not** the data sheet. Verify it there. When NAV-PVT output is enabled on I2C, the model sends one UBX-NAV-PVT (class 0x01, id 0x07, 92-byte payload, same layout as the `ublox` crate's proto33 `NavPvt`) per epoch. It has `gnssFixOK` set and 2 m horizontal accuracy when it has a fix, and fix type 0 before that. Output that the host doesn't read piles up in a 4 KB buffer, then gets dropped with a warning.

### UART interface (USART3)

| | Value | Source |
|---|---|---|
| UART | 9600 baud, 8 data bits, no parity, 1 stop bit, no flow control | data sheet §5.1, §5.3 Table 16 |
| Output | NMEA 4.10: TXT once at boot, then each epoch RMC, VTG, GGA, GSA ×2, GSV, GLL | data sheet §1.4, §5.3 |
| Rate | 1 epoch per second | u-blox interface description (not in the data sheet) |
| Fix | none for the first 29 s (cold start), then a 3D fix | data sheet §1.2 Table 1 |
| Position | 53.5232 N, 113.5263 W, 670 m (University of Alberta) | model default |
| Time | starts at 2026-11-12 18:00:00 UTC at boot | model default |
| Input | UBX frames (see below). NMEA input is ignored | data sheet §5.3 |

Bytes arrive at the real 9600-baud pace (~1 ms per byte), so a full epoch takes about half a second to arrive.

The current firmware doesn't use the UART port. Firmware that does must set USART3 to **9600 baud**: like the real module, the model only delivers bytes when both baud rates match within ±2.5% (data sheet §5.1 Table 15). Otherwise nothing arrives and Renode logs `Baud mismatch: host UART ..., module 9600`.

Example output with a fix (`SetVelocity 1.5 90`):
```
$GNRMC,180002.00,A,5331.39200,N,11331.57664,W,2.916,90.00,121126,,,A,V*2A
$GNVTG,90.00,T,,M,2.916,N,5.400,K,A*17
$GNGGA,180002.00,5331.39200,N,11331.57664,W,1,09,0.90,670.0,M,0.0,M,,*61
$GNGSA,A,3,02,05,12,15,18,,,,,,,,1.35,0.90,1.08,1*0F
$GNGSA,A,3,03,07,11,19,,,,,,,,,1.35,0.90,1.08,3*08
$GPGSV,2,1,05,02,24,074,36,05,45,185,45,12,14,084,46,15,35,195,35,1*68
$GPGSV,2,2,05,18,56,306,44,1*5E
$GAGSV,1,1,04,03,31,111,39,07,59,259,31,11,87,047,43,19,63,343,47,7*7B
$GNGLL,5331.39200,N,11331.57664,W,180002.00,A,A*65
```
Without a fix:
```
$GNRMC,,V,,,,,,,,,,N,V*37
$GNGGA,,,,,,0,00,99.99,,,,,,*56
$GNGLL,,,,,,V,N*7A
```

### UBX commands the model understands

| Message | Behaviour |
|---|---|
| `UBX-CFG-VALSET` (0x06 0x8A) | Replies `ACK-ACK` (0x05 0x01) and applies the keys, or `ACK-NAK` (0x05 0x00) and applies **nothing** if any key or value is unsupported |
| `UBX-MON-VER` poll (0x0A 0x04, empty) | Replies with a version message |
| Any other `CFG` message | `ACK-NAK` |
| Bad checksum | Silently ignored |

Supported `CFG-VALSET` keys (IDs from the u-blox M10 interface description, **not** the data sheet; check them there):

| Key | ID | Effect |
|---|---|---|
| `CFG-RATE-MEAS` | `0x30210001` (U2, ms) | Epoch period, 100–65535 ms |
| `CFG-UART1-BAUDRATE` | `0x40520001` (U4) | 4800–921600; switches after the ACK has been sent |
| `CFG-UART1OUTPROT-UBX` / `-NMEA` | `0x10740001` / `0x10740002` (L) | UBX / NMEA output on UART on/off |
| `CFG-I2COUTPROT-UBX` / `-NMEA` | `0x10720001` / `0x10720002` (L) | UBX / NMEA output on I2C on/off |
| `CFG-MSGOUT-NMEA_ID_{GGA,GLL,GSA,GSV,RMC,VTG}_UART1` | `0x209100BB`, `…CA`, `…C0`, `…C5`, `…AC`, `…B1` (U1) | UART: output every N epochs, 0 = off |
| `CFG-MSGOUT-NMEA_ID_{GGA,GLL,GSA,GSV,RMC,VTG}_I2C` | `0x209100BA`, `…C9`, `…BF`, `…C4`, `…AB`, `…B0` (U1) | I2C: same |
| `CFG-MSGOUT-UBX_NAV_PVT_UART1` / `_I2C` | `0x20910007` / `0x20910006` (U1) | NAV-PVT every N epochs, 0 = off (default) |

All of these IDs match the `ublox` crate's `cfg_val` table. ACKs go back out of the port the command came in on.

Known-good frames, with checksums, are at the top of `renode/tests/gnss_model.robot`. For example, setting a 200 ms rate is `B5 62 06 8A 0A 00 00 01 00 00 01 00 21 30 C8 00 B5 81`, and the reply is `B5 62 05 01 02 00 06 8A 98 C1`.

### Controlling the module from the Renode monitor or a test

```
sysbus.i2c2.gnss ColdStartSeconds 2           # get a fix sooner (default 29)
sysbus.i2c2.gnss SetPosition 53.5 -113.5 700  # lat, lon (degrees, negative = S/W), altitude (m)
sysbus.i2c2.gnss SetVelocity 1.5 90           # m/s and course (degrees); position moves every epoch
sysbus.i2c2.gnss LoseFix                      # no-fix output until RegainFix
sysbus.i2c2.gnss RegainFix
sysbus.i2c2.gnss ColdStart                    # restart acquisition (keeps configuration)
sysbus.i2c2.gnss PowerCycle                   # like a brownout: configuration lost, back to NMEA
sysbus.i2c2.gnss Silent true                  # stop all output (unplugged module)
sysbus.i2c2.gnss CorruptNextSentence          # next NMEA sentence gets a bad checksum
sysbus.i2c2.gnss InjectRaw "garbage\r\n"      # send arbitrary bytes on both ports
sysbus.i2c2.gnss HasFix                       # query state
sysbus.i2c2.gnss I2cBytesAvailable            # bytes waiting on I2C
sysbus.i2c2.gnss I2cNmeaEnabled               # False once the firmware has configured it
sysbus.i2c2.gnss I2cNavPvtRate                # 1 once the firmware has configured it
sysbus.i2c2.gnss MeasurementPeriodMs
```

To watch the module's UART output directly: `showAnalyzer sysbus.i2c2.gnss`. For I2C traffic, `logLevel 0 sysbus.i2c2` logs every transfer.

### Wiring for your firmware

The driver doesn't need to know which board it's on: `fennec_fw::board::init()` returns `board.gnss` with the right I2C peripheral and pins (`board::GnssI2c`, `GnssScl`, `GnssSda`).

| Signal | Hardware: NUCLEO-F446ZE | Emulation: Discovery in Renode |
|---|---|---|
| I2C SCL | I2C2, **PF1** (CN9, D69) | I2C2, PB10 |
| I2C SDA | I2C2, **PF0** (CN9, D68) | I2C2, PB11 |
| Power | 3V3 and GND | n/a |

The hardware pins come from the hardware team's "UAARG Tracker PCB Components" document (GNSS connected over the breakout's Qwiic I2C). Both pin sets compile with Embassy, so they're valid I2C2 pins. I2C runs at 100 kHz, Embassy's default. The data sheet allows up to 400 kHz, but that needs external pull-ups (§5.2). Check SparkFun's hookup guide for whether the breakout's I2C pull-ups are enabled.

To move the GNSS to another I2C bus in emulation, change `@ i2c2 0x42` on the `gnss` entry in `renode/discovery.repl` **and** the `Gnss*` aliases in `src/board/emulation.rs`.

---

## GNSS driver (`src/gnss/`)

| File | Layer | What it does |
|---|---|---|
| `ubx.rs` | adapter | Our own `Fix` type (lat/lon, altitude, accuracy, speed, heading, satellites, UTC), `TryFrom<&NavPvtRef>` for it, and the startup `CFG-VALSET` message |
| `driver.rs` | driver | `Gnss<I: embedded_hal::i2c::I2c>`: sends the config, reads the byte count (0xFD/0xFE) and stream (0xFF), feeds the `ublox` parser, reports `Event`s. No Embassy and no time, so it can be tested with a fake I2C bus. |
| `task.rs` | Embassy task | Owns I2C2. Configures the module (retrying until ACKed), polls every 100 ms, logs fixes, publishes them in `gnss::LATEST_FIX`, and **reconfigures if no NAV-PVT arrives for 5 s** |

The startup configuration (all in the module's RAM, re-sent every boot):

| Key | Value | Why |
|---|---|---|
| `CFG-I2COUTPROT-UBX` | on | We parse UBX |
| `CFG-I2COUTPROT-NMEA` | off | NMEA is on by default (data sheet §5.3); we don't parse it |
| `CFG-MSGOUT-UBX_NAV_PVT_I2C` | 1 | One NAV-PVT per epoch |
| `CFG-RATE-MEAS` | 1000 ms | 1 Hz |

A position is only reported when the fix type is 3D (or GNSS + dead reckoning) **and** the receiver's `gnssFixOK` flag is set. Otherwise the event is `NoFix`. Other tasks can get the newest fix with `gnss::LATEST_FIX.receiver()` (up to 2 receivers), for example a future radio or SD-logging task.

The I2C reads are blocking: at most 64 bytes (~6 ms at 100 kHz) per transfer. The task sleeps between polls, so the LED task and others still run.

---

## Debugging with GDB

### Against the real board (OpenOCD)

Terminal 1:
```bash
openocd -f openocd.cfg
```

Terminal 2:
```bash
gdb-multiarch target/thumbv7em-none-eabihf/debug/fennec-fw
(gdb) target extended-remote :3333
(gdb) load
(gdb) monitor reset halt
(gdb) break main.rs:38          # led.toggle(); check the line number if the file changed
(gdb) continue
```

### Against Renode

While `renode renode/discovery.resc` is running, Renode serves GDB on port 3333. Don't run `load`, because Renode already loaded the firmware:

```bash
gdb-multiarch target/emulation/thumbv7em-none-eabihf/debug/fennec-fw -ex "target remote 127.0.0.1:3333"
```

Debug builds are lightly optimised (`opt-level = 1`), so GDB may show some variables as `<optimized out>` or move a breakpoint by a line. That's normal.

---

## Logging

Use `fennec_fw::info!`, `warn!` and `error!` (in `src/log.rs`), **not** `defmt::info!` directly:

| Build | Command | Logs appear |
|---|---|---|
| Hardware | `cargo build` / `cargo run` | in the `cargo run` terminal (defmt over the debug probe) |
| Emulation | `cargo build-emu` / `cargo run-emu` | as text on USART2 (TX = PA2), shown by Renode |

Format strings must work in both modes. Use plain `{}` with integers, `bool`, `char` and `&str`. defmt-only syntax such as `{=u8}` breaks the emulation build.

The log level is set by `DEFMT_LOG` in `.cargo/config.toml` (default `info`).

---

## Project layout

For a fuller explanation of how the code is organised and how the hardware and emulation versions share it, see [ARCHITECTURE.md](ARCHITECTURE.md).

```
firmware-rs/
├── Cargo.toml            package "fennec-fw": dependencies, features, build profiles
├── Cargo.lock            exact dependency versions (commit this)
├── .cargo/config.toml    target, flash runner, linker flags, build-emu / run-emu
├── rust-toolchain.toml   pinned Rust toolchain
├── openocd.cfg           OpenOCD config for the GDB fallback
├── src/
│   ├── main.rs           the firmware, same for both versions
│   ├── lib.rs            code shared by all firmware binaries
│   ├── log.rs            logging macros (defmt on hardware, UART text in emulation)
│   ├── board.rs          picks the board file by Cargo feature; shared Board struct
│   ├── board/
│   │   ├── hardware.rs   NUCLEO-F446ZE: chip init, LED PB0, GNSS on I2C2 (PF1/PF0)
│   │   └── emulation.rs  Discovery in Renode: chip init, log UART, LED PD12, GNSS on I2C2 (PB10/PB11)
│   ├── gnss.rs           GNSS driver module root
│   └── gnss/             ubx.rs (adapter), driver.rs (I2C driver), task.rs (Embassy task)
└── renode/
    ├── discovery.repl    emulated board: Renode's STM32F4-Discovery + LEDs + GNSS on I2C2
    ├── discovery.resc    interactive Renode script (any ELF via $bin)
    ├── run.sh            cargo runner used by `cargo run-emu`
    ├── models/
    │   └── UbloxMaxM10S.cs   emulated MAX-M10S GNSS module
    └── tests/
        ├── firmware.robot    tests for the firmware in src/main.rs
        └── gnss_model.robot  GNSS model tests
```

### Cargo features

| Feature | Default | Chip | Meaning |
|---|---|---|---|
| `hardware` | yes | STM32F446ZE | NUCLEO-F446ZE. `panic-probe` prints panics over defmt. Flash with `cargo run`. |
| `emulation` | no | STM32F407VG | Discovery in Renode. Text logs and panics on USART2. |

The board feature also selects the Embassy chip feature, so there's no chip in the `embassy-stm32` line of `Cargo.toml`. `cargo build-emu` / `cargo run-emu` switch from `hardware` to `emulation` for you. Enabling both at once fails to compile on purpose (Embassy reports `failed to run custom build command for stm32-metapac`, because two chips are selected).

### Adding another firmware binary

The main firmware is `src/main.rs`; its binary (and ELF) is named `fennec-fw`. For an extra test or experiment image, create `src/bin/<name>.rs` and run it with `cargo run --bin <name>` / `cargo run-emu --bin <name>`. Plain `cargo run` still builds `src/main.rs` (`default-run` in `Cargo.toml`). Copy the top of `main.rs` for the required `#![no_std]`, `#![no_main]` and `use` lines, and call `fennec_fw::board::init()`, which also sets up logging in emulation builds.

---

## Troubleshooting

| Problem | Fix |
|---|---|
| `probe-rs list` shows no probes | Check the USB cable is on the board's ST-LINK end, then see [Board access](#2-board-access-hardware-only). |
| `failed to run custom build command for stm32-metapac` | Both `hardware` and `emulation` are enabled. Use `cargo build` (hardware) or `cargo build-emu` (emulation). |
| `error: linker 'flip-link' not found` | `cargo install flip-link` |
| `can't find crate for 'core'` | `rustup target add thumbv7em-none-eabihf` |
| `duplicate lang item ... panic_impl` | You enabled `emulation` without disabling `hardware`. Use `cargo build-emu`. |
| Renode test fails to find the ELF | Run `cargo build-emu` first. Tests use `target/emulation/...`. |
| No log lines in Renode | Make sure it's an emulation build (`cargo build-emu`) and the code uses `fennec_fw::info!`, not `defmt::info!`. |
| Emulated timing is wrong | `renode/discovery.repl` sets TIM2 to 16 MHz to match the firmware's clock. If you change the clock config, update it. |
| Hardware: `GNSS: config write failed` | The module didn't acknowledge its I2C address. Check SCL = PF1, SDA = PF0, 3V3 and GND, and that the breakout's I2C pull-ups are present. |
| Hardware: `GNSS: no config ACK` repeating | The I2C bus works but no ACK came back. Check the module is powered and not held in reset. |
| Hardware: `GNSS: no fix yet` for minutes | Normal indoors. Move the antenna to a window or outside, and check it's connected. |
| Emulation: GNSS I2C reads hang (`no config ACK` every 2 s) | The emulated CPU must be fast enough for Renode's I2C model. `discovery.repl` sets `PerformanceInMips: 1000`; don't lower it below ~400. Use `logLevel 0 sysbus.i2c2` to see the transfers. |
| No GNSS fix for a long time in Renode | Cold start is 29 s of emulated time by default. Use `sysbus.i2c2.gnss ColdStartSeconds 2`. |

## Known limitations

- The hardware version builds for the NUCLEO-F446ZE but **hasn't been flashed and checked on the board yet**.
- The emulation version runs on a Discovery (STM32F407) model, because Renode has no NUCLEO-F446ZE model. The two chips are close for the UART/GPIO/timers used here, but they're not identical.
- USART2 as the emulation log port is a dev-board assumption. Fennec's real hardware will need a UART that isn't used for GNSS or the radio.
- Renode's STM32F4 model has no SDIO/SDMMC or ADC, so SD logging and battery sensing will need hardware testing (or extra Renode models).
- The GNSS model covers UART and I2C output, NMEA, UBX NAV-PVT and a small set of UBX commands. It does not model power modes, TIMEPULSE/EXTINT/RESET_N pins, I2C clock stretching, or realistic satellite geometry. STM32 RX overrun isn't modelled either.
- The u-blox I2C details (0xFD/0xFE/0xFF registers; 1-byte write = address set, longer writes = messages) are from the u-blox interface description and common driver practice, not the data sheet. **Confirm them on the real module**; the hardware test above does exactly that.
- Renode's STM32F4 I2C model has unrealistically fast byte timing. The `PerformanceInMips: 1000` setting in `discovery.repl` works around it, so emulated I2C timing isn't representative of real hardware.

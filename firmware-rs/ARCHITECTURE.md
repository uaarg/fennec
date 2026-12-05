# Fennec Rust firmware: project structure

This file explains how `firmware-rs/` is organised and why. For how to install, build, flash and run it, see [README.md](README.md).

## The big picture

There is **one Cargo package** (`fennec-fw`), and it builds **two firmware versions** from the same source:

| Version | Cargo feature | Board | MCU | Logs go to | Used for |
|---|---|---|---|---|---|
| Hardware | `hardware` (default) | NUCLEO-F446ZE | STM32F446ZE | defmt over RTT (ST-LINK) | flashing the real board |
| Emulation | `emulation` | STM32F4-Discovery | STM32F407VG | plain text on USART2 | Renode |

Almost all of the code is shared. The parts that differ (which chip, which pins, where logs go) live in a few files, chosen at compile time.

```
                 ┌──────────────────────────────┐
                 │ src/main.rs                  │  same for both versions
                 │ spawns led_task + gnss_task  │
                 └──────────────┬───────────────┘
                                │ uses
        ┌───────────────────────┼───────────────────────┐
        ▼                       ▼                       ▼
 src/gnss/  (shared)       src/log.rs              src/board.rs
 task → driver → ubx       info!/warn!/error!      Board, GnssPeripherals
                           (defmt or UART text)    picks ONE board file:
                                                   ┌──────────┴──────────┐
                                                   ▼                     ▼
                                       board/hardware.rs       board/emulation.rs
                                       (feature "hardware")    (feature "emulation")
```

## Directory layout

```
firmware-rs/
├── Cargo.toml            package, dependencies, the two features, build profiles
├── Cargo.lock            exact dependency versions (commit this)
├── rust-toolchain.toml   Rust version + the thumbv7em-none-eabihf target
├── .cargo/config.toml    default target, flash runner, linker flags, build-emu / run-emu aliases
├── openocd.cfg           OpenOCD config (GDB fallback for the Nucleo)
├── README.md             how to set up, build, flash, emulate, test
├── ARCHITECTURE.md       this file
│
├── src/
│   ├── main.rs           entry point: init the board, spawn tasks
│   ├── lib.rs            the library crate; lists the modules below
│   ├── log.rs            logging macros
│   ├── board.rs          shared board types + picks the board file
│   ├── board/
│   │   ├── hardware.rs   NUCLEO-F446ZE: LED PB0, GNSS on I2C2 (SCL PF1, SDA PF0)
│   │   └── emulation.rs  Discovery: log UART on USART2, LED PD12, GNSS on I2C2 (SCL PB10, SDA PB11)
│   ├── gnss.rs           GNSS module root (re-exports gnss_task, LATEST_FIX, Fix)
│   └── gnss/
│       ├── ubx.rs        UBX ↔ our types: the Fix struct, NAV-PVT conversion, config message
│       ├── driver.rs     talks to the module over I2C (registers 0xFD/0xFF), feeds the UBX parser
│       └── task.rs       Embassy task: configure → track → recover; publishes LATEST_FIX
│
└── renode/               emulation only; never used by the hardware build
    ├── discovery.repl    emulated board: Renode's Discovery + extra LEDs + GNSS model on I2C2
    ├── discovery.resc    interactive Renode script
    ├── run.sh            cargo runner for `cargo run-emu`
    ├── models/
    │   └── UbloxMaxM10S.cs   C# model of the MAX-M10S GNSS (I2C + UART)
    └── tests/
        ├── firmware.robot    tests the firmware running in Renode
        └── gnss_model.robot  tests the GNSS model on its own
```

## How the two versions coexist

Four mechanisms work together.

### 1. Cargo features pick the chip

In `Cargo.toml`:

```toml
[features]
default   = ["hardware"]
hardware  = ["embassy-stm32/stm32f446ze", "dep:panic-probe"]
emulation = ["embassy-stm32/stm32f407vg"]
```

The `embassy-stm32` dependency line names **no chip**. Turning on `hardware` or `emulation` also turns on the matching Embassy chip feature, which decides the register definitions, the peripherals that exist, and the memory layout (`memory-x` generates `memory.x` for that chip). `hardware` also pulls in `panic-probe`, which only makes sense with a debug probe attached.

Because `hardware` is the default, plain `cargo build` / `cargo run` gives the Nucleo version. The emulation version needs `--no-default-features --features emulation`, which the aliases in `.cargo/config.toml` type for you:

```toml
build-emu = ["build", "--no-default-features", "--features", "emulation", "--target-dir", "target/emulation"]
run-emu   = [..., "--config", "target.thumbv7em-none-eabihf.runner = 'renode/run.sh'"]
```

- `--target-dir target/emulation` keeps the two builds' output separate. Without it, switching between them would rebuild everything, and the ELF at `target/thumbv7em-none-eabihf/debug/fennec-fw` could be either version.
- `run-emu` swaps the runner. `cargo run` executes the runner with the ELF path: `probe-rs run` for hardware (flashes the board), `renode/run.sh` for emulation (starts Renode).

Both chips are Cortex-M4F, so both use the same target, `thumbv7em-none-eabihf`.

### 2. `#[cfg(feature = ...)]` picks the board file

`src/board.rs` compiles exactly one of the two board files and re-exports what's in it:

```rust
#[cfg(feature = "hardware")]
mod hardware;
#[cfg(feature = "hardware")]
pub use hardware::*;

#[cfg(feature = "emulation")]
mod emulation;
#[cfg(feature = "emulation")]
pub use emulation::*;
```

`#[cfg(...)]` is conditional compilation, like `#ifdef` in C: the other file isn't just skipped at runtime, it's never compiled. Two `compile_error!` checks stop a build that has both features or neither.

### 3. Both board files have the same "shape"

Each board file provides the same names:

- `fn init() -> Board`: starts the chip (`embassy_stm32::init`), sets up anything board-specific (the emulation build starts the log UART here), and hands out the peripherals.
- `type GnssI2c`, `type GnssScl`, `type GnssSda`: which I2C peripheral and pins the GNSS uses.

`board.rs` defines the `Board` and `GnssPeripherals` structs in terms of those aliases, so the rest of the firmware only ever sees `board.led` and `board.gnss`. That's why `main.rs` and everything in `src/gnss/` contain no `cfg` at all: they can't tell which board they're on. This is the same idea as a HAL or a BSP (board support package) in C.

If the two board files ever stop matching (for example, one forgets `GnssSda`), the build that uses it fails to compile, so mismatches are caught immediately.

### 4. Logging hides the difference in output

`src/log.rs` defines `info!`, `warn!` and `error!`. The code calls the same macro either way:

- **hardware:** forwards to `defmt`, which sends compact binary logs over RTT through the ST-LINK; `probe-rs` decodes them on your PC.
- **emulation:** formats plain text and writes it to USART2, because Renode can show a UART but not RTT. This build also has its own panic handler that prints `PANIC ...` on the UART.

## Where things run in each version

| | Hardware | Emulation |
|---|---|---|
| Build | `cargo build` | `cargo build-emu` |
| Run | `cargo run` → probe-rs flashes the Nucleo | `cargo run-emu` → Renode loads the ELF |
| ELF | `target/thumbv7em-none-eabihf/debug/fennec-fw` | `target/emulation/thumbv7em-none-eabihf/debug/fennec-fw` |
| GNSS | real MAX-M10S breakout on I2C2 | `renode/models/UbloxMaxM10S.cs` at `sysbus.i2c2.gnss` |
| Tests | on the bench | `renode-test renode/tests/*.robot` |

**Never flash the emulation build to real hardware.** It's built for a different chip (STM32F407 instead of STM32F446) and its pins don't match the Nucleo.

## The GNSS code in layers

`src/gnss/` is split so each layer can be read, and changed, on its own:

| File | Knows about | Doesn't know about |
|---|---|---|
| `ubx.rs` | the UBX protocol (via the `ublox` crate), our `Fix` type | I2C, Embassy, timing |
| `driver.rs` | the u-blox I2C registers, the `embedded_hal::i2c::I2c` trait | which chip or pins, timing, retries |
| `task.rs` | Embassy timers, retry and recovery policy, `LATEST_FIX` | register details |

`driver.rs` is generic over the `embedded-hal` I2C trait, not over Embassy's I2C type, so it could be reused on another HAL or tested against a fake I2C bus.

Other parts of the firmware (e.g. a future radio or SD-card task) get positions by subscribing to `gnss::LATEST_FIX`, an `embassy_sync::Watch` that always holds the newest fix. They don't call the driver directly, so a GNSS problem can't block them.

## Adding things

- **A new peripheral** (e.g. the SiK radio UART):
  1. Add its pins as type aliases to *both* board files, plus a field to `Board`.
  2. Hand out the pins in both `init()` functions.
  3. Write the driver and task under `src/` (e.g. `src/radio/`) with no `cfg`.
  4. Spawn the task in `main.rs`.
  5. For emulation, connect something to that peripheral in `renode/discovery.repl`.
- **A new test or experiment program:** create `src/bin/<name>.rs` and run it with `cargo run --bin <name>` (or `cargo run-emu --bin <name>`). It can use everything in `lib.rs`, including `fennec_fw::board::init()`.
- **A third board** (e.g. the final Fennec PCB): add a feature in `Cargo.toml` with its Embassy chip feature, a `src/board/<name>.rs` with the same shape, the matching `cfg` lines in `board.rs`, and update the `compile_error!` checks. Its pins must come from the schematic or `.ioc`, not guesses.

## Files that are on purpose only in one version

- `panic-probe` (dependency): hardware only.
- `renode/`: emulation only; it's not compiled into either build.
- `openocd.cfg`: hardware only.
- The USART2 log UART and the UART panic handler in `log.rs`: emulation only.

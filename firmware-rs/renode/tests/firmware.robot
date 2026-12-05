*** Comments ***
Tests for the firmware in src/main.rs, running on the emulated Discovery with the MAX-M10S model on I2C2.

Run from firmware-rs/: cargo build-emu && renode-test renode/tests/firmware.robot

*** Variables ***
${PLATFORM}         @${CURDIR}/../discovery.repl
${ELF}              @${CURDIR}/../../target/emulation/thumbv7em-none-eabihf/debug/fennec-fw
${LOG_UART}         sysbus.usart2
${GNSS}             sysbus.i2c2.gnss
# Coordinates are f64 and print as e.g. 53.523199999999996, so match loosely.
${FIX_LINE}         ^\\d+\\.\\d{3} INFO GNSS: fix lat 53\\.52\\d* lon -113\\.52\\d* alt 670 m acc 2 m sats 9

*** Keywords ***
Create Discovery Machine
    Execute Command                 mach create "discovery"
    Execute Command                 machine LoadPlatformDescription ${PLATFORM}
    Execute Command                 sysbus LoadELF ${ELF}
    # Shorter cold start than the data sheet's ~29 s so tests stay quick.
    Execute Command                 ${GNSS} ColdStartSeconds 2

Create Machine With Log Tester
    Create Discovery Machine
    Create Terminal Tester          ${LOG_UART}  defaultPauseEmulation=true

*** Test Cases ***
Green LED Should Blink Every Second
    Create Discovery Machine
    Create LED Tester               sysbus.gpioPortD.UserLED
    # BLINK_HALF_PERIOD_MS = 1000: 1 s on, 1 s off (emulated time).
    Assert LED Is Blinking          testDuration=6  onDuration=1  offDuration=1  tolerance=0.2  pauseEmulation=true

Other LEDs Should Stay Off
    Create Discovery Machine
    Create LED Tester               sysbus.gpioPortD.led_orange
    Start Emulation
    Assert LED State                false  timeout=2

Should Print Startup And Blink Logs
    Create Machine With Log Tester
    Wait For Line On Uart           ^\\d+\\.\\d{3} INFO Fennec blinky starting$  treatAsRegex=true
    Wait For Line On Uart           INFO blink 1
    Wait For Line On Uart           INFO blink 2
    # blink 3 comes two half-periods (2 s) after blink 1.
    ${line}=                        Wait For Line On Uart  ^(\\d+)\\.(\\d{3}) INFO blink 3$  treatAsRegex=true
    Should Be Equal As Integers     ${line.Groups[0]}  2

GNSS Should Configure Then Report A Fix
    Create Machine With Log Tester
    Wait For Line On Uart           INFO GNSS: configured (attempt 1)
    Wait For Line On Uart           INFO GNSS: no fix yet
    Wait For Line On Uart           ${FIX_LINE}  treatAsRegex=true
    ${nmea}=                        Execute Command  ${GNSS} I2cNmeaEnabled
    Should Contain                  ${nmea}  False

GNSS Should Follow The Module's Position
    Create Machine With Log Tester
    Wait For Line On Uart           ${FIX_LINE}  treatAsRegex=true
    Execute Command                 ${GNSS} SetPosition 53.5 -113.4 700
    Wait For Line On Uart           INFO GNSS: fix lat 53\\.(5|49)\\d* lon -113\\.(4|39)\\d* alt 700 m  treatAsRegex=true

GNSS Should Report Losing The Fix
    Create Machine With Log Tester
    Wait For Line On Uart           ${FIX_LINE}  treatAsRegex=true
    Execute Command                 ${GNSS} LoseFix
    Wait For Line On Uart           INFO GNSS: no fix yet
    Execute Command                 ${GNSS} RegainFix
    Wait For Line On Uart           ${FIX_LINE}  treatAsRegex=true

GNSS Should Reconfigure After Module Power Cycle
    Create Machine With Log Tester
    Wait For Line On Uart           ${FIX_LINE}  treatAsRegex=true
    # Like a brownout on the module: its RAM settings are lost and it goes back to NMEA output.
    Execute Command                 ${GNSS} PowerCycle
    Wait For Line On Uart           WARN GNSS: no NAV-PVT for 5 s, reconfiguring
    Wait For Line On Uart           INFO GNSS: configured
    Wait For Line On Uart           ${FIX_LINE}  treatAsRegex=true

Firmware Should Keep Running When GNSS Is Silent
    Create Machine With Log Tester
    Wait For Line On Uart           ${FIX_LINE}  treatAsRegex=true
    # Like an unplugged module: nothing comes back, not even the config ACK.
    Execute Command                 ${GNSS} Silent true
    Wait For Line On Uart           WARN GNSS: no NAV-PVT for 5 s, reconfiguring
    Wait For Line On Uart           WARN GNSS: no config ACK
    # The LED task is unaffected by the GNSS failure.
    Wait For Line On Uart           INFO blink
    Wait For Line On Uart           INFO blink

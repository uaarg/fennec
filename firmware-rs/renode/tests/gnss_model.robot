*** Comments ***
Tests for the emulated MAX-M10S model itself (renode/models/UbloxMaxM10S.cs).
They talk to the model directly with the CPU halted, so no firmware is involved.

Run from firmware-rs/: cargo build-emu && renode-test renode/tests/gnss_model.robot

*** Variables ***
${PLATFORM}         @${CURDIR}/../discovery.repl
${ELF}              @${CURDIR}/../../target/emulation/thumbv7em-none-eabihf/debug/fennec-fw
${GNSS}             sysbus.i2c2.gnss

# UBX frames (checksums precomputed)
${VALSET_RATE_200MS}    B5 62 06 8A 0A 00 00 01 00 00 01 00 21 30 C8 00 B5 81
${VALSET_BAD_KEY}       B5 62 06 8A 0A 00 00 01 00 00 01 00 99 30 C8 00 2D 61
${VALSET_GSV_OFF}       B5 62 06 8A 09 00 00 01 00 00 C5 00 91 20 00 10 FD
${VALSET_BAD_CKSUM}     B5 62 06 8A 0A 00 00 01 00 00 01 00 21 30 C8 00 00 00
${MON_VER_POLL}         B5 62 0A 04 00 00 0E 34
${ACK_ACK_VALSET}       B5 62 05 01 02 00 06 8A 98 C1
${ACK_NAK_VALSET}       B5 62 05 00 02 00 06 8A 97 BC

*** Keywords ***
Create Machine With GNSS
    [Arguments]                     ${cold_start_s}=1
    Execute Command                 mach create "discovery"
    Execute Command                 machine LoadPlatformDescription ${PLATFORM}
    # No firmware: these tests drive the model directly, and the real firmware would reconfigure it.
    Execute Command                 sysbus.cpu IsHalted true
    Execute Command                 ${GNSS} ColdStartSeconds ${cold_start_s}

*** Test Cases ***
Should Boot With Banner And No Fix
    Create Machine With GNSS        cold_start_s=30
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true
    Wait For Line On Uart           $GNTXT,01,01,02,u-blox MAX-M10S (Renode emulation)*0E
    Wait For Line On Uart           $GNRMC,,V,,,,,,,,,,N,V*37
    Wait For Line On Uart           $GNGGA,,,,,,0,00,99.99,,,,,,*56
    Wait For Line On Uart           $GNGLL,,,,,,V,N*7A

Should Output Default Sentences In Order At 1 Hz
    Create Machine With GNSS
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true
    # Each wait consumes output up to its match, so these only pass in this order:
    # RMC, VTG, GGA, GSA, GSV, GLL within one epoch, then the next epoch 1 s later.
    Wait For Line On Uart           ^\\$GNRMC,180002\\.00,A,  treatAsRegex=true
    Wait For Line On Uart           ^\\$GNVTG,  treatAsRegex=true
    Wait For Line On Uart           ^\\$GNGGA,180002\\.00,  treatAsRegex=true
    Wait For Line On Uart           ^\\$GNGSA,A,3,  treatAsRegex=true
    Wait For Line On Uart           ^\\$GPGSV,  treatAsRegex=true
    Wait For Line On Uart           ^\\$GNGLL,.*,180002\\.00,A,A\\*  treatAsRegex=true
    Wait For Line On Uart           ^\\$GNRMC,180003\\.00,A,  treatAsRegex=true

Should Report Configured Position
    Create Machine With GNSS
    Execute Command                 ${GNSS} SetPosition 53.5 -113.5 700
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true
    Wait For Line On Uart           ,5330.00000,N,11330.00000,W,1,09,0.90,700.0,M,

Should Move With Configured Velocity
    Create Machine With GNSS
    Execute Command                 ${GNSS} SetPosition 0 0 0
    Execute Command                 ${GNSS} SetVelocity 1.852 0
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true
    # 1.852 m/s = 3.6 knots; heading north moves latitude only.
    Wait For Line On Uart           $GNVTG,0.00,T,,M,3.600,N,6.667,K,A
    Wait For Line On Uart           ^\\$GNGGA,[0-9.]+,0000\\.00[0-9]{3},N,00000\\.00000,E,  treatAsRegex=true

Should Lose And Regain Fix
    Create Machine With GNSS
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true
    Wait For Line On Uart           ,1,09,0.90,
    Execute Command                 ${GNSS} LoseFix
    Wait For Line On Uart           $GNGGA,,,,,,0,00,99.99,,,,,,*56
    Execute Command                 ${GNSS} RegainFix
    Wait For Line On Uart           ,1,09,0.90,

Should Stay Quiet When Silent
    Create Machine With GNSS
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true
    Wait For Line On Uart           $GNGGA
    Execute Command                 ${GNSS} Silent true
    Should Not Be On Uart           $GN  timeout=3

Should ACK Rate Change And Apply It
    Create Machine With GNSS
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true  binaryMode=true
    Execute Command                 ${GNSS} SendFromHost "${VALSET_RATE_200MS}"
    Wait For Bytes On Uart          ${ACK_ACK_VALSET}
    ${period}=                      Execute Command  ${GNSS} MeasurementPeriodMs
    Should Be Equal As Integers     ${period}  200

Should NAK Unknown Configuration Key
    Create Machine With GNSS
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true  binaryMode=true
    Execute Command                 ${GNSS} SendFromHost "${VALSET_BAD_KEY}"
    Wait For Bytes On Uart          ${ACK_NAK_VALSET}
    ${period}=                      Execute Command  ${GNSS} MeasurementPeriodMs
    Should Be Equal As Integers     ${period}  1000

Should Ignore UBX Frame With Bad Checksum
    Create Machine With GNSS
    Execute Command                 ${GNSS} SendFromHost "${VALSET_BAD_CKSUM}"
    Execute Command                 emulation RunFor "1"
    ${period}=                      Execute Command  ${GNSS} MeasurementPeriodMs
    Should Be Equal As Integers     ${period}  1000

Should Disable GSV Output
    Create Machine With GNSS
    Execute Command                 ${GNSS} SendFromHost "${VALSET_GSV_OFF}"
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true
    Wait For Line On Uart           $GNGGA
    Should Not Be On Uart           GSV,  timeout=3

Should Answer MON-VER Poll
    Create Machine With GNSS
    Create Terminal Tester          ${GNSS}  defaultPauseEmulation=true  binaryMode=true
    Execute Command                 ${GNSS} SendFromHost "${MON_VER_POLL}"
    # 0x28 = 40-byte payload: 30-char SW version + 10-char HW version
    Wait For Bytes On Uart          B5 62 0A 04 28 00

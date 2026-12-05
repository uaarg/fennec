//
// Emulated u-blox MAX-M10S GNSS module with UART and I2C interfaces.
//
// Defaults follow the MAX-M10S data sheet (UBX-20035208 R02):
//   - UART 9600 baud, 8N1, no flow control        (sec. 5.1, 5.3 Table 16)
//   - I2C address 0x42                            (sec. 5.3 Table 16)
//   - Both ports: NMEA 4.10 out (GGA GLL GSA GSV RMC VTG TXT), NMEA + UBX in (sec. 1.4, 5.3)
//   - Cold start ~29 s, GPS + Galileo             (sec. 1.2 Table 1)
//
// Not from the data sheet (from the u-blox M10 interface description / the `ublox` Rust crate;
// verify against UBX-20053845 before relying on them): 1 Hz default nav rate, configuration key
// IDs, NMEA field layout, NAV-PVT layout, and the I2C register map
// (0xFD/0xFE = bytes available, big-endian; 0xFF = data stream; a 1-byte write sets the register
// address, longer writes are messages to the module).
//

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.I2C;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.UART
{
    public class UbloxMaxM10S : IUART, II2CPeripheral
    {
        public UbloxMaxM10S(IMachine machine, IUART uart = null)
        {
            this.machine = machine;

            navTimer = new LimitTimer(machine.ClockSource, 1000, this, "navEpoch", limit: DefaultMeasurementPeriodMs,
                direction: Antmicro.Renode.Time.Direction.Descending, workMode: Antmicro.Renode.Time.WorkMode.Periodic,
                eventEnabled: true);
            navTimer.LimitReached += OnNavEpoch;

            txTimer = new LimitTimer(machine.ClockSource, 1000000, this, "uartTx", limit: 1000,
                direction: Antmicro.Renode.Time.Direction.Descending, workMode: Antmicro.Renode.Time.WorkMode.Periodic,
                eventEnabled: true);
            txTimer.LimitReached += OnTxTick;

            if(uart != null)
            {
                ConnectToHost(uart);
            }
            Reset();
        }

        // ---------------------------------------------------------------- reset

        public void Reset()
        {
            lock(sync)
            {
                navTimer.Reset();
                txTimer.Reset();
                uartQueue.Clear();
                i2cQueue.Clear();
                rxFrames[Port.Uart].Clear();
                rxFrames[Port.I2c].Clear();
                i2cRegister = I2cRegDataStream;
                i2cLatchedCount = 0;
                baudRate = DefaultBaudRate;
                pendingBaudRate = 0;
                measurementPeriodMs = DefaultMeasurementPeriodMs;
                portConfig[Port.Uart] = PortConfig.Defaults();
                portConfig[Port.I2c] = PortConfig.Defaults();
                epochCount = 0;
                fixLost = false;
                corruptNextSentence = false;
                warnedHostNotReady = false;
                warnedBaudMismatch = 0;
                warnedI2cFull = false;
                StartReceiver();
            }
        }

        // Like pulling power: all configuration (which lives in RAM) is lost.
        public void PowerCycle()
        {
            Reset();
        }

        // ---------------------------------------------------------------- IUART

        // Byte from the host MCU (its TX line, our RXD pin).
        public void WriteChar(byte value)
        {
            lock(sync)
            {
                if(!HostLineMatches("receiving"))
                {
                    return;
                }
                HandleInputByte(value, Port.Uart);
            }
        }

        public uint BaudRate => baudRate;
        public Bits StopBits => Bits.One;
        public Parity ParityBit => Parity.None;

        // Bytes on our TXD pin. Terminal testers attached to this model see them unaltered.
        [field: Transient]
        public event Action<byte> CharReceived;

        // ------------------------------------------------------- II2CPeripheral

        // Called by the I2C controller with all bytes of one write transfer.
        public void Write(byte[] data)
        {
            lock(sync)
            {
                if(data.Length == 0)
                {
                    return;
                }
                if(data.Length == 1)
                {
                    i2cRegister = data[0];
                    return;
                }
                foreach(var b in data)
                {
                    HandleInputByte(b, Port.I2c);
                }
            }
        }

        public byte[] Read(int count = 1)
        {
            lock(sync)
            {
                var result = new byte[count];
                for(var i = 0; i < count; i++)
                {
                    result[i] = ReadI2cRegister();
                }
                return result;
            }
        }

        public void FinishTransmission()
        {
        }

        // ---------------------------------------------------- monitor / test API

        public void ConnectToHost(IUART uart)
        {
            host = uart;
            host.CharReceived += WriteChar;
        }

        public double ColdStartSeconds { get; set; } = 29.0;
        public double Latitude { get; set; } = 53.5232;
        public double Longitude { get; set; } = -113.5263;
        public double AltitudeM { get; set; } = 670.0;
        public double SpeedMps { get; set; }
        public double CourseDeg { get; set; }
        public int SatellitesUsed { get; set; } = 9;
        public double Hdop { get; set; } = 0.9;
        public string UtcAtBoot { get; set; } = "2026-11-12T18:00:00Z";

        // Stop all output immediately, like a disconnected or unpowered module.
        public bool Silent
        {
            get => silent;
            set
            {
                lock(sync)
                {
                    silent = value;
                    if(silent)
                    {
                        uartQueue.Clear();
                        i2cQueue.Clear();
                    }
                }
            }
        }

        public bool HasFix
        {
            get
            {
                lock(sync)
                {
                    return ComputeHasFix();
                }
            }
        }

        public uint MeasurementPeriodMs => measurementPeriodMs;

        // Bytes waiting to be read over I2C.
        public int I2cBytesAvailable => i2cQueue.Count;

        public bool I2cNmeaEnabled => portConfig[Port.I2c].Nmea;
        public int I2cNavPvtRate => portConfig[Port.I2c].Rates[NavPvt];

        public void SetPosition(double latitude, double longitude, double altitudeM)
        {
            Latitude = latitude;
            Longitude = longitude;
            AltitudeM = altitudeM;
        }

        public void SetVelocity(double speedMps, double courseDeg)
        {
            SpeedMps = speedMps;
            CourseDeg = courseDeg;
        }

        public void LoseFix()
        {
            fixLost = true;
        }

        public void RegainFix()
        {
            fixLost = false;
        }

        // Restart acquisition (keeps configuration); no fix again for ColdStartSeconds.
        public void ColdStart()
        {
            lock(sync)
            {
                fixLost = false;
                StartReceiver();
            }
        }

        // Send raw text exactly as given on both ports (e.g. garbage). "\r\n" is not added.
        public void InjectRaw(string text)
        {
            lock(sync)
            {
                var bytes = Encoding.ASCII.GetBytes(text.Replace("\\r", "\r").Replace("\\n", "\n"));
                Enqueue(Port.Uart, bytes);
                Enqueue(Port.I2c, bytes);
            }
        }

        // The next NMEA sentence goes out with a wrong checksum.
        public void CorruptNextSentence()
        {
            corruptNextSentence = true;
        }

        // Test helper: feed bytes as if the host sent them over UART, e.g. "B5 62 06 8A ...".
        public void SendFromHost(string hexBytes)
        {
            var bytes = hexBytes.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(h => Convert.ToByte(h, 16));
            lock(sync)
            {
                foreach(var b in bytes)
                {
                    HandleInputByte(b, Port.Uart);
                }
            }
        }

        // -------------------------------------------------------- navigation

        private void StartReceiver()
        {
            receiverStartS = NowS();
            navTimer.Enabled = false;
            navTimer.Limit = measurementPeriodMs;
            navTimer.ResetValue();
            navTimer.Enabled = true;
            var banner = EncodeSentence("GNTXT,01,01,02,u-blox MAX-M10S (Renode emulation)");
            foreach(var port in Ports.Where(p => portConfig[p].Nmea))
            {
                Enqueue(port, banner);
            }
        }

        private bool ComputeHasFix() => !fixLost && NowS() - receiverStartS >= ColdStartSeconds;

        private void OnNavEpoch()
        {
            lock(sync)
            {
                epochCount++;
                var fix = ComputeHasFix();
                if(fix)
                {
                    AdvancePosition(measurementPeriodMs / 1000.0);
                }
                var utc = DateTime.Parse(UtcAtBoot, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)
                    .AddSeconds(NowS());

                var pvtPorts = PortsDue(NavPvt, nmea: false);
                if(pvtPorts.Count > 0)
                {
                    var frame = BuildUbx(UbxClassNav, UbxIdNavPvt, BuildNavPvtPayload(fix, utc));
                    foreach(var port in pvtPorts)
                    {
                        Enqueue(port, frame);
                    }
                }

                foreach(var message in NmeaOrder)
                {
                    var ports = PortsDue(message, nmea: true);
                    if(ports.Count == 0)
                    {
                        continue;
                    }
                    foreach(var sentence in BuildSentences(message, fix, utc))
                    {
                        var bytes = EncodeSentence(sentence);
                        foreach(var port in ports)
                        {
                            Enqueue(port, bytes);
                        }
                    }
                }
            }
        }

        private List<Port> PortsDue(string message, bool nmea)
        {
            return Ports.Where(p =>
            {
                var cfg = portConfig[p];
                var rate = cfg.Rates[message];
                return (nmea ? cfg.Nmea : cfg.Ubx) && rate != 0 && epochCount % (ulong)rate == 0;
            }).ToList();
        }

        private void AdvancePosition(double dtS)
        {
            if(SpeedMps <= 0)
            {
                return;
            }
            var distanceM = SpeedMps * dtS;
            var courseRad = CourseDeg * Math.PI / 180.0;
            Latitude += distanceM * Math.Cos(courseRad) / MetersPerDegreeLatitude;
            Longitude += distanceM * Math.Sin(courseRad) / (MetersPerDegreeLatitude * Math.Cos(Latitude * Math.PI / 180.0));
        }

        // ------------------------------------------------------------ NAV-PVT

        // UBX-NAV-PVT payload, 92 bytes (same layout as the `ublox` crate's proto33 NavPvt).
        private byte[] BuildNavPvtPayload(bool fix, DateTime utc)
        {
            var p = new byte[92];
            var gpsTime = utc.AddSeconds(GpsLeapSeconds);
            var itowMs = (uint)((long)(gpsTime - GpsEpoch).TotalMilliseconds % MsPerWeek);
            PutU4(p, 0, itowMs);
            var courseRad = CourseDeg * Math.PI / 180.0;

            if(fix)
            {
                PutU2(p, 4, (ushort)utc.Year);
                p[6] = (byte)utc.Month;
                p[7] = (byte)utc.Day;
                p[8] = (byte)utc.Hour;
                p[9] = (byte)utc.Minute;
                p[10] = (byte)utc.Second;
                p[11] = 0x07;                                 // validDate | validTime | fullyResolved
                PutU4(p, 12, 30);                             // tAcc, ns
                PutI4(p, 16, utc.Millisecond * 1000000);      // nano
                p[20] = 3;                                    // fixType: 3D
                p[21] = 0x01;                                 // flags: gnssFixOK
                p[23] = (byte)SatellitesUsed;
                PutI4(p, 24, (int)Math.Round(Longitude * 1e7));
                PutI4(p, 28, (int)Math.Round(Latitude * 1e7));
                PutI4(p, 32, (int)Math.Round(AltitudeM * 1000)); // height (ellipsoid; geoid separation 0)
                PutI4(p, 36, (int)Math.Round(AltitudeM * 1000)); // hMSL
                PutU4(p, 40, 2000);                           // hAcc, mm (2 m CEP, Table 1)
                PutU4(p, 44, 3000);                           // vAcc, mm
                PutI4(p, 48, (int)Math.Round(SpeedMps * Math.Cos(courseRad) * 1000)); // velN
                PutI4(p, 52, (int)Math.Round(SpeedMps * Math.Sin(courseRad) * 1000)); // velE
                PutI4(p, 60, (int)Math.Round(SpeedMps * 1000));                       // gSpeed
                PutI4(p, 64, (int)Math.Round(CourseDeg * 1e5));                       // headMot
                PutU4(p, 68, 300);                            // sAcc, mm/s
                PutU4(p, 72, 5000000);                        // headAcc, 1e-5 deg
                PutU2(p, 76, (ushort)Math.Round(Hdop * 1.5 * 100)); // pDOP
            }
            else
            {
                PutU4(p, 12, uint.MaxValue);
                PutU4(p, 40, uint.MaxValue);
                PutU4(p, 44, uint.MaxValue);
                PutU2(p, 76, 9999);
                p[78] = 0x01;                                 // flags3: invalidLlh
            }
            return p;
        }

        // ------------------------------------------------------------ NMEA

        private IEnumerable<string> BuildSentences(string message, bool fix, DateTime utc)
        {
            var time = fix ? utc.ToString("HHmmss.ff", CultureInfo.InvariantCulture) : "";
            var lat = fix ? FormatLatitude(Latitude) : ",";
            var lon = fix ? FormatLongitude(Longitude) : ",";
            var speedKnots = SpeedMps * 1.943844;
            var gps = Enumerable.Range(0, (SatellitesUsed + 1) / 2).Select(i => GpsPrns[i % GpsPrns.Length]).ToArray();
            var gal = Enumerable.Range(0, SatellitesUsed / 2).Select(i => GalileoPrns[i % GalileoPrns.Length]).ToArray();

            switch(message)
            {
            case "RMC":
                yield return fix
                    ? $"GNRMC,{time},A,{lat},{lon},{F(speedKnots, 3)},{F(CourseDeg, 2)},{utc:ddMMyy},,,A,V"
                    : "GNRMC,,V,,,,,,,,,,N,V";
                break;
            case "VTG":
                yield return fix
                    ? $"GNVTG,{F(CourseDeg, 2)},T,,M,{F(speedKnots, 3)},N,{F(SpeedMps * 3.6, 3)},K,A"
                    : "GNVTG,,T,,M,,N,,K,N";
                break;
            case "GGA":
                yield return fix
                    ? $"GNGGA,{time},{lat},{lon},1,{SatellitesUsed:00},{F(Hdop, 2)},{F(AltitudeM, 1)},M,0.0,M,,"
                    : "GNGGA,,,,,,0,00,99.99,,,,,,";
                break;
            case "GSA":
                yield return BuildGsa(fix ? gps : new int[0], fix, 1);
                yield return BuildGsa(fix ? gal : new int[0], fix, 3);
                break;
            case "GSV":
                foreach(var s in BuildGsv("GP", fix ? gps : new int[0], 1))
                {
                    yield return s;
                }
                foreach(var s in BuildGsv("GA", fix ? gal : new int[0], 7))
                {
                    yield return s;
                }
                break;
            case "GLL":
                yield return fix ? $"GNGLL,{lat},{lon},{time},A,A" : "GNGLL,,,,,,V,N";
                break;
            }
        }

        private string BuildGsa(int[] prns, bool fix, int systemId)
        {
            var fields = Enumerable.Range(0, 12).Select(i => i < prns.Length ? prns[i].ToString("00") : "");
            var dop = fix ? $"{F(Hdop * 1.5, 2)},{F(Hdop, 2)},{F(Hdop * 1.2, 2)}" : "99.99,99.99,99.99";
            return $"GNGSA,A,{(fix ? 3 : 1)},{string.Join(",", fields)},{dop},{systemId}";
        }

        private IEnumerable<string> BuildGsv(string talker, int[] prns, int signalId)
        {
            if(prns.Length == 0)
            {
                yield return $"{talker}GSV,1,1,00,{signalId}";
                yield break;
            }
            var total = (prns.Length + 3) / 4;
            for(var n = 0; n < total; n++)
            {
                var sats = prns.Skip(n * 4).Take(4)
                    .Select(p => $"{p:00},{(p * 7) % 80 + 10:00},{(p * 37) % 360:000},{(p * 3) % 20 + 30:00}");
                yield return $"{talker}GSV,{total},{n + 1},{prns.Length:00},{string.Join(",", sats)},{signalId}";
            }
        }

        private byte[] EncodeSentence(string body)
        {
            var checksum = body.Aggregate(0, (acc, c) => acc ^ c);
            if(corruptNextSentence)
            {
                checksum ^= 0xFF;
                corruptNextSentence = false;
            }
            return Encoding.ASCII.GetBytes($"${body}*{checksum:X2}\r\n");
        }

        // ------------------------------------------------------------ output

        private void Enqueue(Port port, byte[] data)
        {
            if(silent)
            {
                return;
            }
            if(port == Port.I2c)
            {
                if(i2cQueue.Count + data.Length > OutputQueueCapacity)
                {
                    if(!warnedI2cFull)
                    {
                        this.Log(LogLevel.Warning, "I2C output buffer full (host not reading?), dropping messages");
                        warnedI2cFull = true;
                    }
                    return;
                }
                warnedI2cFull = false;
                foreach(var b in data)
                {
                    i2cQueue.Enqueue(b);
                }
                return;
            }

            if(uartQueue.Count + data.Length > OutputQueueCapacity)
            {
                this.Log(LogLevel.Warning, "Output exceeds UART bandwidth at {0} baud, dropping a {1}-byte message", baudRate, data.Length);
                return;
            }
            foreach(var b in data)
            {
                uartQueue.Enqueue(b);
            }
            if(!txTimer.Enabled)
            {
                txTimer.Limit = CharTimeUs(baudRate);
                txTimer.ResetValue();
                txTimer.Enabled = true;
            }
        }

        private byte ReadI2cRegister()
        {
            switch(i2cRegister)
            {
            case I2cRegCountHigh:
                i2cLatchedCount = (ushort)Math.Min(i2cQueue.Count, ushort.MaxValue);
                i2cRegister = I2cRegCountLow;
                return (byte)(i2cLatchedCount >> 8);
            case I2cRegCountLow:
                i2cRegister = I2cRegDataStream;
                return (byte)i2cLatchedCount;
            case I2cRegDataStream:
                return i2cQueue.Count > 0 ? i2cQueue.Dequeue() : (byte)0xFF;
            default:
                i2cRegister++;
                return 0x00;
            }
        }

        private void OnTxTick()
        {
            lock(sync)
            {
                if(uartQueue.Count == 0)
                {
                    txTimer.Enabled = false;
                    if(pendingBaudRate != 0)
                    {
                        this.Log(LogLevel.Info, "Baud rate changed {0} -> {1}", baudRate, pendingBaudRate);
                        baudRate = pendingBaudRate;
                        pendingBaudRate = 0;
                    }
                    return;
                }
                var value = uartQueue.Dequeue();
                CharReceived?.Invoke(value);
                if(host != null && HostLineMatches("sending"))
                {
                    host.WriteChar(value);
                }
            }
        }

        // Mimics a real baud mismatch: the other side only gets usable bytes if both ends agree
        // within the data sheet's +/-2.5% RX tolerance (sec. 5.1 Table 15).
        private bool HostLineMatches(string direction)
        {
            if(host == null)
            {
                return true;
            }
            var hostBaud = host.BaudRate;
            if(hostBaud == 0)
            {
                if(!warnedHostNotReady)
                {
                    this.Log(LogLevel.Debug, "Host UART not configured, UART bytes lost while {0}", direction);
                    warnedHostNotReady = true;
                }
                return false;
            }
            if(Math.Abs((double)hostBaud - baudRate) / baudRate > BaudTolerance)
            {
                if(warnedBaudMismatch != hostBaud)
                {
                    this.Log(LogLevel.Warning, "Baud mismatch: host UART {0}, module {1}; bytes lost while {2}", hostBaud, baudRate, direction);
                    warnedBaudMismatch = hostBaud;
                }
                return false;
            }
            return true;
        }

        // -------------------------------------------------------------- UBX in

        private void HandleInputByte(byte value, Port port)
        {
            var rx = rxFrames[port];
            // Resync on the UBX header; NMEA input ($...) is accepted but ignored.
            if(rx.Count == 0 && value != UbxSync1)
            {
                return;
            }
            if(rx.Count == 1 && value != UbxSync2)
            {
                rx.Clear();
                if(value == UbxSync1)
                {
                    rx.Add(value);
                }
                return;
            }
            rx.Add(value);
            if(rx.Count < 6)
            {
                return;
            }
            var length = rx[4] | (rx[5] << 8);
            if(length > MaxUbxPayload)
            {
                rx.Clear();
                return;
            }
            if(rx.Count < 8 + length)
            {
                return;
            }

            var frame = rx.ToArray();
            rx.Clear();
            var (ckA, ckB) = UbxChecksum(frame, 2, 4 + length);
            if(frame[6 + length] != ckA || frame[7 + length] != ckB)
            {
                this.Log(LogLevel.Debug, "UBX frame with bad checksum ignored");
                return;
            }
            HandleUbx(frame[2], frame[3], frame.Skip(6).Take(length).ToArray(), port);
        }

        private void HandleUbx(byte cls, byte id, byte[] payload, Port port)
        {
            if(cls == UbxClassCfg && id == UbxIdCfgValset)
            {
                var accepted = TryApplyValset(payload);
                SendUbx(port, UbxClassAck, accepted ? UbxIdAckAck : UbxIdAckNak, new[] { cls, id });
            }
            else if(cls == UbxClassMon && id == UbxIdMonVer && payload.Length == 0)
            {
                var sw = Encoding.ASCII.GetBytes("ROM SPG 5.00 (Renode)".PadRight(30, '\0'));
                var hw = Encoding.ASCII.GetBytes("EMULATED".PadRight(10, '\0'));
                SendUbx(port, UbxClassMon, UbxIdMonVer, sw.Concat(hw).ToArray());
            }
            else if(cls == UbxClassCfg)
            {
                SendUbx(port, UbxClassAck, UbxIdAckNak, new[] { cls, id });
            }
            else
            {
                this.Log(LogLevel.Debug, "Unsupported UBX message 0x{0:X2} 0x{1:X2} ignored", cls, id);
            }
        }

        // CFG-VALSET is all-or-nothing: one unknown key or bad value rejects the whole message.
        private bool TryApplyValset(byte[] payload)
        {
            if(payload.Length < 4 || payload[0] > 0x01)
            {
                return false;
            }
            var changes = new List<Action>();
            var i = 4;
            while(i < payload.Length)
            {
                if(i + 4 > payload.Length)
                {
                    return false;
                }
                var key = BitConverter.ToUInt32(payload, i);
                i += 4;
                var size = ValueSize(key);
                if(size == 0 || i + size > payload.Length)
                {
                    return false;
                }
                ulong value = 0;
                for(var b = 0; b < size; b++)
                {
                    value |= (ulong)payload[i + b] << (8 * b);
                }
                i += size;

                if(!TryBuildChange(key, value, out var change))
                {
                    this.Log(LogLevel.Warning, "CFG-VALSET rejected: unsupported key 0x{0:X8} or value {1}", key, value);
                    return false;
                }
                changes.Add(change);
            }
            foreach(var change in changes)
            {
                change();
            }
            return true;
        }

        private bool TryBuildChange(uint key, ulong value, out Action change)
        {
            change = null;
            switch(key)
            {
            case KeyRateMeas:
                if(value < MinMeasurementPeriodMs || value > ushort.MaxValue)
                {
                    return false;
                }
                change = () =>
                {
                    measurementPeriodMs = (uint)value;
                    navTimer.Limit = measurementPeriodMs;
                };
                return true;
            case KeyUart1Baudrate:
                if(value < MinBaudRate || value > MaxBaudRate)
                {
                    return false;
                }
                change = () => pendingBaudRate = (uint)value; // applied once the ACK has been sent
                return true;
            case KeyUart1OutProtUbx:
                change = () => portConfig[Port.Uart].Ubx = value != 0;
                return true;
            case KeyUart1OutProtNmea:
                change = () => portConfig[Port.Uart].Nmea = value != 0;
                return true;
            case KeyI2cOutProtUbx:
                change = () => portConfig[Port.I2c].Ubx = value != 0;
                return true;
            case KeyI2cOutProtNmea:
                change = () => portConfig[Port.I2c].Nmea = value != 0;
                return true;
            }
            foreach(var entry in MsgOutKeys)
            {
                if(entry.Value == key)
                {
                    var (port, message) = entry.Key;
                    change = () => portConfig[port].Rates[message] = (int)value;
                    return true;
                }
            }
            return false;
        }

        private void SendUbx(Port port, byte cls, byte id, byte[] payload)
        {
            if(!portConfig[port].Ubx)
            {
                return;
            }
            Enqueue(port, BuildUbx(cls, id, payload));
        }

        private static byte[] BuildUbx(byte cls, byte id, byte[] payload)
        {
            var frame = new List<byte> { UbxSync1, UbxSync2, cls, id, (byte)payload.Length, (byte)(payload.Length >> 8) };
            frame.AddRange(payload);
            var (ckA, ckB) = UbxChecksum(frame.ToArray(), 2, 4 + payload.Length);
            frame.Add(ckA);
            frame.Add(ckB);
            return frame.ToArray();
        }

        // ------------------------------------------------------------ helpers

        private static (byte, byte) UbxChecksum(byte[] data, int start, int count)
        {
            byte a = 0, b = 0;
            for(var i = start; i < start + count; i++)
            {
                a += data[i];
                b += a;
            }
            return (a, b);
        }

        // Key bits 28-30 encode the value size (u-blox configuration interface).
        private static int ValueSize(uint key)
        {
            switch((key >> 28) & 0x7)
            {
            case 1: return 1;
            case 2: return 1;
            case 3: return 2;
            case 4: return 4;
            case 5: return 8;
            default: return 0;
            }
        }

        private static void PutU2(byte[] p, int offset, ushort v) => BitConverter.GetBytes(v).CopyTo(p, offset);
        private static void PutU4(byte[] p, int offset, uint v) => BitConverter.GetBytes(v).CopyTo(p, offset);
        private static void PutI4(byte[] p, int offset, int v) => BitConverter.GetBytes(v).CopyTo(p, offset);

        private static ulong CharTimeUs(uint baud) => Math.Max(1UL, (ulong)(BitsPerChar * 1000000.0 / baud));

        private double NowS() => machine.ElapsedVirtualTime.TimeElapsed.TotalSeconds;

        private static string F(double value, int decimals) => value.ToString("F" + decimals, CultureInfo.InvariantCulture);

        private static string FormatLatitude(double deg)
        {
            var a = Math.Abs(deg);
            var d = (int)a;
            return $"{d:00}{F((a - d) * 60.0, 5).PadLeft(8, '0')},{(deg >= 0 ? "N" : "S")}";
        }

        private static string FormatLongitude(double deg)
        {
            var a = Math.Abs(deg);
            var d = (int)a;
            return $"{d:000}{F((a - d) * 60.0, 5).PadLeft(8, '0')},{(deg >= 0 ? "E" : "W")}";
        }

        private enum Port
        {
            Uart,
            I2c,
        }

        private class PortConfig
        {
            public bool Nmea;
            public bool Ubx;
            public Dictionary<string, int> Rates;

            public static PortConfig Defaults() => new PortConfig
            {
                Nmea = true,
                Ubx = true,
                Rates = new Dictionary<string, int>
                {
                    { "RMC", 1 }, { "VTG", 1 }, { "GGA", 1 }, { "GSA", 1 }, { "GSV", 1 }, { "GLL", 1 },
                    { NavPvt, 0 },
                },
            };
        }

        private IUART host;
        private uint baudRate;
        private uint pendingBaudRate;
        private uint measurementPeriodMs;
        private ulong epochCount;
        private double receiverStartS;
        private bool fixLost;
        private bool silent;
        private bool corruptNextSentence;
        private bool warnedHostNotReady;
        private uint warnedBaudMismatch;
        private bool warnedI2cFull;
        private byte i2cRegister;
        private ushort i2cLatchedCount;

        private readonly IMachine machine;
        private readonly LimitTimer navTimer;
        private readonly LimitTimer txTimer;
        private readonly Queue<byte> uartQueue = new Queue<byte>();
        private readonly Queue<byte> i2cQueue = new Queue<byte>();
        private readonly Dictionary<Port, List<byte>> rxFrames = new Dictionary<Port, List<byte>>
        {
            { Port.Uart, new List<byte>() }, { Port.I2c, new List<byte>() },
        };
        private readonly Dictionary<Port, PortConfig> portConfig = new Dictionary<Port, PortConfig>();
        private readonly object sync = new object();

        private const string NavPvt = "NAV-PVT";
        private const uint DefaultBaudRate = 9600;
        private const uint MinBaudRate = 4800;
        private const uint MaxBaudRate = 921600;
        private const double BaudTolerance = 0.025;
        private const double BitsPerChar = 10; // 8N1: start + 8 data + stop
        private const uint DefaultMeasurementPeriodMs = 1000;
        private const uint MinMeasurementPeriodMs = 100; // 10 Hz max with multiple GNSS (Table 1)
        private const int OutputQueueCapacity = 4096;
        private const int MaxUbxPayload = 1024;
        private const double MetersPerDegreeLatitude = 111320.0;
        private const int GpsLeapSeconds = 18;
        private const long MsPerWeek = 7L * 24 * 3600 * 1000;
        private static readonly DateTime GpsEpoch = new DateTime(1980, 1, 6, 0, 0, 0, DateTimeKind.Utc);

        private const byte I2cRegCountHigh = 0xFD;
        private const byte I2cRegCountLow = 0xFE;
        private const byte I2cRegDataStream = 0xFF;

        private const byte UbxSync1 = 0xB5;
        private const byte UbxSync2 = 0x62;
        private const byte UbxClassNav = 0x01;
        private const byte UbxIdNavPvt = 0x07;
        private const byte UbxClassAck = 0x05;
        private const byte UbxIdAckNak = 0x00;
        private const byte UbxIdAckAck = 0x01;
        private const byte UbxClassCfg = 0x06;
        private const byte UbxIdCfgValset = 0x8A;
        private const byte UbxClassMon = 0x0A;
        private const byte UbxIdMonVer = 0x04;

        private const uint KeyRateMeas = 0x30210001;
        private const uint KeyUart1Baudrate = 0x40520001;
        private const uint KeyUart1OutProtUbx = 0x10740001;
        private const uint KeyUart1OutProtNmea = 0x10740002;
        private const uint KeyI2cOutProtUbx = 0x10720001;
        private const uint KeyI2cOutProtNmea = 0x10720002;

        private static readonly Port[] Ports = { Port.Uart, Port.I2c };
        private static readonly string[] NmeaOrder = { "RMC", "VTG", "GGA", "GSA", "GSV", "GLL" };

        // CFG-MSGOUT keys (IDs cross-checked against the `ublox` crate's cfg_val table).
        private static readonly Dictionary<(Port, string), uint> MsgOutKeys = new Dictionary<(Port, string), uint>
        {
            { (Port.Uart, "GGA"), 0x209100BB }, { (Port.Uart, "GLL"), 0x209100CA }, { (Port.Uart, "GSA"), 0x209100C0 },
            { (Port.Uart, "GSV"), 0x209100C5 }, { (Port.Uart, "RMC"), 0x209100AC }, { (Port.Uart, "VTG"), 0x209100B1 },
            { (Port.Uart, NavPvt), 0x20910007 },
            { (Port.I2c, "GGA"), 0x209100BA }, { (Port.I2c, "GLL"), 0x209100C9 }, { (Port.I2c, "GSA"), 0x209100BF },
            { (Port.I2c, "GSV"), 0x209100C4 }, { (Port.I2c, "RMC"), 0x209100AB }, { (Port.I2c, "VTG"), 0x209100B0 },
            { (Port.I2c, NavPvt), 0x20910006 },
        };

        private static readonly int[] GpsPrns = { 2, 5, 12, 15, 18, 21, 25, 29, 31 };
        private static readonly int[] GalileoPrns = { 3, 7, 11, 19, 24, 26, 30, 33 };
    }
}

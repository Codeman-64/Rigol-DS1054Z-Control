// Rigol DS1054Z Control - Ds1000zDriver.cs
// SCPI commands for the Rigol DS1000Z family (DS1054Z, DS1074Z, DS1104Z and variants):
// run control, channel / timebase / trigger / acquire settings, measurements,
// screen-mode and full-memory (RAW) capture, and screenshots.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Rigol_DS1054Z_Control.Instrument
{
    public sealed class Ds1000zDriver
    {
        private readonly ScpiSession _s;
        public ScopeInfo Info { get; }

        /// <summary>The SCPI session this driver talks through (for error-queue checks).</summary>
        public ScpiSession Session => _s;

        /// <summary>The scope's own trace colors: CH1 yellow, CH2 cyan, CH3 magenta, CH4 blue.</summary>
        public static readonly string[] DefaultChannelColors = { "#F7E83B", "#00E5FF", "#FF40C8", "#3B7BFF" };

        /// <summary>Most points one :WAV:DATA? may return in BYTE format (DS1000Z programming guide).</summary>
        public const int MaxRawChunk = 250_000;

        public Ds1000zDriver(ScpiSession session, ScopeInfo info)
        {
            _s = session;
            Info = info;
        }

        private static string F(double v) => v.ToString("G9", CultureInfo.InvariantCulture);
        private static double D(string s) => double.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
        private async Task<double> QD(string q) => D(await _s.QueryAsync(q));
        private async Task<string> QS(string q) => (await _s.QueryAsync(q)).Trim().ToUpperInvariant();
        private async Task<bool> QB(string q) => (await _s.QueryAsync(q)).Trim() is "1" or "ON";

        // ---------- Run control ----------

        public Task RunAsync() => _s.WriteAsync(":RUN");
        public Task StopAsync() => _s.WriteAsync(":STOP");
        public Task SingleAsync() => _s.WriteAsync(":SINGle");
        public Task ForceTriggerAsync() => _s.WriteAsync(":TFORce");
        public Task ClearDisplayAsync() => _s.WriteAsync(":CLEar");

        /// <summary>Runs Auto setup and waits for it to finish (it takes a few seconds).</summary>
        public async Task AutoScaleAsync()
        {
            await _s.WriteAsync(":AUToscale");
            await Task.Delay(1500);
            await _s.QueryAsync("*OPC?", 15000);
        }

        /// <summary>
        /// Trigger status: TD (triggered), WAIT, RUN, AUTO or STOP.
        /// Note: in AUTO sweep this scope answers AUTO even while it is triggering.
        /// </summary>
        public async Task<string> GetTriggerStatusAsync() =>
            // Short timeout: this is also the app's "is the scope still there?" check.
            (await _s.QueryAsync(":TRIGger:STATus?", _s.IsLan ? 3000 : 1500)).Trim().ToUpperInvariant();

        // ---------- Full state read ----------

        /// <summary>Reads every setting the app shows. About 40 queries, so roughly a second over USB.</summary>
        public async Task<ScopeState> ReadStateAsync()
        {
            var st = new ScopeState();
            for (int ch = 1; ch <= Info.Channels; ch++) await ReadChannelAsync(ch, st);
            await ReadTimebaseAsync(st);
            await ReadTriggerAsync(st);
            await ReadAcquireAsync(st);
            return st;
        }

        public async Task ReadChannelAsync(int ch, ScopeState st)
        {
            var c = st.Channels[ch - 1];
            c.On = await QB($":CHANnel{ch}:DISPlay?");
            c.Scale = await QD($":CHANnel{ch}:SCALe?");
            c.Offset = await QD($":CHANnel{ch}:OFFSet?");
            c.Coupling = await QS($":CHANnel{ch}:COUPling?");
            c.BwLimit = (await QS($":CHANnel{ch}:BWLimit?")) != "OFF";
            c.Probe = await QD($":CHANnel{ch}:PROBe?");
            c.Invert = await QB($":CHANnel{ch}:INVert?");
        }

        public async Task ReadTimebaseAsync(ScopeState st)
        {
            st.TimeScale = await QD(":TIMebase:MAIN:SCALe?");
            st.TimeOffset = await QD(":TIMebase:MAIN:OFFSet?");
            st.TimebaseMode = await QS(":TIMebase:MODE?");
            st.SampleRate = await QD(":ACQuire:SRATe?");
        }

        public async Task ReadTriggerAsync(ScopeState st)
        {
            st.TriggerMode = await QS(":TRIGger:MODE?");
            st.TriggerSweep = await QS(":TRIGger:SWEep?");
            st.TriggerCoupling = await QS(":TRIGger:COUPling?");
            if (st.TriggerMode == "EDGE")
            {
                st.TriggerSource = await QS(":TRIGger:EDGe:SOURce?");
                st.TriggerSlope = await QS(":TRIGger:EDGe:SLOPe?");
                st.TriggerLevel = await QD(":TRIGger:EDGe:LEVel?");
            }
        }

        public async Task ReadAcquireAsync(ScopeState st)
        {
            st.AcquireType = await QS(":ACQuire:TYPE?");
            st.Averages = (int)await QD(":ACQuire:AVERages?");
            st.MemoryDepth = NormalizeDepth(await QS(":ACQuire:MDEPth?"));
            st.SampleRate = await QD(":ACQuire:SRATe?");
        }

        /// <summary>Turns a depth reply such as "1.2E+04" into "12000"; "AUTO" stays "AUTO".</summary>
        public static string NormalizeDepth(string reply)
        {
            string r = reply.Trim().ToUpperInvariant();
            return double.TryParse(r, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                ? ((long)Math.Round(d)).ToString(CultureInfo.InvariantCulture)
                : r;
        }

        // ---------- Channel settings ----------

        public Task SetChannelOnAsync(int ch, bool on) => _s.WriteAsync($":CHANnel{ch}:DISPlay {(on ? "ON" : "OFF")}");
        public Task SetChannelScaleAsync(int ch, double voltsPerDiv) => _s.WriteAsync($":CHANnel{ch}:SCALe {F(voltsPerDiv)}");
        public Task SetChannelOffsetAsync(int ch, double volts) => _s.WriteAsync($":CHANnel{ch}:OFFSet {F(volts)}");
        /// <summary>AC, DC or GND.</summary>
        public Task SetChannelCouplingAsync(int ch, string coupling) => _s.WriteAsync($":CHANnel{ch}:COUPling {coupling}");
        /// <summary>20 MHz bandwidth limit on or off.</summary>
        public Task SetChannelBwLimitAsync(int ch, bool on) => _s.WriteAsync($":CHANnel{ch}:BWLimit {(on ? "20M" : "OFF")}");
        public Task SetChannelProbeAsync(int ch, double ratio) => _s.WriteAsync($":CHANnel{ch}:PROBe {F(ratio)}");
        public Task SetChannelInvertAsync(int ch, bool on) => _s.WriteAsync($":CHANnel{ch}:INVert {(on ? "ON" : "OFF")}");

        public async Task<bool> IsChannelOnAsync(int ch) => await QB($":CHANnel{ch}:DISPlay?");
        public Task<double> GetChannelScaleAsync(int ch) => QD($":CHANnel{ch}:SCALe?");

        // ---------- Timebase ----------

        public Task SetTimeScaleAsync(double secondsPerDiv) => _s.WriteAsync($":TIMebase:MAIN:SCALe {F(secondsPerDiv)}");
        public Task SetTimeOffsetAsync(double seconds) => _s.WriteAsync($":TIMebase:MAIN:OFFSet {F(seconds)}");
        public Task<double> GetTimebaseScaleAsync() => QD(":TIMebase:MAIN:SCALe?");

        // ---------- Trigger (edge) ----------

        public Task SetTriggerEdgeModeAsync() => _s.WriteAsync(":TRIGger:MODE EDGE");
        /// <summary>CHAN1-CHAN4 or AC (mains).</summary>
        public Task SetTriggerSourceAsync(string source) => _s.WriteAsync($":TRIGger:EDGe:SOURce {source}");
        /// <summary>POS, NEG or RFAL (either edge).</summary>
        public Task SetTriggerSlopeAsync(string slope) => _s.WriteAsync($":TRIGger:EDGe:SLOPe {slope}");
        public Task SetTriggerLevelAsync(double volts) => _s.WriteAsync($":TRIGger:EDGe:LEVel {F(volts)}");
        /// <summary>AUTO, NORM or SING.</summary>
        public Task SetTriggerSweepAsync(string sweep) => _s.WriteAsync($":TRIGger:SWEep {sweep}");
        /// <summary>AC, DC, LFR (low-frequency reject) or HFR (high-frequency reject).</summary>
        public Task SetTriggerCouplingAsync(string coupling) => _s.WriteAsync($":TRIGger:COUPling {coupling}");

        // ---------- Acquire ----------

        /// <summary>NORM, AVER, PEAK or HRES.</summary>
        public Task SetAcquireTypeAsync(string type) => _s.WriteAsync($":ACQuire:TYPE {type}");
        /// <summary>Number of averages: a power of 2 from 2 to 1024.</summary>
        public Task SetAveragesAsync(int n) => _s.WriteAsync($":ACQuire:AVERages {n}");
        public Task<double> GetSampleRateAsync() => QD(":ACQuire:SRATe?");
        public async Task<string> GetMemoryDepthAsync() => NormalizeDepth(await QS(":ACQuire:MDEPth?"));

        /// <summary>
        /// Sets memory depth: "AUTO" or a number of points. The scope only accepts this while running,
        /// so the scope is put into RUN first. Allowed values depend on how many channels are on
        /// (see <see cref="AllowedDepths"/>).
        /// </summary>
        public async Task SetMemoryDepthAsync(string depth)
        {
            await _s.WriteAsync(":RUN");
            await Task.Delay(200);
            await _s.WriteAsync($":ACQuire:MDEPth {depth}");
        }

        /// <summary>Memory depths the DS1000Z allows for a number of enabled channels (24M only on one channel).</summary>
        public static long[] AllowedDepths(int channelsOn) => channelsOn switch
        {
            <= 1 => new long[] { 12_000, 120_000, 1_200_000, 12_000_000, 24_000_000 },
            2 => new long[] { 6_000, 60_000, 600_000, 6_000_000, 12_000_000 },
            _ => new long[] { 3_000, 30_000, 300_000, 3_000_000, 6_000_000 }
        };

        // ---------- Measurements ----------

        /// <summary>
        /// Asks the scope for one of its built-in measurements, e.g. item "VPP" on channel 1.
        /// Returns null when the scope says the value cannot be measured (it answers 9.9E37).
        /// </summary>
        public async Task<double?> MeasureAsync(string item, int ch)
        {
            // The scope answers 9.9E37, or on this firmware sometimes the text "measure error!",
            // when it cannot measure the item (e.g. an edge too fast for the current timebase).
            string reply = (await _s.QueryAsync($":MEASure:ITEM? {item},CHANnel{ch}")).Trim();
            if (!double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                await SwallowMeasureErrorTailAsync();
                return null;
            }
            return Math.Abs(v) >= 9.0e37 ? null : v;
        }

        /// <summary>
        /// One measurement, followed straight away by an error-queue check, so a measurement that
        /// upsets the scope can be pinned to the exact item. OutOfStep is true when the scope logged
        /// -410/-420 or when the error check got back something that is not an error message
        /// (a stray, late reply); in both cases any stray replies are flushed before returning.
        /// </summary>
        public async Task<(double? Value, bool OutOfStep, string Reply)> MeasureCheckedAsync(string item, int ch)
        {
            string reply = (await _s.QueryAsync($":MEASure:ITEM? {item},CHANnel{ch}")).Trim();
            bool numeric = double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
            if (!numeric) await SwallowMeasureErrorTailAsync();
            string err = (await _s.QueryAsync(":SYSTem:ERRor?")).Trim();

            bool looksLikeError = System.Text.RegularExpressions.Regex.IsMatch(err, @"^[-+]?\d+\s*,");
            bool outOfStep = !looksLikeError || err.StartsWith("-410") || err.StartsWith("-420");
            if (outOfStep)
            {
                await _s.ClearAsync();                 // throw away anything still waiting
                try { await _s.DrainErrorsAsync(); } catch { }
                return (null, true, $"{reply} | error check: {err}");
            }
            if (!err.StartsWith("0") && !err.StartsWith("+0"))
                try { await _s.DrainErrorsAsync(); } catch { }

            if (!double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                return (null, false, reply);
            return (Math.Abs(v) >= 9.0e37 ? null : v, false, reply);
        }

        /// <summary>
        /// Firmware 00.04.04.SP3 answers an unmeasurable item with "measure error!" followed by an
        /// extra blank line. Left unread, that blank line becomes the "answer" to the next question
        /// and every later reply is one place out of step (-410 errors, values in the wrong slots).
        /// This reads and throws it away.
        /// </summary>
        private Task SwallowMeasureErrorTailAsync() => _s.TryReadLineAsync(300);

        // ---------- Waveform capture ----------

        /// <summary>
        /// Captures what is on screen for one channel: 1200 points in NORMal mode.
        /// Works while the scope is running or stopped.
        /// </summary>
        public async Task<Waveform> CaptureScreenAsync(int ch)
        {
            await _s.WriteAsync($":WAVeform:SOURce CHANnel{ch}");
            await _s.WriteAsync(":WAVeform:MODE NORMal");
            await _s.WriteAsync(":WAVeform:FORMat BYTE");
            // A full-memory read leaves START/STOP far along the record; put them back for screen data.
            await _s.WriteAsync(":WAVeform:STARt 1");
            await _s.WriteAsync(":WAVeform:STOP 1200");
            var pre = WavePreamble.Parse(await _s.QueryAsync(":WAVeform:PREamble?"));
            byte[] raw = await _s.QueryBinaryAsync(":WAVeform:DATA?", 5000);
            return Waveform.FromBytes(ch, pre, raw);
        }

        /// <summary>Captures every channel that is switched on. Channels that are off are skipped.</summary>
        public async Task<List<Waveform>> CaptureScreenAllAsync()
        {
            var list = new List<Waveform>();
            for (int ch = 1; ch <= Info.Channels; ch++)
            {
                if (!await IsChannelOnAsync(ch)) continue;
                list.Add(await CaptureScreenAsync(ch));
            }
            return list;
        }

        /// <summary>
        /// Reads a channel's whole acquisition memory (RAW mode), in chunks of up to 250,000 points.
        /// The scope must be stopped; this sends :STOP first. 24 Mpts takes around 96 reads.
        /// Progress reports 0..1. Throws OperationCanceledException if cancelled between chunks.
        /// </summary>
        public async Task<RawCapture> CaptureMemoryAsync(int ch, IProgress<double>? progress, CancellationToken ct)
        {
            await _s.WriteAsync(":STOP");
            await Task.Delay(100);
            await _s.WriteAsync($":WAVeform:SOURce CHANnel{ch}");
            await _s.WriteAsync(":WAVeform:MODE RAW");
            await _s.WriteAsync(":WAVeform:FORMat BYTE");
            await _s.WriteAsync(":WAVeform:STARt 1");
            var pre = WavePreamble.Parse(await _s.QueryAsync(":WAVeform:PREamble?"));
            double timeOffset = await QD(":TIMebase:MAIN:OFFSet?");
            long total = pre.Points;
            if (total <= 0) throw new InvalidOperationException("The scope reports no points in memory for this channel.");

            var data = new byte[total];
            long start = 1;
            try
            {
                while (start <= total)
                {
                    ct.ThrowIfCancellationRequested();
                    long stop = Math.Min(start + MaxRawChunk - 1, total);
                    // Move STOP before START, so START never passes STOP (the scope rejects that).
                    await _s.WriteAsync($":WAVeform:STOP {stop}");
                    await _s.WriteAsync($":WAVeform:STARt {start}");
                    byte[] chunk = await _s.QueryBinaryAsync(":WAVeform:DATA?", 20000);
                    int expected = (int)(stop - start + 1);
                    if (chunk.Length != expected)
                        throw new InvalidOperationException(
                            $"Chunk at point {start:N0}: expected {expected:N0} bytes, got {chunk.Length:N0}.");
                    Buffer.BlockCopy(chunk, 0, data, (int)(start - 1), chunk.Length);
                    start = stop + 1;
                    progress?.Report((double)(start - 1) / total);
                }
            }
            finally
            {
                // Leave the waveform settings ready for screen captures.
                try
                {
                    await _s.WriteAsync(":WAVeform:STARt 1");
                    await _s.WriteAsync(":WAVeform:STOP 1200");
                    await _s.WriteAsync(":WAVeform:MODE NORMal");
                }
                catch { /* connection problem: reported by the caller */ }
            }
            return new RawCapture { Channel = ch, Preamble = pre, Raw = data, CenterTime = timeOffset };
        }

        // ---------- Screenshot ----------

        /// <summary>
        /// Returns the scope's screen as an image file in memory (a BMP on this firmware).
        /// About 1.1 MB, so this takes a moment over USB and longer over LAN.
        /// </summary>
        public Task<byte[]> ScreenshotAsync(IProgress<double>? progress = null) =>
            _s.QueryBinaryAsync(":DISPlay:DATA?", 20000, progress);
    }

    /// <summary>Everything the app's control panels show, as read from the scope.</summary>
    public sealed class ScopeState
    {
        public sealed class ChannelState
        {
            public bool On;
            public double Scale = 1;
            public double Offset;
            public string Coupling = "DC";
            public bool BwLimit;
            public double Probe = 10;
            public bool Invert;
        }

        public ChannelState[] Channels { get; } = { new(), new(), new(), new() };

        public double TimeScale;
        public double TimeOffset;
        public string TimebaseMode = "MAIN";

        public string TriggerMode = "EDGE";
        public string TriggerSource = "CHAN1";
        public string TriggerSlope = "POS";
        public double TriggerLevel;
        public string TriggerSweep = "AUTO";
        public string TriggerCoupling = "DC";

        public string AcquireType = "NORM";
        public int Averages = 2;
        public string MemoryDepth = "AUTO";
        public double SampleRate;

        public int ChannelsOn
        {
            get
            {
                int n = 0;
                foreach (var c in Channels) if (c.On) n++;
                return n;
            }
        }
    }
}

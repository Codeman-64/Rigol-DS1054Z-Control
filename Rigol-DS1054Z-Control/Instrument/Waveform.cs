// Rigol DS1054Z Control - Waveform.cs
// Waveform preamble (scaling) and a captured channel trace in seconds and volts.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Globalization;

namespace Rigol_DS1054Z_Control.Instrument
{
    /// <summary>The ten values returned by :WAVeform:PREamble?.</summary>
    public sealed class WavePreamble
    {
        public int Format { get; init; }       // 0 = BYTE, 1 = WORD, 2 = ASCII
        public int Type { get; init; }         // 0 = NORMal, 1 = MAXimum, 2 = RAW
        public long Points { get; init; }
        public int Count { get; init; }
        public double XIncrement { get; init; }
        public double XOrigin { get; init; }
        public double XReference { get; init; }
        public double YIncrement { get; init; }
        public double YOrigin { get; init; }
        public double YReference { get; init; }

        public static WavePreamble Parse(string reply)
        {
            string[] p = reply.Split(',');
            if (p.Length < 10) throw new FormatException($"Unexpected preamble: '{reply}'");
            double D(int i) => double.Parse(p[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
            return new WavePreamble
            {
                Format = (int)D(0),
                Type = (int)D(1),
                Points = (long)D(2),
                Count = (int)D(3),
                XIncrement = D(4),
                XOrigin = D(5),
                XReference = D(6),
                YIncrement = D(7),
                YOrigin = D(8),
                YReference = D(9)
            };
        }

        /// <summary>Converts one raw BYTE sample to volts.</summary>
        public double ToVolts(byte b) => (b - YOrigin - YReference) * YIncrement;

        /// <summary>Time of sample i (counted from the first sample read) in seconds, relative to the trigger.</summary>
        public double ToSeconds(long i) => (i - XReference) * XIncrement + XOrigin;
    }

    /// <summary>One channel's captured trace.</summary>
    public sealed class Waveform
    {
        public int Channel { get; init; }
        public WavePreamble Preamble { get; init; } = null!;
        public double[] Time { get; init; } = Array.Empty<double>();
        public double[] Volts { get; init; } = Array.Empty<double>();
        public DateTime CapturedAt { get; init; } = DateTime.Now;

        public double SampleRate => Preamble.XIncrement > 0 ? 1.0 / Preamble.XIncrement : 0;

        public static Waveform FromBytes(int channel, WavePreamble pre, byte[] raw, long firstIndex = 0)
        {
            var t = new double[raw.Length];
            var v = new double[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                t[i] = pre.ToSeconds(firstIndex + i);
                v[i] = pre.ToVolts(raw[i]);
            }
            return new Waveform { Channel = channel, Preamble = pre, Time = t, Volts = v };
        }
    }

    /// <summary>
    /// A channel's whole acquisition memory as raw bytes (up to 24 Mpts). Kept as bytes to save memory:
    /// 24 Mpts is 24 MB as bytes, but would be 384 MB as time + volt arrays.
    /// </summary>
    public sealed class RawCapture
    {
        public int Channel { get; init; }
        public WavePreamble Preamble { get; init; } = null!;
        public byte[] Raw { get; init; } = Array.Empty<byte>();
        public DateTime CapturedAt { get; init; } = DateTime.Now;

        public long Length => Raw.LongLength;
        public double SampleRate => Preamble.XIncrement > 0 ? 1.0 / Preamble.XIncrement : 0;
        public double Duration => Length * Preamble.XIncrement;

        /// <summary>
        /// Time at the middle of the record, in seconds from the trigger: the timebase delay
        /// (the DS1000Z keeps the trigger point in the middle of memory, shifted by the delay).
        /// </summary>
        public double CenterTime { get; init; }

        public double VoltsAt(long i) => Preamble.ToVolts(Raw[i]);

        /// <summary>
        /// Time of sample i relative to the trigger. Worked out from the middle of the record rather
        /// than the RAW preamble's X origin, which on this firmware put the trigger at the start.
        /// </summary>
        public double TimeAt(long i) => (i - Length / 2.0) * Preamble.XIncrement + CenterTime;

        /// <summary>Volts = raw * VoltScale + VoltOffset (for plotting the bytes directly).</summary>
        public double VoltScale => Preamble.YIncrement;
        public double VoltOffset => -(Preamble.YOrigin + Preamble.YReference) * Preamble.YIncrement;
    }
}

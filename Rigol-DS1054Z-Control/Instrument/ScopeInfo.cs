// Rigol DS1054Z Control - ScopeInfo.cs
// Model, serial, firmware, bandwidth and channel count, read from *IDN?.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Rigol_DS1054Z_Control.Instrument
{
    public sealed class ScopeInfo
    {
        public string Manufacturer { get; init; } = "";
        public string Model { get; init; } = "";
        public string Serial { get; init; } = "";
        public string Firmware { get; init; } = "";

        /// <summary>Bandwidth in MHz worked out from the model number (DS1054Z = 50, DS1104Z = 100). 0 if unknown.</summary>
        public int BandwidthMHz { get; init; }

        /// <summary>Number of analog channels (4 on the DS1xx4Z, 2 on the DS1xx2Z-E).</summary>
        public int Channels { get; init; } = 4;

        /// <summary>True for the MSO1000Z, which also has 16 digital channels.</summary>
        public bool HasDigital { get; init; }

        /// <summary>Raw *OPT? reply, if the scope answered it. Empty if not.</summary>
        public string OptionsReply { get; set; } = "";

        /// <summary>Options worked out by testing at connect time (e.g. "24M memory").</summary>
        public List<string> DetectedOptions { get; } = new();

        /// <summary>Largest memory depth the scope accepted at connect time, in points. 0 if not tested.</summary>
        public long MaxMemoryDepth { get; set; }

        public bool IsDs1000zFamily { get; init; }

        public string BandwidthText => BandwidthMHz > 0 ? $"{BandwidthMHz} MHz" : "unknown";

        /// <summary>Builds the info from the raw *IDN? reply.</summary>
        public static ScopeInfo Parse(string idn)
        {
            string[] p = idn.Split(',');
            string model = p.Length > 1 ? p[1].Trim() : "";

            // DS1054Z, DS1104Z, DS1074Z-S Plus, DS1202Z-E, MSO1104Z...
            var m = Regex.Match(model, @"^(MSO|DS)1(\d{2})(\d)Z", RegexOptions.IgnoreCase);
            int bw = 0, ch = 4;
            if (m.Success)
            {
                bw = int.Parse(m.Groups[2].Value) * 10;   // "05" -> 50 MHz, "10" -> 100 MHz
                ch = int.Parse(m.Groups[3].Value);
                if (ch != 2 && ch != 4) ch = 4;
            }

            return new ScopeInfo
            {
                Manufacturer = p.Length > 0 ? p[0].Trim() : "",
                Model = model,
                Serial = p.Length > 2 ? p[2].Trim() : "",
                Firmware = p.Length > 3 ? p[3].Trim() : "",
                BandwidthMHz = bw,
                Channels = ch,
                HasDigital = model.StartsWith("MSO", StringComparison.OrdinalIgnoreCase),
                IsDs1000zFamily = m.Success
            };
        }
    }
}

// Rigol DS1054Z Control - AppSettings.cs
// Settings saved between runs, as JSON in %AppData%\Rigol-DS1054Z-Control.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Rigol_DS1054Z_Control.Instrument;

namespace Rigol_DS1054Z_Control.Services
{
    public sealed class AppSettings
    {
        public string LastResource { get; set; } = "";

        /// <summary>Minimum gap between commands, in ms. Raise it if commands start getting lost.</summary>
        public int CommandGapMs { get; set; } = 50;

        /// <summary>Folder for screenshots, waveforms and logs.</summary>
        public string SaveFolder { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Rigol-DS1054Z");

        /// <summary>Channel colors (CH1-CH4) as #RRGGBB. Default: the scope's own trace colors.</summary>
        public string[] ChannelColors { get; set; } = Ds1000zDriver.DefaultChannelColors.ToArray();

        /// <summary>Seconds between captures in Live mode.</summary>
        public double LiveIntervalSeconds { get; set; } = 0.5;

        /// <summary>Window size and position from last time (null = first run).</summary>
        public double? WindowLeft { get; set; }
        public double? WindowTop { get; set; }
        public double? WindowWidth { get; set; }
        public double? WindowHeight { get; set; }
        public bool WindowMaximized { get; set; }

        // ---------- Load / save ----------

        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Rigol-DS1054Z-Control");
        private static readonly string FilePath = Path.Combine(Folder, "settings.json");
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                    if (s != null)
                    {
                        if (s.ChannelColors == null || s.ChannelColors.Length != 4)
                            s.ChannelColors = Ds1000zDriver.DefaultChannelColors.ToArray();
                        if (s.LiveIntervalSeconds < 0.1) s.LiveIntervalSeconds = 0.5;
                        // Older builds saved 20 ms, which the DS1000Z can't always keep up with (-410 errors).
                        if (s.CommandGapMs < 50) s.CommandGapMs = 50;
                        return s;
                    }
                }
            }
            catch { /* damaged file: fall back to defaults */ }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
            }
            catch { /* not critical */ }
        }
    }
}

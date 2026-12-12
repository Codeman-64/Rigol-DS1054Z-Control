// Rigol DS1054Z Control - BenchRegistry.cs
// Lets T. Carter's bench apps see which instruments the others are using, so they never scan,
// probe or connect to an instrument another app already has open. Each running app writes one
// small file while it is connected:  %LOCALAPPDATA%\T.Carter Bench Apps\InUse\<process id>.txt
// A file left behind by an app that crashed is ignored (its process is gone) and tidied up.
// The same file is used in the DS1054Z, DP832 and DG1022Z apps; keep them identical.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Rigol_DS1054Z_Control.Instrument
{
    public static class BenchRegistry
    {
        private sealed record Entry(int Pid, long StartTicks, string App, string Resource, string Serial, string Ip);

        private static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "T.Carter Bench Apps", "InUse");

        private static readonly int MyPid = Environment.ProcessId;
        private static string MyFile => Path.Combine(Folder, $"{MyPid}.txt");

        /// <summary>A readable name for this app, e.g. "Rigol DS1054Z Control".</summary>
        public static string AppName => Process.GetCurrentProcess().ProcessName.Replace('-', ' ');

        /// <summary>The instrument serial number in a USB resource string (USB0::0x1AB1::0x04CE::DS1ZA123::INSTR), or "".</summary>
        public static string SerialFromResource(string resource)
        {
            var p = resource.Split("::");
            return p.Length >= 4 && p[0].StartsWith("USB", StringComparison.OrdinalIgnoreCase) ? p[3].Trim() : "";
        }

        /// <summary>The address in a network resource string (TCPIP0::192.168.1.50::INSTR), or "".</summary>
        public static string HostFromResource(string resource)
        {
            var p = resource.Split("::");
            return p.Length >= 2 && p[0].StartsWith("TCPIP", StringComparison.OrdinalIgnoreCase) ? p[1].Trim() : "";
        }

        /// <summary>The serial number field of an *IDN? reply (maker,model,serial,firmware), or "".</summary>
        public static string SerialFromIdn(string idn)
        {
            var p = idn.Split(',');
            return p.Length >= 3 ? p[2].Trim() : "";
        }

        /// <summary>Records that this app now has the instrument open.</summary>
        public static void Claim(string resource, string serial, string ip)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                long start = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
                File.WriteAllLines(MyFile, new[]
                {
                    $"Pid={MyPid}", $"StartTicks={start}", $"App={AppName}",
                    $"Resource={resource}", $"Serial={serial}", $"Ip={ip}"
                });
            }
            catch { /* the registry is a courtesy: never stop a connection because of it */ }
        }

        /// <summary>Records that this app has let go of its instrument.</summary>
        public static void Release()
        {
            try { if (File.Exists(MyFile)) File.Delete(MyFile); } catch { /* ignore */ }
        }

        /// <summary>
        /// Name of the other app using this instrument, or null if none. Matches on serial number
        /// (USB, or as read from *IDN?) and on network address, so the same instrument is recognised
        /// whether the other app reached it over USB or LAN.
        /// </summary>
        public static string? InUseBy(string resource, string serial = "", string ip = "")
        {
            if (serial.Length == 0) serial = SerialFromResource(resource);
            if (ip.Length == 0) ip = HostFromResource(resource);
            foreach (var e in OtherLiveEntries())
            {
                if (serial.Length > 0 && e.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase)) return e.App;
                if (ip.Length > 0 && e.Ip.Equals(ip, StringComparison.OrdinalIgnoreCase)) return e.App;
                if (e.Resource.Equals(resource, StringComparison.OrdinalIgnoreCase)) return e.App;
            }
            return null;
        }

        /// <summary>Network addresses other bench apps are connected to (directly, or known from the instrument).</summary>
        public static HashSet<string> BusyIps() =>
            OtherLiveEntries().Select(e => e.Ip).Where(ip => ip.Length > 0)
                              .ToHashSet(StringComparer.OrdinalIgnoreCase);

        private static List<Entry> OtherLiveEntries()
        {
            var list = new List<Entry>();
            string[] files;
            try { files = Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.txt") : Array.Empty<string>(); }
            catch { return list; }

            foreach (var f in files)
            {
                Entry? e = Read(f);
                if (e == null || e.Pid == MyPid) continue;
                if (IsAlive(e)) list.Add(e);
                else { try { File.Delete(f); } catch { /* another app may be tidying it too */ } }
            }
            return list;
        }

        private static Entry? Read(string file)
        {
            try
            {
                var d = File.ReadAllLines(file)
                            .Select(l => l.Split('=', 2))
                            .Where(p => p.Length == 2)
                            .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
                return new Entry(int.Parse(d["Pid"]), long.Parse(d["StartTicks"]),
                                 d.GetValueOrDefault("App", "another bench app"),
                                 d.GetValueOrDefault("Resource", ""),
                                 d.GetValueOrDefault("Serial", ""),
                                 d.GetValueOrDefault("Ip", ""));
            }
            catch { return null; }
        }

        /// <summary>True if the app that wrote the entry is still running (same process id AND start time).</summary>
        private static bool IsAlive(Entry e)
        {
            try
            {
                using var p = Process.GetProcessById(e.Pid);
                // Allow a little slack in case the start time is rounded differently.
                return Math.Abs(p.StartTime.ToUniversalTime().Ticks - e.StartTicks) < TimeSpan.TicksPerSecond;
            }
            catch { return false; }
        }
    }
}

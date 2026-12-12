// Rigol DS1054Z Control - ScpiSession.cs
// Thin wrapper around a VISA message-based session (USB or LAN), with binary block reads
// for waveform data and screenshots. Based on the DP832 app's session class.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ivi.Visa;

namespace Rigol_DS1054Z_Control.Instrument
{
    public sealed class ScpiSession : IDisposable
    {
        private IMessageBasedSession? _session;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private DateTime _lastIo = DateTime.MinValue;
        private static DateTime _lastClosed = DateTime.MinValue;

        /// <summary>Minimum wait between closing and reopening a connection, in ms.</summary>
        public const int ReconnectSettleMs = 1000;

        /// <summary>Gap after a setting (write) on a network connection, in ms.</summary>
        public const int LanCommandGapMs = 50;

        private int _afterWriteGapMs = 20;
        private bool _lastWasWrite;

        /// <summary>Minimum gap between commands, in ms.</summary>
        public int CommandGapMs { get; set; } = 20;

        /// <summary>How long to wait for a normal (text) reply, in ms.</summary>
        public int TimeoutMs { get; set; } = 3000;

        public bool IsOpen => _session != null;
        public string ResourceName { get; private set; } = "";
        public bool IsLan => ResourceName.StartsWith("TCPIP", StringComparison.OrdinalIgnoreCase);

        /// <summary>Lists USB and LAN instruments that VISA can see.</summary>
        public static List<string> FindInstruments()
        {
            var found = new List<string>();
            foreach (var pattern in new[] { "USB?*INSTR", "TCPIP?*INSTR" })
            {
                try { found.AddRange(GlobalResourceManager.Find(pattern)); }
                catch (Exception) { /* nothing found on this bus - not an error */ }
            }
            return found.Distinct().ToList();
        }

        /// <summary>
        /// Finds instruments on the local network. VISA itself only lists network instruments
        /// that were added by hand, so this checks every address in this PC's subnet(s) for an
        /// open LXI / VXI-11 port (111), skipping instruments other bench apps are using, then confirms each candidate
        /// by asking *IDN? over VISA. Returns resource strings with the instrument's reply.
        /// </summary>
        public static async Task<List<(string Resource, string Idn)>> FindLanInstrumentsAsync(int timeoutMs = 400)
        {
            var targets = new HashSet<IPAddress>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;          // no DHCP address on this adapter
                    for (int host = 1; host <= 254; host++)            // scan the /24 this PC is on
                    {
                        if (host == b[3]) continue;
                        targets.Add(new IPAddress(new[] { b[0], b[1], b[2], (byte)host }));
                    }
                }
            }

            // Leave alone any instrument another bench app is connected to.
            var busy = BenchRegistry.BusyIps();
            targets.RemoveWhere(ip => busy.Contains(ip.ToString()));

            // Step 1: which addresses have port 111 open?
            var candidates = new List<IPAddress>();
            var portChecks = targets.Select(async ip =>
            {
                foreach (int port in new[] { 111 })   // portmapper only: never open 5555 here, it can knock a live connection off
                {
                    using var client = new TcpClient();
                    try
                    {
                        var connect = client.ConnectAsync(ip, port);
                        if (await Task.WhenAny(connect, Task.Delay(timeoutMs)) == connect && client.Connected)
                        {
                            lock (candidates) candidates.Add(ip);
                            return;
                        }
                    }
                    catch { /* nothing there */ }
                }
            });
            await Task.WhenAll(portChecks);

            // Step 2: confirm each candidate is an instrument by asking *IDN? through VISA.
            var found = new List<(string, string)>();
            var idnChecks = candidates.Select(ip => Task.Run(() =>
            {
                // Identify over VXI-11 (separate link per client), but list the raw socket on port 5555,
                // which is usually the quicker route on the DS1000Z once connected.
                string? idn = TryIdn($"TCPIP0::{ip}::INSTR");
                if (idn != null)
                    lock (found) found.Add((Rigol(idn) ? $"TCPIP0::{ip}::5555::SOCKET" : $"TCPIP0::{ip}::INSTR", idn));
            }));
            await Task.WhenAll(idnChecks);
            return found.OrderBy(f => f.Item1).ToList();
        }

        private static bool Rigol(string idn) => idn.StartsWith("RIGOL", StringComparison.OrdinalIgnoreCase);

        /// <summary>Opens a resource briefly and asks *IDN?. Returns null if nothing sensible answers.</summary>
        private static string? TryIdn(string resource)
        {
            try
            {
                using var s = GlobalResourceManager.Open(resource, AccessModes.None, 2000) as IMessageBasedSession;
                if (s == null) return null;
                s.TimeoutMilliseconds = 1500;
                s.TerminationCharacter = (byte)'\n';
                s.TerminationCharacterEnabled = true;
                s.RawIO.Write("*IDN?\n");
                string idn = s.RawIO.ReadString().Trim();
                return idn.Length > 0 ? idn : null;
            }
            catch { return null; }
        }

        /// <summary>Opens a session to the given VISA resource string.</summary>
        public Task OpenAsync(string resource) => Task.Run(() =>
        {
            Close();
            // Never touch an instrument another bench app has open: even one stray question mixes up its replies.
            string? who = BenchRegistry.InUseBy(resource);
            if (who != null)
                throw new InvalidOperationException($"{resource} is already in use by {who}. Disconnect it there first.");

            double sinceClose = (DateTime.Now - _lastClosed).TotalMilliseconds;
            if (sinceClose < ReconnectSettleMs) Thread.Sleep((int)(ReconnectSettleMs - sinceClose));

            _afterWriteGapMs = resource.StartsWith("TCPIP", StringComparison.OrdinalIgnoreCase)
                ? Math.Max(CommandGapMs, LanCommandGapMs)
                : CommandGapMs;

            var s = GlobalResourceManager.Open(resource) as IMessageBasedSession
                    ?? throw new InvalidOperationException("That resource is not a message-based instrument.");
            // The scope answers more slowly over LAN, especially with deep memory: allow more time.
            s.TimeoutMilliseconds = resource.StartsWith("TCPIP", StringComparison.OrdinalIgnoreCase)
                ? Math.Max(TimeoutMs, 6000) : TimeoutMs;
            s.TerminationCharacter = (byte)'\n';
            s.TerminationCharacterEnabled = true;
            // No VISA device clear here: the DS1000Z can stop answering over USB after one.
            // Any stale reply left from an earlier session is read and thrown away instead.
            _session = s;
            ResourceName = resource;
            DrainInput();
            _lastIo = DateTime.Now;
        });

        /// <summary>
        /// Call once the instrument has answered *IDN?. Records it as in use by this app, so the other
        /// bench apps leave it alone, and fails if another app already has the same instrument by the
        /// other route (for example it is on LAN there and on USB here). Over USB the instrument's own
        /// IP address is asked with ipQuery, so a network scan in another app can skip it too.
        /// </summary>
        public async Task ClaimAsync(string idn, string ipQuery)
        {
            string serial = BenchRegistry.SerialFromIdn(idn);
            if (serial.Length == 0) serial = BenchRegistry.SerialFromResource(ResourceName);
            string ip = BenchRegistry.HostFromResource(ResourceName);
            if (ip.Length == 0)
            {
                try
                {
                    string r = (await QueryAsync(ipQuery, 1500).ConfigureAwait(false)).Trim().Trim('"');
                    if (IPAddress.TryParse(r, out var a) && a.AddressFamily == AddressFamily.InterNetwork && r != "0.0.0.0")
                        ip = r;
                }
                catch { /* LAN not set up: the serial number is enough */ }
            }
            string? who = BenchRegistry.InUseBy(ResourceName, serial, ip);
            if (who != null)
                throw new InvalidOperationException(
                    $"This instrument (serial {serial}) is already in use by {who}. Disconnect it there first.");
            BenchRegistry.Claim(ResourceName, serial, ip);
        }

        /// <summary>Sends a command that has no reply.</summary>
        public async Task WriteAsync(string command)
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(() =>
                {
                    Pace();
                    Session.RawIO.Write(command + "\n");
                    _lastIo = DateTime.Now;
                    _lastWasWrite = true;
                }).ConfigureAwait(false);
            }
            finally { _lock.Release(); }
        }

        /// <summary>Sends a query and returns the reply without the line ending.</summary>
        public async Task<string> QueryAsync(string command, int? timeoutMs = null)
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    Pace();
                    int oldTimeout = Session.TimeoutMilliseconds;
                    if (timeoutMs.HasValue) Session.TimeoutMilliseconds = timeoutMs.Value;
                    try
                    {
                        Session.RawIO.Write(command + "\n");
                        string reply = Session.RawIO.ReadString().TrimEnd('\r', '\n');
                        // A lone line ending is never a real answer: it is a stray left over from an
                        // earlier reply (seen over LAN). Skip it and read the actual answer.
                        if (reply.Length == 0) reply = Session.RawIO.ReadString().TrimEnd('\r', '\n');
                        _lastIo = DateTime.Now;
                        _lastWasWrite = false;
                        return reply;
                    }
                    catch (IOTimeoutException)
                    {
                        int t = Session.TimeoutMilliseconds;
                        RecoverAfterTimeout();
                        throw new TimeoutException($"No reply to '{command}' within {t} ms.");
                    }
                    catch (Exception ex) when (_session != null)
                    {
                        // Garbled reply (e.g. waveform bytes arriving where text was expected): resync.
                        RecoverAfterTimeout();
                        throw new InvalidOperationException($"No usable reply to '{command}' ({ex.Message}).");
                    }
                    finally
                    {
                        Session.TimeoutMilliseconds = oldTimeout;
                    }
                }).ConfigureAwait(false);
            }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// Sends a query whose reply is an IEEE 488.2 definite-length binary block
        /// (#NLLLL...data), e.g. :WAV:DATA? or :DISP:DATA?, and returns just the data bytes.
        /// The line-ending character is switched off while reading, because binary data
        /// can contain the byte 0x0A anywhere.
        /// </summary>
        public async Task<byte[]> QueryBinaryAsync(string command, int timeoutMs = 10000,
                                                   IProgress<double>? progress = null)
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    Pace();
                    var s = Session;
                    int oldTimeout = s.TimeoutMilliseconds;
                    s.TimeoutMilliseconds = timeoutMs;
                    s.TerminationCharacterEnabled = false;
                    try
                    {
                        s.RawIO.Write(command + "\n");

                        // Header: '#', one digit N, then N digits giving the byte count.
                        byte[] first = ReadExactly(1, null);
                        // Skip any stray line endings left over from an earlier reply (seen over LAN).
                        for (int skip = 0; skip < 16 && (first[0] == (byte)'\n' || first[0] == (byte)'\r' || first[0] == (byte)' '); skip++)
                            first = ReadExactly(1, null);
                        byte[] head = new[] { first[0], ReadExactly(1, null)[0] };
                        if (head[0] != (byte)'#')
                            throw new InvalidOperationException(
                                $"'{command}' did not return a binary block (got '{Encoding.ASCII.GetString(head)}...').");
                        int digits = head[1] - '0';
                        if (digits < 1 || digits > 9)
                            throw new InvalidOperationException($"'{command}': bad block header.");
                        string lenText = Encoding.ASCII.GetString(ReadExactly(digits, null));
                        int length = int.Parse(lenText);

                        byte[] data = length > 0 ? ReadExactly(length, progress) : Array.Empty<byte>();

                        // Swallow the trailing line feed so it is not read as the next reply.
                        try
                        {
                            // Over LAN the final line feed can arrive a little later than the data.
                            s.TimeoutMilliseconds = IsLan ? 1000 : 200;
                            s.RawIO.Read(1);
                        }
                        catch { /* already consumed by the END flag on some interfaces */ }

                        _lastIo = DateTime.Now;
                        _lastWasWrite = false;
                        return data;
                    }
                    catch (IOTimeoutException)
                    {
                        RecoverAfterTimeout();
                        throw new TimeoutException($"Binary reply to '{command}' did not finish within {timeoutMs} ms.");
                    }
                    catch (InvalidOperationException)
                    {
                        RecoverAfterTimeout();   // not a binary block: replies are out of step, so resync
                        throw;
                    }
                    finally
                    {
                        s.TerminationCharacterEnabled = true;
                        s.TimeoutMilliseconds = oldTimeout;
                    }
                }).ConfigureAwait(false);
            }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// Reads one more line that the instrument may still have waiting (no command is sent).
        /// Returns null if nothing arrives within the timeout. Used to swallow a known extra reply.
        /// </summary>
        public async Task<string?> TryReadLineAsync(int timeoutMs = 300)
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    int old = Session.TimeoutMilliseconds;
                    Session.TimeoutMilliseconds = timeoutMs;
                    try { return (string?)Session.RawIO.ReadString(); }
                    catch (IOTimeoutException) { return null; }
                    finally
                    {
                        Session.TimeoutMilliseconds = old;
                        _lastIo = DateTime.Now;
                    }
                }).ConfigureAwait(false);
            }
            finally { _lock.Release(); }
        }

        /// <summary>Reads exactly 'count' bytes, looping because one read can return fewer.</summary>
        private byte[] ReadExactly(int count, IProgress<double>? progress)
        {
            var result = new byte[count];
            int got = 0;
            while (got < count)
            {
                byte[] chunk = Session.RawIO.Read(count - got);
                if (chunk.Length == 0)
                    throw new InvalidOperationException($"The instrument stopped sending after {got} of {count} bytes.");
                Buffer.BlockCopy(chunk, 0, result, got, chunk.Length);
                got += chunk.Length;
                progress?.Report((double)got / count);
            }
            return result;
        }

        /// <summary>Reads and clears the scope's error queue. Returns any errors found.</summary>
        public async Task<List<string>> DrainErrorsAsync()
        {
            var errors = new List<string>();
            for (int i = 0; i < 20; i++)
            {
                string e = await QueryAsync(":SYSTem:ERRor?").ConfigureAwait(false);
                if (e.StartsWith("0") || e.StartsWith("+0")) break;
                errors.Add(e);
            }
            return errors;
        }

        /// <summary>
        /// Recovers the link after a timeout by reading and discarding anything the scope still sends.
        /// (A VISA device clear is deliberately not used: the DS1000Z can hang after one over USB.)
        /// </summary>
        public async Task ClearAsync()
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(() =>
                {
                    DrainInput();
                    _lastIo = DateTime.Now;
                }).ConfigureAwait(false);
            }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// Closes the session without blocking the calling thread: waits (asynchronously) for any
        /// command in progress to finish first. Use this from the UI.
        /// </summary>
        public async Task CloseAsync()
        {
            if (_session == null) return;
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                try { _session?.Dispose(); } catch { /* ignore on close */ }
            }
            finally
            {
                _session = null;
                ResourceName = "";
                _lastClosed = DateTime.Now;
                BenchRegistry.Release();
                _lock.Release();
            }
        }

        /// <summary>Closes the session, waiting for any command in progress to finish first. Not for the UI thread.</summary>
        public void Close()
        {
            if (_session == null) return;
            _lock.Wait();
            try
            {
                _session.Dispose();
            }
            catch { /* ignore on close */ }
            finally
            {
                _session = null;
                ResourceName = "";
                _lastClosed = DateTime.Now;
                BenchRegistry.Release();
                _lock.Release();
            }
        }

        public void Dispose()
        {
            Close();
            _lock.Dispose();
        }

        private IMessageBasedSession Session =>
            _session ?? throw new InvalidOperationException("Not connected.");

        /// <summary>
        /// Gets questions and answers back in step after a timeout or a nonsense reply: throws away
        /// everything waiting, then asks *OPC? and discards lines until its known answer ("1") comes
        /// back. After that, the next answer read is the answer to the next question asked.
        /// </summary>
        private void RecoverAfterTimeout()
        {
            if (_session == null) return;
            DrainInput(500);
            int old = Session.TimeoutMilliseconds;
            bool term = Session.TerminationCharacterEnabled;
            try
            {
                Session.TerminationCharacterEnabled = true;
                Session.TimeoutMilliseconds = 1500;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    Thread.Sleep(CommandGapMs);
                    Session.RawIO.Write("*OPC?\n");
                    for (int line = 0; line < 8; line++)
                    {
                        string r;
                        try { r = Session.RawIO.ReadString().Trim(); }
                        catch (IOTimeoutException) { break; }
                        catch { continue; }   // garbled bytes: keep reading
                        if (r == "1") { DrainInput(200); return; }
                    }
                }
            }
            catch { /* link really gone: the caller reports it */ }
            finally
            {
                if (_session != null)
                {
                    Session.TimeoutMilliseconds = old;
                    Session.TerminationCharacterEnabled = term;
                }
                _lastIo = DateTime.Now;
            }
        }

        /// <summary>Gets the link back in step (see <see cref="RecoverAfterTimeout"/>). For use after a reply that made no sense.</summary>
        public async Task ResyncAsync()
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            try { await Task.Run(RecoverAfterTimeout).ConfigureAwait(false); }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// Reads and discards anything that arrives in the next moment, so a late or stale
        /// reply is not mistaken for the answer to the next question.
        /// </summary>
        private void DrainInput(int quietMs = 300)
        {
            int old = Session.TimeoutMilliseconds;
            bool term = Session.TerminationCharacterEnabled;
            try
            {
                Session.TimeoutMilliseconds = quietMs;
                Session.TerminationCharacterEnabled = false;
                for (int i = 0; i < 1000; i++) Session.RawIO.Read(65536);   // stops when nothing more arrives
            }
            catch { /* nothing left to read */ }
            finally
            {
                Session.TimeoutMilliseconds = old;
                Session.TerminationCharacterEnabled = term;
            }
        }

        private void Pace()
        {
            int gap = _lastWasWrite ? _afterWriteGapMs : CommandGapMs;
            int wait = gap - (int)(DateTime.Now - _lastIo).TotalMilliseconds;
            if (wait > 0) Thread.Sleep(wait);
        }
    }
}

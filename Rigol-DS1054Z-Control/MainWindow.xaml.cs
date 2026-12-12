// Rigol DS1054Z Control - MainWindow.xaml.cs
// Main window: connection, run control, screen capture and plot, screenshots, console.
// Control panels: MainWindow.Controls.cs. Measurements: MainWindow.Measure.cs.
// Full-memory capture: MainWindow.FullCapture.cs.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Rigol_DS1054Z_Control.Instrument;
using Rigol_DS1054Z_Control.Services;

namespace Rigol_DS1054Z_Control
{
    public partial class MainWindow : Window
    {
        public const string AppVersion = "0.1.1";

        /// <summary>How often the trigger status is read while connected, in ms.</summary>
        private const int StatusPollMs = 1000;

        private readonly AppSettings _settings = AppSettings.Load();
        private readonly ScpiSession _scpi = new();
        private ScopeInfo? _info;
        private Ds1000zDriver? _drv;

        private CancellationTokenSource? _pollCts;
        private Task? _pollTask;
        private CancellationTokenSource? _liveCts;
        private Task? _liveTask;

        private List<Waveform> _lastCapture = new();
        private BitmapSource? _lastShot;

        // Console history
        private readonly List<string> _history = new();
        private int _historyIndex = -1;

        public MainWindow()
        {
            InitializeComponent();
            SetupPlot();
            SetupControlLists();
            SetupMeasurePanel();
            RestoreWindowPlacement();
        }

        // =====================================================================
        // Start-up and shut-down
        // =====================================================================

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            Log($"Rigol DS1054Z Control {AppVersion}");
            LiveIntervalBox.Text = _settings.LiveIntervalSeconds.ToString("0.0##", CultureInfo.CurrentCulture);
            if (_settings.LastResource.Length > 0) ResourceBox.Text = _settings.LastResource;
            SetConnectedUi(false);
            Scan(includeLan: false);   // USB only: a network scan would disturb instruments other apps are using
        }

        private async void Window_Closing(object? sender, CancelEventArgs e)
        {
            _measCts?.Cancel();
            SaveWindowPlacement();
            _settings.Save();
            if (_scpi.IsOpen)
            {
                e.Cancel = true;            // finish closing after the scope is let go cleanly
                await DisconnectAsync();
                Closing -= Window_Closing;
                Close();
            }
        }

        // =====================================================================
        // Scan and connect
        // =====================================================================

        private void Scan_Click(object sender, RoutedEventArgs e) => Scan(includeLan: true);

        /// <summary>USB address of this app's model: Rigol USB ID 0x04CE, serial DS1Z....</summary>
        private static bool IsMyUsb(string r) =>
            r.Contains("0x04CE", StringComparison.OrdinalIgnoreCase) ||
            BenchRegistry.SerialFromResource(r).StartsWith("DS1Z", StringComparison.OrdinalIgnoreCase);

        private static bool IsMyIdn(string idn) => ScopeInfo.Parse(idn).IsDs1000zFamily;

        /// <summary>
        /// Lists this app's instruments. At start-up only USB is read, which sends nothing to any
        /// instrument; the network is scanned only when Scan is pressed. Other models, and anything
        /// another bench app has open, are left out so they can't be picked (and disturbed) by mistake.
        /// </summary>
        private async void Scan(bool includeLan)
        {
            string typed = ResourceBox.Text;
            ScanButton.IsEnabled = false;
            StatusText.Text = includeLan ? "Scanning USB and the local network..." : "Scanning USB...";
            var found = new List<string>();
            try
            {
                foreach (var r in ScpiSession.FindInstruments())
                {
                    if (r.StartsWith("USB", StringComparison.OrdinalIgnoreCase) && !IsMyUsb(r)) continue;
                    string? who = BenchRegistry.InUseBy(r);
                    if (who != null) { Log($"  {r} is in use by {who}: not listed."); continue; }
                    found.Add(r);
                }
            }
            catch (Exception ex)
            {
                Log($"! USB scan failed: {ex.Message}");
                Log("  Is NI-VISA installed? Try rebooting after installing it.");
            }
            if (includeLan)
            {
                try
                {
                    foreach (var (r, idn) in await ScpiSession.FindLanInstrumentsAsync())
                    {
                        if (!IsMyIdn(idn)) { Log($"Network: {r} = {idn} (not a DS1000Z scope: not listed)"); continue; }
                        if (!found.Contains(r)) found.Add(r);
                        Log($"Network: {r} = {idn}");
                    }
                }
                catch (Exception ex)
                {
                    Log($"! Network scan failed: {ex.Message}");
                }
            }
            ScanButton.IsEnabled = !_scpi.IsOpen;
            if (!_scpi.IsOpen) StatusText.Text = "Not connected";

            ResourceBox.Items.Clear();
            foreach (var r in found) ResourceBox.Items.Add(r);
            Log(found.Count > 0
                ? $"Scan: found {found.Count} DS1000Z scope(s): {string.Join(", ", found)}"
                : includeLan ? "Scan: no DS1000Z scope found on USB or the local network."
                             : "Scan: no DS1000Z scope found on USB. Press Scan to search the network too.");

            // Keep the last-used address. Only pick from the list when the box is empty.
            if (typed.Length > 0) ResourceBox.Text = typed;
            else if (found.Count > 0) ResourceBox.SelectedIndex = 0;
        }

        private async void Connect_Click(object sender, RoutedEventArgs e)
        {
            if (_scpi.IsOpen)
            {
                await DisconnectAsync();
                return;
            }

            string resource = ResourceBox.Text.Trim();
            if (resource.Length == 0)
            {
                MessageBox.Show(this, "Pick or type an instrument address first.", "Connect",
                                MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SetBusy(true, "Connecting...");
            try
            {
                _scpi.CommandGapMs = _settings.CommandGapMs;
                await _scpi.OpenAsync(resource);

                string idn = "";
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        idn = await _scpi.QueryAsync("*IDN?");
                        break;
                    }
                    catch (Exception ex) when (attempt < 3)
                    {
                        Log($"! *IDN? attempt {attempt} failed ({ex.Message}); clearing the interface and retrying.");
                        await _scpi.ClearAsync();
                        await Task.Delay(500);
                    }
                }
                Log($"> *IDN?\n< {idn}");

                _info = ScopeInfo.Parse(idn);
                if (!_info.IsDs1000zFamily)
                    throw new InvalidOperationException(
                        $"That is not a DS1000Z-series scope (it says '{_info.Model}'). Pick the scope's address and try again.");
                // Mark the scope as in use, so the other bench apps leave it alone.
                await _scpi.ClaimAsync(idn, ":LAN:IPADdress?");
                if (_info.Model.StartsWith("DS1104Z", StringComparison.OrdinalIgnoreCase))
                    Log("  Model reports DS1104Z: 100 MHz bandwidth (a DS1054Z with the bandwidth upgrade reports this too).");

                // The DS1000Z does not support *OPT? (confirmed on firmware 00.04.04.SP3: it times out
                // and leaves -113 "Undefined header"), so it is not asked. Options are found by testing.
                var old = await _scpi.DrainErrorsAsync();
                if (old.Count > 0)
                    Log($"  cleared {old.Count} old message(s) from the scope's error queue (first: {old[0]})");

                _drv = new Ds1000zDriver(_scpi, _info);
                _badMeasItems.Clear();
                ShowInfo(_info);

                _settings.LastResource = resource;
                _settings.Save();
                SetConnectedUi(true);
                StatusText.Text = $"Connected  ·  {_info.Model}  ·  {Describe(resource)}";
                await ReadAllSettingsAsync(true);

                _pollCts = new CancellationTokenSource();
                _pollTask = StatusPollLoopAsync(_pollCts.Token);
            }
            catch (Exception ex)
            {
                _drv = null;
                await _scpi.CloseAsync();
                Log($"! Connect failed: {ex.Message}");
                StatusText.Text = "Not connected";
                MessageBox.Show(this, $"Could not connect to\n{resource}\n\n{ex.Message}", "Connect",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private bool _disconnecting;

        private async Task DisconnectAsync(string reason = "Disconnected.")
        {
            if (_disconnecting) return;
            _disconnecting = true;
            ConnectButton.IsEnabled = false;
            StatusText.Text = "Disconnecting...";
            await StopLiveAsync();
            StopFollowing();
            MeasAutoCheck.IsChecked = false;

            // Let a full-memory read stop at the end of its current chunk (up to about 20 s).
            _memCts?.Cancel();
            for (int i = 0; i < 200 && _memBusy; i++) await Task.Delay(100);

            _pollCts?.Cancel();
            if (_pollTask != null)
            {
                try { await _pollTask; } catch { /* already reported */ }
            }
            _pollTask = null;
            _pollCts = null;

            _drv = null;
            await _scpi.CloseAsync();   // waits for any command in progress without freezing the window
            _info = null;
            _state = null;
            ShowInfo(null);
            SetConnectedUi(false);
            StatusText.Text = "Not connected";
            TrigStatusText.Text = "Trigger: -";
            ConnectButton.IsEnabled = true;
            _disconnecting = false;
            Log(reason);
        }

        // =====================================================================
        // Trigger status poll
        // =====================================================================

        private async Task StatusPollLoopAsync(CancellationToken ct)
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (_drv != null && !_memBusy)
                    {
                        string st = await _drv.GetTriggerStatusAsync();
                        TrigStatusText.Text = $"Trigger: {DescribeTrigger(st)}";
                        failures = 0;
                    }
                }
                catch (Exception ex)
                {
                    failures++;
                    if (failures == 1) Log($"! Status read failed: {ex.Message}");
                    // Two misses in a row (about 4 s) means the cable is out or the scope is off.
                    if (failures >= 2)
                    {
                        Log("! The scope stopped answering (cable unplugged or scope off). Disconnecting.");
                        _ = Dispatcher.InvokeAsync(async () =>
                        {
                            await DisconnectAsync("Connection lost.");
                            StatusText.Text = "Connection lost. Check the cable, then Scan and Connect.";
                        });
                        return;
                    }
                }
                try { await Task.Delay(StatusPollMs, ct); } catch (TaskCanceledException) { return; }
            }
        }

        /// <summary>Puts the link back in step after a reply that made no sense; logs it.</summary>
        private async Task ResyncQuietlyAsync()
        {
            if (!_scpi.IsOpen) return;
            try { await _scpi.ResyncAsync(); Log("  link resynchronized"); }
            catch { /* link gone: the status check will report it */ }
        }

        /// <summary>True when the scope is armed but has not triggered (status WAIT).</summary>
        private async Task<bool> IsWaitingForTriggerAsync()
        {
            if (_drv == null) return false;
            string st = await _drv.GetTriggerStatusAsync();
            TrigStatusText.Text = $"Trigger: {DescribeTrigger(st)}";
            return st == "WAIT";
        }

        private static string DescribeTrigger(string st) => st switch
        {
            "TD" => "Triggered (T'D)",
            "WAIT" => "Waiting",
            "RUN" => "Running",
            "AUTO" => "Auto sweep (running)",
            "STOP" => "Stopped",
            _ => st
        };

        // =====================================================================
        // Run control
        // =====================================================================

        private async void Run_Click(object sender, RoutedEventArgs e) => await DoAsync("Run", d => d.RunAsync());
        private async void Stop_Click(object sender, RoutedEventArgs e) => await DoAsync("Stop", d => d.StopAsync());
        private async void Single_Click(object sender, RoutedEventArgs e) => await DoAsync("Single", d => d.SingleAsync());
        private async void Force_Click(object sender, RoutedEventArgs e) => await DoAsync("Force trigger", d => d.ForceTriggerAsync());
        private async void Clear_Click(object sender, RoutedEventArgs e) => await DoAsync("Clear display", d => d.ClearDisplayAsync());

        private async void Auto_Click(object sender, RoutedEventArgs e)
        {
            var answer = MessageBox.Show(this,
                "Auto setup changes the scope's vertical, timebase and trigger settings.\n\nGo ahead?",
                "Auto", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;
            await DoAsync("Auto setup", d => d.AutoScaleAsync());
            await ReadAllSettingsAsync(true);
        }

        /// <summary>Runs one driver action with logging and error reporting.</summary>
        private async Task DoAsync(string name, Func<Ds1000zDriver, Task> action)
        {
            if (_drv == null) return;
            try
            {
                await action(_drv);
                Log(name);
            }
            catch (Exception ex)
            {
                Log($"! {name} failed: {ex.Message}");
            }
        }

        // =====================================================================
        // Waveform capture and plot
        // =====================================================================

        private async void Capture_Click(object sender, RoutedEventArgs e)
        {
            CaptureButton.IsEnabled = false;
            try { await CaptureOnceAsync(); }
            finally { CaptureButton.IsEnabled = _drv != null && LiveButton.IsChecked != true; }
        }

        private async Task<bool> CaptureOnceAsync()
        {
            if (_drv == null || _memBusy) return false;
            try
            {
                // In Normal or Single sweep with no trigger, this scope will not answer a waveform
                // request until a trigger arrives, and everything else queues up behind it. So check
                // first, and skip this round while it is waiting.
                if (await IsWaitingForTriggerAsync())
                {
                    CaptureInfoText.Text = "Waiting for a trigger (Normal/Single sweep): nothing new to capture";
                    return true;
                }

                var sw = Stopwatch.StartNew();
                var waves = await _drv.CaptureScreenAllAsync();
                sw.Stop();
                _lastCapture = waves;
                _lastRaw = null;
                PlotWaves(waves);
                SaveCsvButton.IsEnabled = SavePlotButton.IsEnabled = waves.Count > 0;
                CaptureInfoText.Text = waves.Count == 0
                    ? "No channels are switched on"
                    : $"Screen · {waves.Count} channel(s) · {waves[0].Volts.Length} points, " +
                      $"{Eng(waves[0].Preamble.XIncrement, "s")} apart · read in {sw.ElapsedMilliseconds} ms";
                return true;
            }
            catch (Exception ex)
            {
                Log($"! Capture failed: {ex.Message}");
                if (ex is FormatException) await ResyncQuietlyAsync();   // a reply landed in the wrong place
                return false;
            }
        }

        private async void Live_Click(object sender, RoutedEventArgs e)
        {
            if (LiveButton.IsChecked == true)
            {
                CaptureButton.IsEnabled = false;
                _liveCts = new CancellationTokenSource();
                _liveTask = LiveLoopAsync(_liveCts.Token);
                Log("Live capture on.");
            }
            else
            {
                await StopLiveAsync();
                Log("Live capture off.");
            }
        }

        private async Task LiveLoopAsync(CancellationToken ct)
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                bool ok = await CaptureOnceAsync();
                if (ok && MeasAutoCheck.IsChecked == true) await MeasureOnceAsync();
                failures = ok ? 0 : failures + 1;
                if (failures >= 3)
                {
                    Log("! Live capture stopped after 3 failed captures in a row.");
                    break;
                }
                try { await Task.Delay(TimeSpan.FromSeconds(_settings.LiveIntervalSeconds), ct); }
                catch (TaskCanceledException) { break; }
            }
            LiveButton.IsChecked = false;
            CaptureButton.IsEnabled = _drv != null;
        }

        private async Task StopLiveAsync()
        {
            _liveCts?.Cancel();
            if (_liveTask != null)
            {
                try { await _liveTask; } catch { }
            }
            _liveTask = null;
            _liveCts = null;
            LiveButton.IsChecked = false;
            CaptureButton.IsEnabled = _drv != null;
        }

        private void LiveInterval_LostFocus(object sender, RoutedEventArgs e)
        {
            if (double.TryParse(LiveIntervalBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double s) && s >= 0.1)
            {
                _settings.LiveIntervalSeconds = s;
                _settings.Save();
            }
            LiveIntervalBox.Text = _settings.LiveIntervalSeconds.ToString("0.0##", CultureInfo.CurrentCulture);
        }

        private void SetupPlot()
        {
            var plt = WavePlot.Plot;
            plt.FigureBackground.Color = ScottPlot.Color.FromHex("#101010");
            plt.DataBackground.Color = ScottPlot.Colors.Black;
            plt.Axes.Color(ScottPlot.Color.FromHex("#B0B0B0"));
            plt.Grid.MajorLineColor = ScottPlot.Color.FromHex("#2E2E2E");
            plt.Legend.BackgroundColor = ScottPlot.Color.FromHex("#202020");
            plt.Legend.FontColor = ScottPlot.Color.FromHex("#E0E0E0");
            plt.Legend.OutlineColor = ScottPlot.Color.FromHex("#505050");
            plt.XLabel("Time");
            plt.YLabel("Volts");
            WavePlot.Refresh();
        }

        private void PlotWaves(List<Waveform> waves)
        {
            var plt = WavePlot.Plot;
            plt.Clear();
            if (waves.Count == 0)
            {
                WavePlot.Refresh();
                return;
            }

            // Pick a time unit that keeps the axis numbers readable.
            double span = waves.Max(w => w.Time.Length == 0 ? 0 : Math.Max(Math.Abs(w.Time[0]), Math.Abs(w.Time[^1])));
            (double k, string unit) = TimeUnit(span);

            foreach (var w in waves)
            {
                double[] t = w.Time.Select(x => x * k).ToArray();
                var line = plt.Add.SignalXY(t, w.Volts);
                line.Color = ScottPlot.Color.FromHex(_settings.ChannelColors[w.Channel - 1]);
                line.LineWidth = 1.5f;
                line.LegendText = $"CH{w.Channel}";
            }
            plt.XLabel($"Time ({unit}), 0 = trigger");
            plt.YLabel("Volts");
            plt.ShowLegend();
            plt.Axes.AutoScale();
            MatchScopeScreenY(waves.Select(w => w.Channel));
            WavePlot.Refresh();
        }

        /// <summary>
        /// Sets the volts axis to what the scope's screen shows (8 divisions at each channel's
        /// volts/div and offset), so a flat or quiet signal is not blown up to fill the plot.
        /// </summary>
        private void MatchScopeScreenY(IEnumerable<int> channels)
        {
            if (_state == null) return;
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (int ch in channels)
            {
                var c = _state.Channels[ch - 1];
                if (c.Scale <= 0) continue;
                lo = Math.Min(lo, -c.Offset - 4 * c.Scale);
                hi = Math.Max(hi, -c.Offset + 4 * c.Scale);
            }
            if (lo < hi) WavePlot.Plot.Axes.SetLimitsY(lo, hi);
        }

        private async void SaveCsv_Click(object sender, RoutedEventArgs e)
        {
            if (_lastRaw != null)
            {
                await SaveRawCsvAsync(_lastRaw);
                return;
            }
            if (_lastCapture.Count == 0) return;
            Directory.CreateDirectory(_settings.SaveFolder);
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "CSV file (*.csv)|*.csv",
                FileName = $"DS1000Z_wave_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                InitialDirectory = _settings.SaveFolder
            };
            if (dlg.ShowDialog(this) != true) return;

            try
            {
                var inv = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                var first = _lastCapture[0];
                sb.AppendLine($"# Rigol DS1054Z Control {AppVersion}");
                sb.AppendLine($"# Instrument: {_info?.Model} {_info?.Serial} firmware {_info?.Firmware}");
                sb.AppendLine($"# Captured: {first.CapturedAt:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"# Sample interval (s): {first.Preamble.XIncrement.ToString("G9", inv)}");
                sb.AppendLine("Time (s)," + string.Join(",", _lastCapture.Select(w => $"CH{w.Channel} (V)")));
                int n = _lastCapture.Min(w => w.Volts.Length);
                for (int i = 0; i < n; i++)
                {
                    sb.Append(first.Time[i].ToString("G9", inv));
                    foreach (var w in _lastCapture) sb.Append(',').Append(w.Volts[i].ToString("G6", inv));
                    sb.AppendLine();
                }
                File.WriteAllText(dlg.FileName, sb.ToString());
                Log($"Waveform saved: {dlg.FileName}");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Save CSV", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SavePlot_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(_settings.SaveFolder);
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "PNG image (*.png)|*.png",
                FileName = $"DS1000Z_plot_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                InitialDirectory = _settings.SaveFolder
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                WavePlot.Plot.SavePng(dlg.FileName, 1600, 900);
                Log($"Plot saved: {dlg.FileName}");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Save PNG", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // =====================================================================
        // Screenshot
        // =====================================================================

        private async void Screenshot_Click(object sender, RoutedEventArgs e)
        {
            if (_drv == null) return;
            ScreenshotButton.IsEnabled = false;
            TransferBar.Value = 0;
            TransferBar.Visibility = Visibility.Visible;
            var progress = new Progress<double>(p => TransferBar.Value = p);
            try
            {
                var sw = Stopwatch.StartNew();
                byte[] data = await _drv.ScreenshotAsync(progress);
                sw.Stop();

                BitmapSource bmp;
                using (var ms = new MemoryStream(data))
                {
                    var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    bmp = decoder.Frames[0];
                    bmp.Freeze();
                }
                _lastShot = bmp;
                ScreenshotImage.Source = bmp;
                NoShotText.Visibility = Visibility.Collapsed;
                MainTabs.SelectedItem = ScreenshotTab;
                Log($"Screenshot: {bmp.PixelWidth} x {bmp.PixelHeight}, {data.Length:N0} bytes in {sw.ElapsedMilliseconds} ms");

                if (AutoSaveShotCheck.IsChecked == true)
                {
                    Directory.CreateDirectory(_settings.SaveFolder);
                    string file = Path.Combine(_settings.SaveFolder, $"DS1000Z_screen_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    using var fs = File.Create(file);
                    enc.Save(fs);
                    Log($"  saved: {file}");
                }
                if (CopyShotCheck.IsChecked == true)
                {
                    try { Clipboard.SetImage(bmp); Log("  copied to the clipboard"); }
                    catch { Log("! Clipboard busy; screenshot not copied."); }
                }
            }
            catch (Exception ex)
            {
                Log($"! Screenshot failed: {ex.Message}");
            }
            finally
            {
                TransferBar.Visibility = Visibility.Collapsed;
                ScreenshotButton.IsEnabled = _drv != null;
            }
        }

        // =====================================================================
        // Console
        // =====================================================================

        private void Send_Click(object sender, RoutedEventArgs e) => SendCommand();

        private void CommandBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                SendCommand();
                e.Handled = true;
            }
            else if (e.Key == Key.Up && _history.Count > 0)
            {
                _historyIndex = _historyIndex <= 0 ? _history.Count - 1 : _historyIndex - 1;
                CommandBox.Text = _history[_historyIndex];
                CommandBox.CaretIndex = CommandBox.Text.Length;
                e.Handled = true;
            }
            else if (e.Key == Key.Down && _history.Count > 0)
            {
                _historyIndex = (_historyIndex + 1) % _history.Count;
                CommandBox.Text = _history[_historyIndex];
                CommandBox.CaretIndex = CommandBox.Text.Length;
                e.Handled = true;
            }
        }

        private async void SendCommand()
        {
            string cmd = CommandBox.Text.Trim();
            if (cmd.Length == 0 || !_scpi.IsOpen) return;
            _history.Remove(cmd);
            _history.Add(cmd);
            _historyIndex = -1;
            CommandBox.Clear();

            try
            {
                if (cmd.EndsWith("?"))
                {
                    string reply = await _scpi.QueryAsync(cmd);
                    Log($"> {cmd}\n< {reply}");
                }
                else
                {
                    await _scpi.WriteAsync(cmd);
                    Log($"> {cmd}");
                }
                foreach (var err in await _scpi.DrainErrorsAsync()) Log($"! scope error: {err}");
            }
            catch (Exception ex)
            {
                Log($"> {cmd}\n! {ex.Message}");
            }
            finally
            {
                CommandBox.Focus();
            }
        }

        private void ClearLog_Click(object sender, RoutedEventArgs e) => LogBox.Clear();

        // =====================================================================
        // Menu
        // =====================================================================

        private void OpenSaveFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(_settings.SaveFolder);
                Process.Start(new ProcessStartInfo(_settings.SaveFolder) { UseShellExecute = true });
            }
            catch (Exception ex) { Log($"! Could not open the folder: {ex.Message}"); }
        }

        private void ChangeSaveFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = _settings.SaveFolder };
            if (dlg.ShowDialog(this) != true) return;
            _settings.SaveFolder = dlg.FolderName;
            _settings.Save();
            Log($"Save folder: {_settings.SaveFolder}");
        }

        private void Exit_Click(object sender, RoutedEventArgs e) => Close();

        private void About_Click(object sender, RoutedEventArgs e)
        {
            string connection = _scpi.IsOpen ? $"{Describe(_scpi.ResourceName)} ({_scpi.ResourceName})" : "";
            new AboutWindow(_info, connection) { Owner = this }.ShowDialog();
        }

        // =====================================================================
        // Window placement
        // =====================================================================

        private void RestoreWindowPlacement()
        {
            if (_settings.WindowWidth is double w && _settings.WindowHeight is double h &&
                _settings.WindowLeft is double l && _settings.WindowTop is double t)
            {
                // Only restore if the window would still be on a screen.
                if (l + 100 > SystemParameters.VirtualScreenLeft &&
                    t + 50 > SystemParameters.VirtualScreenTop &&
                    l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
                    t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = l; Top = t; Width = w; Height = h;
                }
            }
            if (_settings.WindowMaximized) WindowState = WindowState.Maximized;
        }

        private void SaveWindowPlacement()
        {
            var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            _settings.WindowLeft = r.Left;
            _settings.WindowTop = r.Top;
            _settings.WindowWidth = r.Width;
            _settings.WindowHeight = r.Height;
            _settings.WindowMaximized = WindowState == WindowState.Maximized;
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        private void ShowInfo(ScopeInfo? info)
        {
            ModelText.Text = info?.Model ?? "-";
            SerialText.Text = info?.Serial ?? "-";
            FirmwareText.Text = info?.Firmware ?? "-";
            BandwidthText.Text = info == null ? "-" : $"{info.BandwidthText}, {info.Channels} channels";
            DepthText.Text = "-";
            OptionsText.Text = info == null ? "-"
                             : info.OptionsReply.Length > 0 ? info.OptionsReply
                             : "(see Utility > Options > Installed on the scope)";
        }

        private void SetConnectedUi(bool connected)
        {
            ConnectButton.Content = connected ? "Disconnect" : "Connect";
            ResourceBox.IsEnabled = ScanButton.IsEnabled = !connected;
            CommandBox.IsEnabled = SendButton.IsEnabled = connected;
            foreach (var child in ControlPanel.Children)
                if (child is Expander ex && !ReferenceEquals(ex, SaveExpander)) ex.IsEnabled = connected;
            MeasureButton.IsEnabled = MeasAutoCheck.IsEnabled = connected;
            if (!connected) MeasAutoCheck.IsChecked = false;
            MemCancelButton.IsEnabled = false;
        }

        private void Log(string text)
        {
            LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text.Replace("\n", "\n           ")}\n");
            LogBox.ScrollToEnd();
        }

        private void SetBusy(bool busy, string? status = null)
        {
            Mouse.OverrideCursor = busy ? Cursors.Wait : null;
            ConnectButton.IsEnabled = !busy;
            if (status != null) StatusText.Text = status;
        }

        private static string Describe(string resource) =>
            resource.StartsWith("USB", StringComparison.OrdinalIgnoreCase) ? "USB"
            : resource.StartsWith("TCPIP", StringComparison.OrdinalIgnoreCase) ? "LAN"
            : resource;

        private static string FormatDepth(string depth)
        {
            if (!double.TryParse(depth, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return depth;
            return d >= 1e6 ? $"{d / 1e6:0.##} Mpts" : d >= 1e3 ? $"{d / 1e3:0.##} kpts" : $"{d:0} pts";
        }

        /// <summary>Formats a value with an engineering prefix, e.g. 1.25e8 -> "125 MSa/s".</summary>
        public static string Eng(double v, string unit)
        {
            if (v == 0 || double.IsNaN(v) || double.IsInfinity(v)) return $"0 {unit}";
            string[] pre = { "p", "n", "µ", "m", "", "k", "M", "G" };
            int e3 = (int)Math.Floor(Math.Log10(Math.Abs(v)) / 3);
            e3 = Math.Clamp(e3, -4, 3);
            double s = v / Math.Pow(1000, e3);
            return $"{s:0.###} {pre[e3 + 4]}{unit}";
        }
    }
}

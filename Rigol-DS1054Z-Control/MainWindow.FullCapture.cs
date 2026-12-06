// Rigol DS1054Z Control - MainWindow.FullCapture.cs
// Full-memory capture (up to 24 Mpts), its plot, and saving it as CSV.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Rigol_DS1054Z_Control.Instrument;

namespace Rigol_DS1054Z_Control
{
    public partial class MainWindow
    {
        /// <summary>The last full-memory capture. Null if none, or if a screen capture has replaced it on the plot.</summary>
        private RawCapture? _lastRaw;

        /// <summary>True while a full-memory read is in progress: other loops leave the waveform settings alone.</summary>
        private bool _memBusy;

        private CancellationTokenSource? _memCts;

        private async void MemCapture_Click(object sender, RoutedEventArgs e)
        {
            if (_drv == null || _memBusy) return;
            int ch = MemChannelBox.SelectedIndex + 1;

            if (LiveButton.IsChecked == true)
            {
                await StopLiveAsync();
                Log("Live capture off (a full-memory capture needs the scope to itself).");
            }

            Log($"Full-memory capture of CH{ch} started.");
            _memBusy = true;
            _memCts = new CancellationTokenSource();
            MemCaptureButton.IsEnabled = CaptureButton.IsEnabled = LiveButton.IsEnabled = false;
            MemCancelButton.IsEnabled = true;
            TransferBar.Value = 0;
            TransferBar.Visibility = Visibility.Visible;
            MemInfoText.Text = "Stopping the scope and reading memory...";
            var sw = Stopwatch.StartNew();
            var progress = new Progress<double>(p =>
            {
                TransferBar.Value = p;
                MemInfoText.Text = $"Reading... {p * 100:0}%  ({sw.Elapsed.TotalSeconds:0} s)";
            });

            try
            {
                if (!await _drv.IsChannelOnAsync(ch))
                {
                    MemInfoText.Text = $"CH{ch} is off. Turn it on first.";
                    Log($"! Full-memory capture: CH{ch} is off.");
                    return;
                }
                string depth = await _drv.GetMemoryDepthAsync();
                Log($"  memory depth setting: {FormatDepth(depth)}; stopping the scope and reading...");
                var cap = await _drv.CaptureMemoryAsync(ch, progress, _memCts.Token);
                sw.Stop();
                _lastRaw = cap;
                PlotRaw(cap);
                SaveCsvButton.IsEnabled = SavePlotButton.IsEnabled = true;
                MainTabs.SelectedIndex = 0;
                string info = $"CH{ch}: {cap.Length:N0} points, {Eng(cap.SampleRate, "Sa/s")}, " +
                              $"{Eng(cap.Duration, "s")} of signal, read in {sw.Elapsed.TotalSeconds:0.0} s";
                MemInfoText.Text = info + (MemRunAfterCheck.IsChecked == true ? "." : ". The scope is stopped; press Run to carry on.");
                CaptureInfoText.Text = "Full memory · " + info;
                Log($"Full-memory capture: {info}");
                await ReadAllSettingsAsync(false);   // the scope is now stopped: refresh the panels
            }
            catch (OperationCanceledException)
            {
                MemInfoText.Text = "Cancelled.";
                Log("Full-memory capture cancelled.");
            }
            catch (Exception ex)
            {
                MemInfoText.Text = "Failed: " + ex.Message;
                CaptureInfoText.Text = "Full-memory capture failed (see the log)";
                Log($"! Full-memory capture failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (MemRunAfterCheck.IsChecked == true && _drv != null && !_disconnecting)
                {
                    try { await _drv.RunAsync(); Log("  scope set back to RUN"); }
                    catch (Exception ex) { Log($"! Could not set the scope back to RUN: {ex.Message}"); }
                }
                _memBusy = false;
                _memCts = null;
                TransferBar.Visibility = Visibility.Collapsed;
                MemCancelButton.IsEnabled = false;
                bool connected = _drv != null;
                MemCaptureButton.IsEnabled = CaptureButton.IsEnabled = LiveButton.IsEnabled = connected;
            }
        }

        private void MemCancel_Click(object sender, RoutedEventArgs e)
        {
            _memCts?.Cancel();
            MemInfoText.Text = "Cancelling after the current chunk...";
        }

        /// <summary>
        /// Plots a full-memory capture straight from its bytes. SignalConst keeps a min/max tree,
        /// so even 24 Mpts zooms and pans smoothly.
        /// </summary>
        private void PlotRaw(RawCapture cap)
        {
            var plt = WavePlot.Plot;
            plt.Clear();
            double span = Math.Max(Math.Abs(cap.TimeAt(0)), Math.Abs(cap.TimeAt(cap.Length - 1)));
            (double k, string unit) = TimeUnit(span);

            var sig = plt.Add.SignalConst(cap.Raw, cap.Preamble.XIncrement * k);
            sig.Data.XOffset = cap.TimeAt(0) * k;
            sig.Data.YScale = cap.VoltScale;
            sig.Data.YOffset = cap.VoltOffset;
            sig.Color = ScottPlot.Color.FromHex(_settings.ChannelColors[cap.Channel - 1]);
            sig.LineWidth = 1.5f;
            sig.LegendText = $"CH{cap.Channel} full memory";

            plt.XLabel($"Time ({unit}), 0 = trigger");
            plt.YLabel("Volts");
            plt.ShowLegend();
            plt.Axes.AutoScale();
            MatchScopeScreenY(new[] { cap.Channel });
            WavePlot.Refresh();
        }

        /// <summary>A time unit that keeps axis numbers readable for a given span in seconds.</summary>
        private static (double Factor, string Unit) TimeUnit(double span) =>
            span < 1e-6 ? (1e9, "ns") : span < 1e-3 ? (1e6, "µs") : span < 1 ? (1e3, "ms") : (1.0, "s");

        /// <summary>Saves a full-memory capture as CSV, written in the background with progress.</summary>
        private async Task SaveRawCsvAsync(RawCapture cap)
        {
            // About 25 bytes per row.
            double mb = cap.Length * 25 / 1e6;
            if (cap.Length > 2_000_000)
            {
                var answer = MessageBox.Show(this,
                    $"This capture has {cap.Length:N0} points, so the CSV file will be about {mb:N0} MB " +
                    "and take a while to write. Spreadsheet programs cannot open files this large " +
                    "(Excel stops at about 1 million rows).\n\nSave it anyway?",
                    "Save CSV", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;
            }

            Directory.CreateDirectory(_settings.SaveFolder);
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "CSV file (*.csv)|*.csv",
                FileName = $"DS1000Z_CH{cap.Channel}_memory_{cap.CapturedAt:yyyyMMdd_HHmmss}.csv",
                InitialDirectory = _settings.SaveFolder
            };
            if (dlg.ShowDialog(this) != true) return;

            string file = dlg.FileName;
            string header =
                $"# Rigol DS1054Z Control {AppVersion}\n" +
                $"# Instrument: {_info?.Model} {_info?.Serial} firmware {_info?.Firmware}\n" +
                $"# Captured: {cap.CapturedAt:yyyy-MM-dd HH:mm:ss}, CH{cap.Channel}, full memory\n" +
                $"# Points: {cap.Length}, sample interval (s): {cap.Preamble.XIncrement.ToString("G9", CultureInfo.InvariantCulture)}\n" +
                $"Time (s),CH{cap.Channel} (V)\n";

            TransferBar.Value = 0;
            TransferBar.Visibility = Visibility.Visible;
            SaveCsvButton.IsEnabled = false;
            var progress = new Progress<double>(p => TransferBar.Value = p);
            try
            {
                await Task.Run(() =>
                {
                    var inv = CultureInfo.InvariantCulture;
                    using var w = new StreamWriter(file, false, new UTF8Encoding(false), 1 << 20);
                    w.Write(header);
                    long n = cap.Length;
                    long step = Math.Max(1, n / 100);
                    IProgress<double> pr = progress;
                    for (long i = 0; i < n; i++)
                    {
                        w.Write(cap.TimeAt(i).ToString("G9", inv));
                        w.Write(',');
                        w.Write(cap.VoltsAt(i).ToString("G6", inv));
                        w.Write('\n');
                        if (i % step == 0) pr.Report((double)i / n);
                    }
                });
                Log($"Full-memory CSV saved: {file}");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Save CSV", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                TransferBar.Visibility = Visibility.Collapsed;
                SaveCsvButton.IsEnabled = true;
            }
        }
    }
}

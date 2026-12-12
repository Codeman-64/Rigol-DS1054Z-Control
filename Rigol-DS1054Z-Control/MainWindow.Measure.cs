// Rigol DS1054Z Control - MainWindow.Measure.cs
// The measurement strip under the plot: the scope's own built-in measurements for one channel.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rigol_DS1054Z_Control.Instrument;

namespace Rigol_DS1054Z_Control
{
    public partial class MainWindow
    {
        /// <summary>Label, SCPI item name and unit for each measurement shown.</summary>
        private static readonly (string Label, string Item, string Unit)[] MeasItems =
        {
            ("Vpp", "VPP", "V"),
            ("Vmax", "VMAX", "V"),
            ("Vmin", "VMIN", "V"),
            ("Vavg", "VAVG", "V"),
            ("Vrms", "VRMS", "V"),
            ("Freq", "FREQuency", "Hz"),
            ("Period", "PERiod", "s"),
            ("Rise", "RTIMe", "s"),
            ("Fall", "FTIMe", "s"),
            ("+Duty", "PDUTy", "%"),
        };

        private TextBlock[] _measValues = Array.Empty<TextBlock>();
        private bool _measuring;
        private CancellationTokenSource? _measCts;

        private void SetupMeasurePanel()
        {
            _measValues = new TextBlock[MeasItems.Length];
            for (int i = 0; i < MeasItems.Length; i++)
            {
                var label = new TextBlock { Text = MeasItems[i].Label + " ", Foreground = Brushes.Gray };
                var value = new TextBlock { Text = "-", FontFamily = new FontFamily("Consolas"), MinWidth = 78 };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 14, 2) };
                sp.Children.Add(label);
                sp.Children.Add(value);
                MeasPanel.Children.Add(sp);
                _measValues[i] = value;
            }
            _measCts = new CancellationTokenSource();
            _ = MeasureAutoLoopAsync(_measCts.Token);
        }

        private int MeasChannel => MeasChannelBox.SelectedIndex + 1;

        private void MeasChannel_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_measValues.Length == 0) return;
            foreach (var v in _measValues) v.Text = "-";
            if (_measValues.Length > 0)
                foreach (var v in _measValues) v.Foreground = ChannelTextBrush(MeasChannel);
        }

        /// <summary>The channel color, darkened a little so yellow and cyan stay readable on white.</summary>
        private Brush ChannelTextBrush(int ch) => ch switch
        {
            1 => new SolidColorBrush(Color.FromRgb(0x9A, 0x8A, 0x00)),
            2 => new SolidColorBrush(Color.FromRgb(0x00, 0x83, 0x8F)),
            3 => new SolidColorBrush(Color.FromRgb(0xB0, 0x1E, 0x8A)),
            _ => new SolidColorBrush(Color.FromRgb(0x1E, 0x4F, 0xC8)),
        };

        private async void Measure_Click(object sender, RoutedEventArgs e) => await MeasureOnceAsync();

        /// <summary>Pause between measurement questions, to give the DS1000Z time.</summary>
        private const int MeasItemGapMs = 60;

        /// <summary>
        /// Measurement items that made the scope answer out of step this session. They are shown as
        /// "n/a" and not asked again until the app reconnects, so the rest keep updating.
        /// </summary>
        private readonly HashSet<string> _badMeasItems = new();

        private async Task<double?> MeasureOneAsync(Ds1000zDriver drv, string item, int ch)
        {
            if (_badMeasItems.Contains(item)) return null;
            var (val, outOfStep, reply) = await drv.MeasureCheckedAsync(item, ch);
            await Task.Delay(MeasItemGapMs);
            if (outOfStep)
            {
                _badMeasItems.Add(item);
                Log($"  {item}: the scope answered out of step, so it is skipped from now on (reply: {reply})");
            }
            return val;
        }

        private async Task MeasureOnceAsync()
        {
            if (_drv == null || _measuring || _memBusy) return;
            _measuring = true;
            int ch = MeasChannel;
            var drv = _drv;
            try
            {
                if (!await drv.IsChannelOnAsync(ch))
                {
                    foreach (var v in _measValues) v.Text = "off";
                    return;
                }
                // Same reason as screen capture: don't ask while the scope is waiting for a trigger.
                if (await IsWaitingForTriggerAsync()) return;

                string? firstError = null;
                for (int i = 0; i < MeasItems.Length; i++)
                {
                    var (_, item, unit) = MeasItems[i];
                    string text;
                    try
                    {
                        double? val = await MeasureOneAsync(drv, item, ch);

                        if (item == "PDUTy")
                        {
                            // Accept a ratio (0..1) or a percentage (0..100); anything else is not a duty cycle.
                            if (val is double r) val = r <= 1.0 ? r * 100 : r;
                            if (val is double pct && (pct < 0 || pct > 100)) val = null;

                            // Otherwise work it out from positive width / period.
                            if (val == null)
                            {
                                double? width = await MeasureOneAsync(drv, "PWIDth", ch);
                                double? period = await MeasureOneAsync(drv, "PERiod", ch);
                                if (width is double w && period is double p && p > 0 && w >= 0 && w <= p)
                                    val = w / p * 100;
                            }
                        }

                        text = val is not double d ? (_badMeasItems.Contains(item) ? "n/a" : "----")
                             : unit == "%" ? $"{d:0.0} %"
                             : Eng(d, unit);
                    }
                    catch (Exception ex)
                    {
                        text = "error";
                        firstError ??= $"{item}: {ex.Message}";
                        if (ex is FormatException) await ResyncQuietlyAsync();
                    }
                    if (_drv == null) return;   // disconnected part way
                    _measValues[i].Foreground = ChannelTextBrush(ch);
                    _measValues[i].Text = text;
                }
                if (firstError != null) Log($"! Measurement problem on CH{ch}: {firstError}");
            }
            catch (Exception ex)
            {
                Log($"! Measurement failed: {ex.Message}");
            }
            finally
            {
                _measuring = false;
            }
        }

        private async Task MeasureAutoLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(3000, ct); } catch (TaskCanceledException) { return; }
                // While Live is on, measurements are read after each capture instead.
                if (MeasAutoCheck.IsChecked == true && LiveButton.IsChecked != true) await MeasureOnceAsync();
            }
        }
    }
}

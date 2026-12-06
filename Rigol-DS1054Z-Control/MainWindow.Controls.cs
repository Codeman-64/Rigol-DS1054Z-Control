// Rigol DS1054Z Control - MainWindow.Controls.cs
// Front-panel control panels: channel, timebase, trigger and acquire, with read-back from the scope.
// Copyright (C) 2026 T. Carter
// Free software: GNU General Public License v3 or later (GPL-3.0-or-later). See LICENSE.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Rigol_DS1054Z_Control.Instrument;

namespace Rigol_DS1054Z_Control
{
    public partial class MainWindow
    {
        /// <summary>The scope's settings as last read. Null when not connected.</summary>
        private ScopeState? _state;

        /// <summary>True while the panels are being filled from _state, so change events do not send commands back.</summary>
        private bool _syncing;

        /// <summary>The channel the Channel panel is showing (1-4).</summary>
        private int _selCh = 1;

        private CancellationTokenSource? _followCts;

        private static readonly double[] ProbeRatios =
            { 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000 };

        private RadioButton[] ChannelButtons => new[] { ChSel1, ChSel2, ChSel3, ChSel4 };

        /// <summary>Fills the lists that do not depend on the scope. Called once at start-up.</summary>
        private void SetupControlLists()
        {
            foreach (double p in ProbeRatios)
                ChProbeBox.Items.Add(new ComboBoxItem { Content = $"{p.ToString(CultureInfo.InvariantCulture)}X", Tag = p });

            // 5 ns/div to 50 s/div in 1-2-5 steps.
            foreach (double v in Steps125(5e-9, 50))
                TimeScaleBox.Items.Add(new ComboBoxItem { Content = Eng(v, "s"), Tag = v });

            for (int n = 2; n <= 1024; n *= 2)
                AcqAvgBox.Items.Add(new ComboBoxItem { Content = n.ToString(CultureInfo.InvariantCulture), Tag = (double)n });

            for (int i = 0; i < 4; i++)
                ChannelButtons[i].Foreground = ChannelBrush(i + 1);

            foreach (var box in new[] { ChOffsetBox, TimeOffsetBox, TrigLevelBox })
                SetupPendingEdit(box);
        }

        // ---------- Type-and-Enter boxes: show when a typed value has not been sent yet ----------

        private static readonly Brush PendingBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xF2, 0xB3));
        private const string PendingTag = "pending";

        /// <summary>
        /// Turns the box pale yellow as soon as the user types, until Enter sends the value
        /// (or Esc cancels it). A pending value is not overwritten by settings read from the scope.
        /// </summary>
        private void SetupPendingEdit(TextBox box)
        {
            box.ToolTip = (box.ToolTip as string ?? "") + " Turns yellow until you press Enter; Esc cancels.";
            box.TextChanged += (_, _) =>
            {
                if (_syncing || !box.IsKeyboardFocusWithin) return;
                box.Tag = PendingTag;
                box.Background = PendingBrush;
            };
            box.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                ClearPending(box);
                Keyboard.ClearFocus();
                ShowState();           // put back the scope's current value
                e.Handled = true;
            };
        }

        private static void ClearPending(TextBox box)
        {
            box.Tag = null;
            box.ClearValue(Control.BackgroundProperty);
        }

        private Brush ChannelBrush(int ch)
        {
            try { return (Brush)new BrushConverter().ConvertFromString(_settings.ChannelColors[ch - 1])!; }
            catch { return Brushes.Black; }
        }

        /// <summary>1-2-5 sequence from lo to hi (inclusive).</summary>
        private static IEnumerable<double> Steps125(double lo, double hi)
        {
            double decade = Math.Pow(10, Math.Floor(Math.Log10(lo)));
            while (decade <= hi * 1.0001)
            {
                foreach (double m in new[] { 1.0, 2.0, 5.0 })
                {
                    double v = m * decade;
                    if (v >= lo * 0.9999 && v <= hi * 1.0001) yield return Math.Round(v, 15);
                }
                decade *= 10;
            }
        }

        // =====================================================================
        // Reading the scope's settings
        // =====================================================================

        private async void ReadSettings_Click(object sender, RoutedEventArgs e) => await ReadAllSettingsAsync(true);

        private async Task ReadAllSettingsAsync(bool log)
        {
            if (_drv == null) return;
            try
            {
                _state = await _drv.ReadStateAsync();
                ShowState();
                if (log) Log("Settings read from the scope.");
            }
            catch (Exception ex)
            {
                Log($"! Could not read the scope's settings: {ex.Message}");
                if (ex is FormatException) await ResyncQuietlyAsync();
            }
        }

        private void FollowKnobs_Click(object sender, RoutedEventArgs e)
        {
            _followCts?.Cancel();
            _followCts = null;
            if (FollowKnobsCheck.IsChecked == true && _drv != null)
            {
                _followCts = new CancellationTokenSource();
                _ = FollowLoopAsync(_followCts.Token);
                Log("Following the scope's knobs.");
            }
        }

        private async Task FollowLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(3000, ct); } catch (TaskCanceledException) { return; }
                if (_drv == null || _memBusy) continue;
                await ReadAllSettingsAsync(false);
            }
        }

        private void StopFollowing()
        {
            _followCts?.Cancel();
            _followCts = null;
            FollowKnobsCheck.IsChecked = false;
        }

        /// <summary>Shows _state in every panel without sending anything back to the scope.</summary>
        private void ShowState()
        {
            if (_state == null) return;
            _syncing = true;
            try
            {
                // Channel selector: bold underline for channels that are on.
                for (int i = 0; i < 4; i++)
                {
                    bool exists = _info == null || i < _info.Channels;
                    ChannelButtons[i].IsEnabled = exists;
                    ChannelButtons[i].Opacity = exists && _state.Channels[i].On ? 1.0 : 0.55;
                }

                var c = _state.Channels[_selCh - 1];
                ChOnCheck.IsChecked = c.On;
                FillScaleList(c.Probe);
                SelectByValue(ChScaleBox, c.Scale, v => Eng(v, "V"));
                SetText(ChOffsetBox, Eng(c.Offset, "V"));
                SelectByTag(ChCouplingBox, c.Coupling);
                SelectByValue(ChProbeBox, c.Probe, v => $"{v.ToString(CultureInfo.InvariantCulture)}X");
                ChBwCheck.IsChecked = c.BwLimit;
                ChInvertCheck.IsChecked = c.Invert;
                ChannelExpander.Header = $"Channel {_selCh}";

                SelectByValue(TimeScaleBox, _state.TimeScale, v => Eng(v, "s"));
                SetText(TimeOffsetBox, Eng(_state.TimeOffset, "s"));
                SampleRateText.Text = Eng(_state.SampleRate, "Sa/s");

                bool edge = _state.TriggerMode == "EDGE";
                TrigModeText.Text = edge ? "" : $"The scope is using the {_state.TriggerMode} trigger. " +
                                                "This panel sets the edge trigger.";
                TrigModeText.Visibility = TrigEdgeButton.Visibility = edge ? Visibility.Collapsed : Visibility.Visible;
                TrigSourceBox.IsEnabled = TrigSlopeBox.IsEnabled = TrigLevelBox.IsEnabled = edge;
                SelectByTag(TrigSourceBox, _state.TriggerSource);
                SelectByTag(TrigSlopeBox, _state.TriggerSlope);
                SetText(TrigLevelBox, Eng(_state.TriggerLevel, "V"));
                SelectByTag(TrigSweepBox, _state.TriggerSweep);
                SelectByTag(TrigCouplingBox, _state.TriggerCoupling);

                SelectByTag(AcqTypeBox, _state.AcquireType);
                SelectByValue(AcqAvgBox, _state.Averages, v => v.ToString("0", CultureInfo.InvariantCulture));
                AcqAvgBox.IsEnabled = _state.AcquireType == "AVER";
                FillDepthList(_state.ChannelsOn);
                SelectByTag(AcqDepthBox, _state.MemoryDepth);

                string depth = FormatDepth(_state.MemoryDepth);
                DepthText.Text = $"{depth}  ·  {Eng(_state.SampleRate, "Sa/s")}";
            }
            finally
            {
                _syncing = false;
            }
        }

        /// <summary>Volts/div choices for a probe ratio: 500 µV to 10 V at the probe tip times the ratio.</summary>
        private void FillScaleList(double probe)
        {
            if (ChScaleBox.Tag is double p && Math.Abs(p - probe) < 1e-9 && ChScaleBox.Items.Count > 0) return;
            ChScaleBox.Items.Clear();
            ChScaleBox.Items.Add(new ComboBoxItem { Content = Eng(500e-6 * probe, "V"), Tag = 500e-6 * probe });
            foreach (double v in Steps125(1e-3, 10))
                ChScaleBox.Items.Add(new ComboBoxItem { Content = Eng(v * probe, "V"), Tag = v * probe });
            ChScaleBox.Tag = probe;
        }

        private void FillDepthList(int channelsOn)
        {
            if (AcqDepthBox.Tag is int n && n == channelsOn && AcqDepthBox.Items.Count > 0) return;
            AcqDepthBox.Items.Clear();
            AcqDepthBox.Items.Add(new ComboBoxItem { Content = "Auto", Tag = "AUTO" });
            foreach (long d in Ds1000zDriver.AllowedDepths(channelsOn))
                AcqDepthBox.Items.Add(new ComboBoxItem
                {
                    Content = FormatDepth(d.ToString(CultureInfo.InvariantCulture)),
                    Tag = d.ToString(CultureInfo.InvariantCulture)
                });
            AcqDepthBox.Tag = channelsOn;
        }

        /// <summary>Selects the item whose numeric Tag matches v (within 0.5%); adds one if none does.</summary>
        private static void SelectByValue(ComboBox box, double v, Func<double, string> format)
        {
            foreach (ComboBoxItem item in box.Items)
            {
                if (item.Tag is double t && (t == v || Math.Abs(t - v) <= Math.Abs(v) * 0.005))
                {
                    box.SelectedItem = item;
                    return;
                }
            }
            // A value set on the scope with the fine adjustment: show it, in order.
            var extra = new ComboBoxItem { Content = format(v), Tag = v };
            int at = 0;
            while (at < box.Items.Count && box.Items[at] is ComboBoxItem ci && ci.Tag is double tv && tv < v) at++;
            box.Items.Insert(at, extra);
            box.SelectedItem = extra;
        }

        /// <summary>Selects the item whose string Tag matches the scope's reply (case-insensitive, prefix allowed).</summary>
        private static void SelectByTag(ComboBox box, string value)
        {
            string v = value.Trim().ToUpperInvariant();
            // Exact match first (so "120000" never matches "12000"), then a long/short form match
            // such as "NORMAL" for "NORM".
            foreach (ComboBoxItem item in box.Items)
            {
                if (item.Tag is string t && t == v)
                {
                    box.SelectedItem = item;
                    return;
                }
            }
            if (v.Length > 0 && !char.IsDigit(v[0]))
            {
                foreach (ComboBoxItem item in box.Items)
                {
                    if (item.Tag is string t && (v.StartsWith(t) || t.StartsWith(v)))
                    {
                        box.SelectedItem = item;
                        return;
                    }
                }
            }
            box.SelectedItem = null;
        }

        /// <summary>Sets a text box's text unless the user is typing in it or has an unsent value in it.</summary>
        private static void SetText(TextBox box, string text)
        {
            if (box.IsKeyboardFocusWithin || PendingTag.Equals(box.Tag)) return;
            box.Text = text;
        }

        // =====================================================================
        // Sending settings
        // =====================================================================

        /// <summary>
        /// Sends one setting, reads back the part of the state it affects, shows it, and logs
        /// anything the scope put in its error queue (for example a value out of range).
        /// </summary>
        private async Task ApplyAsync(string what, Func<Ds1000zDriver, Task> send,
                                      Func<Ds1000zDriver, ScopeState, Task> readBack)
        {
            if (_drv == null || _state == null || _syncing) return;
            try
            {
                await send(_drv);
                await readBack(_drv, _state);
                Log(what);
                foreach (var err in await _scpi.DrainErrorsAsync()) Log($"! scope: {err}");
            }
            catch (Exception ex)
            {
                Log($"! {what} failed: {ex.Message}");
                if (ex is FormatException) await ResyncQuietlyAsync();
            }
            ShowState();
        }

        private Task ReadChannelBack(Ds1000zDriver d, ScopeState s) => d.ReadChannelAsync(_selCh, s);

        private static double? TagValue(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as double?;
        private static string? TagText(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

        // ---------- Channel ----------

        private void ChannelSelect_Click(object sender, RoutedEventArgs e)
        {
            for (int i = 0; i < 4; i++)
                if (ReferenceEquals(sender, ChannelButtons[i])) _selCh = i + 1;
            ClearPending(ChOffsetBox);   // an unsent offset belonged to the previous channel
            ShowState();
        }

        private async void ChOn_Click(object sender, RoutedEventArgs e)
        {
            bool on = ChOnCheck.IsChecked == true;
            int ch = _selCh;
            await ApplyAsync($"CH{ch} {(on ? "on" : "off")}", d => d.SetChannelOnAsync(ch, on),
                             async (d, s) => { await d.ReadChannelAsync(ch, s); await d.ReadAcquireAsync(s); });
        }

        private async void ChScale_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagValue(ChScaleBox) is not double v) return;
            int ch = _selCh;
            await ApplyAsync($"CH{ch} {Eng(v, "V")}/div", d => d.SetChannelScaleAsync(ch, v), ReadChannelBack);
        }

        private async void ChOffset_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (!TryParseEng(ChOffsetBox.Text, out double v)) { Log("! Offset: type a number, e.g. 1.5 or -200m"); return; }
            int ch = _selCh;
            ClearPending(ChOffsetBox);
            Keyboard.ClearFocus();
            await ApplyAsync($"CH{ch} offset {Eng(v, "V")}", d => d.SetChannelOffsetAsync(ch, v), ReadChannelBack);
        }

        private async void ChCoupling_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagText(ChCouplingBox) is not string c) return;
            int ch = _selCh;
            await ApplyAsync($"CH{ch} coupling {c}", d => d.SetChannelCouplingAsync(ch, c), ReadChannelBack);
        }

        private async void ChProbe_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagValue(ChProbeBox) is not double p) return;
            int ch = _selCh;
            await ApplyAsync($"CH{ch} probe {p.ToString(CultureInfo.InvariantCulture)}X",
                             d => d.SetChannelProbeAsync(ch, p), ReadChannelBack);
        }

        private async void ChBw_Click(object sender, RoutedEventArgs e)
        {
            bool on = ChBwCheck.IsChecked == true;
            int ch = _selCh;
            await ApplyAsync($"CH{ch} 20 MHz limit {(on ? "on" : "off")}", d => d.SetChannelBwLimitAsync(ch, on), ReadChannelBack);
        }

        private async void ChInvert_Click(object sender, RoutedEventArgs e)
        {
            bool on = ChInvertCheck.IsChecked == true;
            int ch = _selCh;
            await ApplyAsync($"CH{ch} invert {(on ? "on" : "off")}", d => d.SetChannelInvertAsync(ch, on), ReadChannelBack);
        }

        // ---------- Timebase ----------

        private async void TimeScale_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagValue(TimeScaleBox) is not double v) return;
            await ApplyAsync($"Timebase {Eng(v, "s")}/div", d => d.SetTimeScaleAsync(v),
                             async (d, s) => { await d.ReadTimebaseAsync(s); await d.ReadAcquireAsync(s); });
        }

        private async void TimeOffset_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (!TryParseEng(TimeOffsetBox.Text, out double v)) { Log("! Delay: type a number, e.g. 0, 200u or -1m"); return; }
            ClearPending(TimeOffsetBox);
            Keyboard.ClearFocus();
            await ApplyAsync($"Delay {Eng(v, "s")}", d => d.SetTimeOffsetAsync(v), (d, s) => d.ReadTimebaseAsync(s));
        }

        // ---------- Trigger ----------

        private async void TrigEdge_Click(object sender, RoutedEventArgs e) =>
            await ApplyAsync("Trigger mode EDGE", d => d.SetTriggerEdgeModeAsync(), (d, s) => d.ReadTriggerAsync(s));

        private async void TrigSource_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagText(TrigSourceBox) is not string v) return;
            await ApplyAsync($"Trigger source {v}", d => d.SetTriggerSourceAsync(v), (d, s) => d.ReadTriggerAsync(s));
        }

        private async void TrigSlope_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagText(TrigSlopeBox) is not string v) return;
            await ApplyAsync($"Trigger slope {v}", d => d.SetTriggerSlopeAsync(v), (d, s) => d.ReadTriggerAsync(s));
            if (_state != null) Log($"  scope now reports slope {_state.TriggerSlope}");
        }

        private async void TrigLevel_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (!TryParseEng(TrigLevelBox.Text, out double v)) { Log("! Trigger level: type a number, e.g. 1.5 or 200m"); return; }
            ClearPending(TrigLevelBox);
            Keyboard.ClearFocus();
            await ApplyAsync($"Trigger level {Eng(v, "V")}", d => d.SetTriggerLevelAsync(v), (d, s) => d.ReadTriggerAsync(s));
        }

        private async void TrigSweep_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagText(TrigSweepBox) is not string v) return;
            await ApplyAsync($"Trigger sweep {v}", d => d.SetTriggerSweepAsync(v), (d, s) => d.ReadTriggerAsync(s));
        }

        private async void TrigCoupling_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagText(TrigCouplingBox) is not string v) return;
            await ApplyAsync($"Trigger coupling {v}", d => d.SetTriggerCouplingAsync(v), (d, s) => d.ReadTriggerAsync(s));
        }

        // ---------- Acquire ----------

        private async void AcqType_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagText(AcqTypeBox) is not string v) return;
            await ApplyAsync($"Acquire mode {v}", d => d.SetAcquireTypeAsync(v), (d, s) => d.ReadAcquireAsync(s));
        }

        private async void AcqAvg_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagValue(AcqAvgBox) is not double v) return;
            int n = (int)v;
            await ApplyAsync($"Averages {n}", d => d.SetAveragesAsync(n), (d, s) => d.ReadAcquireAsync(s));
        }

        private async void AcqDepth_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (TagText(AcqDepthBox) is not string v) return;
            await ApplyAsync($"Memory depth {FormatDepth(v)} (scope set to RUN)", d => d.SetMemoryDepthAsync(v),
                             async (d, s) => { await d.ReadAcquireAsync(s); await d.ReadTimebaseAsync(s); });
        }

        // =====================================================================
        // Number entry
        // =====================================================================

        /// <summary>
        /// Parses numbers like "1.5", "-200m", "200 mV", "5u", "1e-3", "2.5 ms". Prefixes: p n u µ m k M.
        /// </summary>
        public static bool TryParseEng(string text, out double value)
        {
            value = 0;
            var m = Regex.Match(text.Trim(),
                @"^([-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?)\s*([pnuµmkM]?)\s*(?:V|v|s|S|Hz|hz)?$");
            if (!m.Success) return false;
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) return false;
            double k = m.Groups[2].Value switch
            {
                "p" => 1e-12, "n" => 1e-9, "u" or "µ" => 1e-6, "m" => 1e-3, "k" => 1e3, "M" => 1e6, _ => 1
            };
            value = n * k;
            return true;
        }
    }
}

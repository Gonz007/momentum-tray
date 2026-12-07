using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using DrawingColor = System.Drawing.Color;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Momentum Tray")]
[assembly: AssemblyProduct("Momentum Tray")]
[assembly: AssemblyDescription("Bluetooth controls for the MOMENTUM 4")]
[assembly: AssemblyVersion("1.2.1.0")]
[assembly: AssemblyFileVersion("1.2.1.0")]

namespace MomentumTray
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool created;
            using (var instance = new Mutex(true, "Local\\MomentumTray.Desktop", out created))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\MomentumTray.Show"))
            {
                if (!created) { show.Set(); return; }
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                using (var tray = new Tray())
                {
                    var listener = ThreadPool.RegisterWaitForSingleObject(show, delegate
                    {
                        application.Dispatcher.BeginInvoke((Action)tray.ShowPanel);
                    }, null, Timeout.Infinite, false);
                    if (Array.IndexOf(args, "--bandeja") < 0) application.Dispatcher.BeginInvoke((Action)tray.ShowPanel);
                    try { application.Run(); }
                    finally { listener.Unregister(null); }
                }
            }
        }
    }

    internal sealed class Tray : IDisposable
    {
        private readonly Forms.NotifyIcon icon;
        private readonly Forms.ContextMenuStrip menu;
        private readonly Appearance appearance;
        private readonly UiText text;
        private Icon disconnected, connected;
        private readonly DispatcherTimer discovery, refresh, peerRefresh, sliderDelay;
        private readonly Queue<Change> queuedChanges = new Queue<Change>();
        private readonly Snapshot[] pages = new Snapshot[4];
        private readonly Window window;
        private readonly Slider[] bands = new Slider[5];
        private readonly TextBlock[] bandValues = new TextBlock[5];
        private readonly string[] bandNames = { "63 Hz", "250 Hz", "1 kHz", "4 kHz", "8 kHz" };
        private readonly int[] timerValues = { 0, 900, 1800, 3600 };
        private readonly RadioButton[] timers = new RadioButton[4];

        private Headset headset;
        private ulong address, cachedAddress;
        private bool scanning, discoveryComplete, busy, painting, audioEdited, waitingForSlider, pageRefresh, closing, connectionFailed;
        private int tab, prefetchPages, writingPage = -1, connectionGeneration, lastBattery = -1, previousPodcastMode;
        private int panelOpening, noiseReadOpening = -1;
        private Peer pendingPeer;
        private DateTime peerChangeDeadline;
        private DateTime lastHidden = DateTime.MinValue;
        private Forms.Screen screen;
        private bool anchoring;
        private bool HasCurrentNoise { get { return pages[0] != null && noiseReadOpening == panelOpening; } }

        public Tray()
        {
            text = new UiText(CultureInfo.CurrentUICulture);
            using (Stream xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("MomentumTray.Panel.xaml"))
                window = (Window)XamlReader.Load(xaml);
            window.Resources.MergedDictionaries.Add(text.Resources);
            window.Language = XmlLanguage.GetLanguage(text.Language);
            window.Deactivated += delegate { if (window.IsVisible) HidePanel(); };
            window.PreviewKeyDown += (sender, args) => { if (args.Key == Key.Escape) { args.Handled = true; HidePanel(); } };
            window.SizeChanged += delegate { window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)Anchor); };
            window.Closing += (sender, args) => { if (!closing) { args.Cancel = true; HidePanel(); } };

            menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
            menu.Items.Add(text["OpenPanel"], null, delegate { ShowPanel(); });
            menu.Items.Add(text["WindowsBluetooth"], null, delegate { OpenBluetooth(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(text["Exit"], null, delegate { Application.Current.Shutdown(); });
            icon = new Forms.NotifyIcon { Text = "Momentum Tray", ContextMenuStrip = menu };
            icon.MouseClick += (sender, args) =>
            {
                if (args.Button != Forms.MouseButtons.Left) return;
                if (window.IsVisible) HidePanel();
                else if ((DateTime.UtcNow - lastHidden).TotalMilliseconds > 240) ShowPanel();
            };
            appearance = new Appearance(window);
            appearance.Changed += ApplyAppearance;
            appearance.Refresh();
            icon.Visible = true;

            sliderDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            sliderDelay.Tick += delegate { sliderDelay.Stop(); SendLevel(); };
            WireControls();

            discovery = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            discovery.Tick += delegate { Scan(); };
            refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(9) };
            refresh.Tick += delegate { if (window.IsVisible) UpdatePanel(); };
            peerRefresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            peerRefresh.Tick += delegate { RunNext(checkPeers: true); };
            window.IsVisibleChanged += delegate { UpdatePeerMonitor(); };
            discovery.Start();
            refresh.Start();
            Scan();
        }

        private T Control<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }
        private void Click(string name, RoutedEventHandler handler) { Control<Button>(name).Click += handler; }
        private void Label(string name, string value) { Control<TextBlock>(name).Text = value; }

        private void WireControls()
        {
            string[] tabs = { "TabNoise", "TabAudio", "TabDevices", "TabSettings" };
            for (int index = 0; index < tabs.Length; index++)
            {
                int page = index;
                Control<RadioButton>(tabs[index]).Checked += delegate
                {
                    tab = page;
                    Feedback(null);
                    ShowCurrentPage();
                    UpdatePanel();
                };
            }
            Control<RadioButton>("Custom").Click += delegate { SetNoise("custom"); };
            Control<RadioButton>("Adaptive").Click += delegate { SetNoise("adaptive"); };
            Control<RadioButton>("Off").Click += delegate { SetNoise("off"); };
            RadioAction("WindOff", device => device.Request(0x1a00, 1, 0));
            RadioAction("WindMax", device => device.Request(0x1a00, 1, 1));
            RadioAction("WindAuto", device => device.Request(0x1a00, 1, 2));
            SwitchAction("PauseTransparency", 0x1800);
            SwitchAction("HeadDetection", 0x0400);
            SwitchAction("SmartPause", 0x080c);
            SwitchAction("TouchLock", 0x1606);
            SwitchAction("ComfortCall", 0x0814);
            SwitchAction("AutoCall", 0x080a);

            var level = Control<Slider>("Level");
            level.ValueChanged += delegate
            {
                DrawLevel();
                if (painting || address == 0 || pages[0] == null || !level.IsEnabled) return;
                waitingForSlider = true;
                sliderDelay.Stop();
                sliderDelay.Start();
            };
            level.PreviewMouseLeftButtonUp += delegate { if (waitingForSlider) { sliderDelay.Stop(); SendLevel(); } };

            Style chip = (Style)window.Resources["Chip"];
            for (int index = 0; index < timers.Length; index++)
            {
                int seconds = timerValues[index];
                var radio = new RadioButton { GroupName = "Power", Style = chip, Content = seconds == 0 ? text["Never"] : text.Format("Minutes", seconds / 60), Padding = new Thickness(3, 4, 3, 4) };
                radio.Click += delegate { UpdatePanel(device => device.Request(0x0600, 0, (byte)(seconds >> 8), (byte)seconds)); };
                Control<System.Windows.Controls.Primitives.UniformGrid>("Timers").Children.Add(radio);
                timers[index] = radio;
            }

            for (int index = 0; index < bands.Length; index++)
            {
                int band = index;
                var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(59) });
                var frequency = new TextBlock { Text = bandNames[index], VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
                frequency.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                row.Children.Add(frequency);
                bands[index] = new Slider { Minimum = -60, Maximum = 60, SmallChange = 1, LargeChange = 10, Style = (Style)window.Resources["Slider"] };
                System.Windows.Automation.AutomationProperties.SetName(bands[index], text.Format("BandGain", bandNames[index]));
                Grid.SetColumn(bands[index], 1);
                row.Children.Add(bands[index]);
                bandValues[index] = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
                Grid.SetColumn(bandValues[index], 2);
                row.Children.Add(bandValues[index]);
                bands[index].ValueChanged += delegate { DrawBand(band); if (!painting) { audioEdited = true; Control<Button>("ApplyEq").IsEnabled = true; } };
                Control<StackPanel>("Bands").Children.Add(row);
            }
            Click("ApplyEq", delegate
            {
                int[] gains = Array.ConvertAll(bands, slider => (int)Math.Round(slider.Value));
                UpdatePanel(device => device.ApplyEqualizer(gains), true);
            });
            Click("Neutral", delegate { UpdatePanel(device => device.Request(0x0803, 0, 0), true); });
            Click("ResetBands", delegate { foreach (Slider band in bands) band.Value = 0; });
            Control<CheckBox>("Bass").Click += delegate
            {
                bool value = Control<CheckBox>("Bass").IsChecked == true;
                UpdatePanel(device =>
                {
                    device.Request(0x1008, (byte)(value ? 1 : 0));
                    if (value) device.Request(0x0803, 0, 1);
                });
            };
            Control<CheckBox>("Podcast").Click += delegate
            {
                bool desired = Control<CheckBox>("Podcast").IsChecked == true;
                UpdatePanel(device =>
                {
                    int current = Headset.Word(device.Request(0x0804), 0);
                    if (desired && current != 2) previousPodcastMode = current;
                    int next = desired ? 2 : previousPodcastMode;
                    device.Request(0x0803, (byte)(next >> 8), (byte)next);
                });
            };

            Click("OpenBluetooth", delegate { OpenBluetooth(); });
            Click("ManageBluetooth", delegate { OpenBluetooth(); });
            Click("RefreshPeers", delegate { UpdatePanel(); });
            Click("ClosePanel", delegate { HidePanel(); });
            Control<CheckBox>("AutoStart").Click += delegate
            {
                bool desired = Control<CheckBox>("AutoStart").IsChecked == true;
                try
                {
                    using (RegistryKey run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    {
                        if (desired) run.SetValue("Momentum Tray", StartupCommand());
                        else run.DeleteValue("Momentum Tray", false);
                    }
                    Feedback(null);
                }
                catch (Exception) { Control<CheckBox>("AutoStart").IsChecked = !desired; Feedback(text["StartupFailed"]); }
            };
        }

        private void RadioAction(string name, Action<Headset> change) { Control<RadioButton>(name).Click += delegate { UpdatePanel(change); }; }
        private void SwitchAction(string name, int command)
        {
            var item = Control<CheckBox>(name);
            item.Click += delegate { byte value = (byte)(item.IsChecked == true ? 1 : 0); UpdatePanel(device => device.Request(command, value)); };
        }

        private async void Scan()
        {
            if (closing || scanning) return;
            scanning = true;
            try
            {
                ulong found = await Task.Run(() => Bluetooth.FindHeadphones());
                if (closing) return;
                bool first = !discoveryComplete;
                discoveryComplete = true;
                if (address == found)
                {
                    if (first) DrawPage();
                    return;
                }
                address = found;
                connectionGeneration++;
                noiseReadOpening = -1;
                pendingPeer = null;
                queuedChanges.Clear();
                sliderDelay.Stop();
                waitingForSlider = false;
                connectionFailed = false;
                pageRefresh = false;
                prefetchPages = 0;
                if (found != 0)
                {
                    if (cachedAddress != found)
                    {
                        cachedAddress = found;
                        Array.Clear(pages, 0, pages.Length);
                        lastBattery = -1;
                        audioEdited = false;
                        previousPodcastMode = 0;
                    }
                    prefetchPages = (1 << pages.Length) - 1;
                }
                if (!busy) ReleaseHeadset();
                PaintNoise(pages[0] == null ? null : pages[0].Noise);
                DrawStatus();
                ShowCurrentPage();
                RunNext();
            }
            catch (Exception) { if (!closing && window.IsVisible) Feedback(text["BluetoothQueryFailed"]); }
            finally { scanning = false; }
        }

        public void ShowPanel()
        {
            if (closing) return;
            appearance.Refresh();
            if (window.IsVisible) { window.Activate(); return; }
            panelOpening++;
            screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
            ReadStartupSetting();
            PaintNoise(pages[0] == null ? null : pages[0].Noise);
            DrawStatus();
            ShowCurrentPage();
            var work = screen.WorkingArea;
            window.Left = work.Right - 390;
            window.Top = work.Bottom - 420;
            window.Show();
            Anchor();
            window.Activate();
            Scan();
            if (address != 0)
            {
                PrefetchMissing();
                prefetchPages |= 1; // The headset's touch controls can change noise settings while the panel is closed.
            }
            UpdatePanel();
        }

        private void ReadStartupSetting()
        {
            Feedback(null);
            try
            {
                using (RegistryKey run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    Control<CheckBox>("AutoStart").IsChecked = run != null && string.Equals(run.GetValue("Momentum Tray") as string, StartupCommand(), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { Control<CheckBox>("AutoStart").IsEnabled = false; }
        }

        private static string StartupCommand() { return "\"" + Assembly.GetExecutingAssembly().Location + "\" --bandeja"; }

        private void HidePanel()
        {
            if (!window.IsVisible) return;
            lastHidden = DateTime.UtcNow;
            window.Hide();
            pageRefresh = false;
            if (waitingForSlider) { sliderDelay.Stop(); SendLevel(); }
            audioEdited = false;
            RunNext();
        }

        private void Anchor()
        {
            if (anchoring || !window.IsVisible || screen == null) return;
            IntPtr handle = new WindowInteropHelper(window).Handle;
            NativeRect rect;
            if (handle == IntPtr.Zero || !GetWindowRect(handle, out rect)) return;
            var bounds = screen.WorkingArea;
            int x = Math.Max(bounds.Left, bounds.Right - (rect.Right - rect.Left));
            int y = Math.Max(bounds.Top, bounds.Bottom - (rect.Bottom - rect.Top));
            anchoring = true;
            SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, 0x0015);
            anchoring = false;
        }

        private void OpenBluetooth()
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
            catch (Exception) { Feedback(text["BluetoothSettingsFailed"]); }
        }

        private void SetNoise(string mode)
        {
            waitingForSlider = false;
            sliderDelay.Stop();
            UpdatePanel(device => device.SetNoise(mode, -1));
        }

        private void SendLevel()
        {
            if (!waitingForSlider) return;
            waitingForSlider = false;
            int selected = (int)Math.Round(Control<Slider>("Level").Value);
            UpdatePanel(device => device.Request(0x1a02, (byte)selected), targetPage: 0);
        }

        private void UpdatePanel(Action<Headset> change = null, bool discardEqDraft = false, int? targetPage = null)
        {
            if (closing || (!window.IsVisible && change == null) || address == 0) return;
            if (change == null) pageRefresh = true;
            else queuedChanges.Enqueue(new Change(targetPage ?? tab, change, discardEqDraft));
            RunNext();
        }

        private void PrefetchMissing()
        {
            for (int page = 0; page < pages.Length; page++)
                if (pages[page] == null) prefetchPages |= 1 << page;
        }

        private async void RunNext(bool checkPeers = false)
        {
            if (busy || closing || address == 0) return;
            Change change = queuedChanges.Count == 0 ? null : queuedChanges.Dequeue();
            int page;
            bool peerCheckOnly = false;
            if (change != null) page = change.Page;
            else if (waitingForSlider) return;
            else if (window.IsVisible && pageRefresh)
            {
                page = tab;
                pageRefresh = false;
            }
            else if (prefetchPages != 0)
            {
                page = (prefetchPages & (1 << tab)) != 0 ? tab : 0;
                while ((prefetchPages & (1 << page)) == 0) page++;
            }
            else if (checkPeers && window.IsVisible && tab == 2 && headset != null && !connectionFailed && pages[2] != null)
            {
                page = 2;
                peerCheckOnly = true;
            }
            else
            {
                if (!window.IsVisible) ReleaseHeadset();
                return;
            }

            prefetchPages &= ~(1 << page);
            ulong currentAddress = address;
            int generation = connectionGeneration;
            int opening = window.IsVisible ? panelOpening : -1;
            busy = true;
            if (change != null)
            {
                writingPage = page;
                Feedback(null);
                DrawPage();
            }
            Headset device = headset;
            try
            {
                Snapshot result = await Task.Run(() =>
                {
                    if (device == null) device = new Headset(currentAddress);
                    if (peerCheckOnly) return new Snapshot { Connections = device.ReadConnections() };
                    Exception error = null;
                    if (change != null)
                    {
                        try { change.Apply(device); }
                        catch (CommandRejected ex) { error = ex; }
                        catch (SettingUnavailable ex) { error = ex; }
                    }
                    Snapshot snapshot = ReadPage(device, page);
                    snapshot.Feedback = error;
                    return snapshot;
                });
                if (closing || generation != connectionGeneration) return;
                headset = device;
                bool recovered = connectionFailed;
                connectionFailed = false;
                if (!peerCheckOnly) lastBattery = result.Battery;
                Snapshot previous = pages[page];
                pages[page] = result;
                if (page == 0 && window.IsVisible && opening == panelOpening) noiseReadOpening = opening;
                if (recovered) PrefetchMissing();
                if (change != null && change.DiscardEqDraft && result.Feedback == null) audioEdited = false;
                bool peerChangeFinished = page == 2 && CompletePeerChange(result.Connections, result.Feedback != null);
                if (page == tab && (page != 2 || previous == null || peerChangeFinished || !result.Connections.Matches(previous.Connections)))
                    PaintCurrentPage();
                if (result.Feedback != null) Feedback(SettingErrorText(result.Feedback));
                if (!peerCheckOnly) DrawStatus();
            }
            catch (CommandRejected ex)
            {
                if (!closing && generation == connectionGeneration)
                {
                    headset = device;
                    connectionFailed = headset == null;
                    if (connectionFailed) { prefetchPages = 0; pageRefresh = false; }
                    if (page == 2 && change != null) CancelPeerChange();
                    if ((page == tab && !peerCheckOnly) || change != null) Feedback(SettingErrorText(ex));
                    DrawStatus();
                }
            }
            catch (Exception ex)
            {
                if (!closing && generation == connectionGeneration)
                {
                    connectionFailed = true;
                    prefetchPages = 0;
                    pageRefresh = false;
                    queuedChanges.Clear();
                    CancelPeerChange();
                    string detail = ex is Win32Exception ? " " + text.Format("BluetoothErrorCode", ((Win32Exception)ex).NativeErrorCode) : null;
                    if (change != null) Feedback(text["ChangeUnconfirmed"] + detail);
                    DrawStatus();
                }
                if (device != null) device.Dispose();
                headset = null;
            }
            finally
            {
                busy = false;
                writingPage = -1;
                if (closing || generation != connectionGeneration)
                {
                    if (device != null && device != headset) device.Dispose();
                    ReleaseHeadset();
                }
                if (!closing)
                {
                    DrawPage();
                    RunNext();
                }
            }
        }

        private string SettingErrorText(Exception error)
        {
            var rejected = error as CommandRejected;
            if (rejected != null) return text.Format("RejectedCommand", rejected.Command, rejected.Error);
            var unavailable = (SettingUnavailable)error;
            return text[unavailable.Reason == SettingError.EqualizerUnsupported ? "EqualizerUnsupported" : "RefreshBeforeChanging"];
        }

        private static Snapshot ReadPage(Headset device, int page)
        {
            var state = new Snapshot { Battery = device.Battery() };
            switch (page)
            {
                case 0: state.Noise = device.ReadNoise(); break;
                case 1: state.Equalizer = device.ReadEqualizer(); break;
                case 2: state.Connections = device.ReadConnections(); break;
                case 3:
                    state.Settings = new[] { device.ReadOptional(0x0401), device.ReadOptional(0x080d), device.ReadOptional(0x1607), device.ReadOptional(0x0815), device.ReadOptional(0x080b) };
                    try { state.Timer = Headset.Word(device.Request(0x0601, 0), 1); }
                    catch (CommandRejected) { state.Timer = -1; }
                    break;
            }
            return state;
        }

        private void ShowCurrentPage()
        {
            if (writingPage != tab) PaintCurrentPage();
            DrawPage();
        }

        private void PaintCurrentPage()
        {
            if (tab == 0 && waitingForSlider) return;
            foreach (Change change in queuedChanges)
                if (change.Page == tab) return;

            Snapshot state = pages[tab];
            painting = true;
            try
            {
                switch (tab)
                {
                    case 0: PaintNoise(state == null ? null : state.Noise); break;
                    case 1: PaintAudio(state == null ? null : state.Equalizer, state != null); break;
                    case 2: PaintConnections(state == null ? null : state.Connections); break;
                    case 3: PaintSettings(state == null ? null : state.Settings, state == null ? -1 : state.Timer); break;
                }
            }
            finally { painting = false; }
        }

        private void PaintNoise(Noise noise)
        {
            bool known = noise != null && HasCurrentNoise;
            Control<RadioButton>("Off").Visibility = noise == null || noise.SupportsOff ? Visibility.Visible : Visibility.Collapsed;
            Control<RadioButton>("Off").IsChecked = known && noise.Off;
            Control<RadioButton>("Adaptive").IsChecked = known && !noise.Off && noise.Adaptive;
            Control<RadioButton>("Custom").IsChecked = known && !noise.Off && !noise.Adaptive;
            var level = Control<Slider>("Level");
            level.Visibility = known ? Visibility.Visible : Visibility.Hidden;
            if (known) level.Value = noise.Level;
            level.IsEnabled = known && !noise.Off && !noise.Adaptive;
            DrawLevel();
            Control<RadioButton>("WindOff").IsChecked = noise != null && noise.Wind == 0;
            Control<RadioButton>("WindMax").IsChecked = noise != null && noise.Wind == 1;
            Control<RadioButton>("WindAuto").IsChecked = noise != null && noise.Wind == 2;
            PaintSwitch("PauseTransparency", noise == null ? -1 : noise.PauseInTransparency);
        }

        private void DrawLevel()
        {
            if (!HasCurrentNoise)
            {
                Label("LevelLabel", text["Level"]);
                Label("LevelValue", "");
                return;
            }
            int level = (int)Math.Round(Control<Slider>("Level").Value);
            bool adaptive = Control<RadioButton>("Adaptive").IsChecked == true;
            bool off = Control<RadioButton>("Off").IsChecked == true;
            Label("LevelLabel", text[adaptive ? "AutomaticAdjustment" : off ? "NoiseControlOff" : level < 50 ? "CancellationActive" : level > 50 ? "Transparency" : "Balance"]);
            Label("LevelValue", adaptive || off || level == 50 ? "" : text.Format("Percent", Math.Abs(level - 50) * 2));
        }

        private void PaintAudio(Equalizer equalizer, bool received)
        {
            Control<StackPanel>("EqualizerControls").Visibility = received && equalizer == null ? Visibility.Collapsed : Visibility.Visible;
            if (!received)
            {
                Label("EqualizerStatus", "");
                for (int index = 0; index < bands.Length; index++)
                {
                    bands[index].Value = 0;
                    bandValues[index].Text = "—";
                }
                PaintSwitch("Bass", -1);
                PaintSwitch("Podcast", -1);
                return;
            }
            if (equalizer == null) { Label("EqualizerStatus", text["EqualizerUnsupported"]); return; }
            Label("EqualizerStatus", text[equalizer.Mode == 1 ? "EqActive" : equalizer.Mode == 2 ? "PodcastActive" : equalizer.Mode == 0 ? "NeutralSound" : "OtherSound"]);
            if (!audioEdited)
                for (int index = 0; index < bands.Length; index++)
                {
                    bands[index].Minimum = equalizer.Minimum;
                    bands[index].Maximum = equalizer.Maximum;
                    bands[index].Value = equalizer.Gains[index];
                    DrawBand(index);
                }
            Control<Button>("ApplyEq").IsEnabled = audioEdited || equalizer.Mode != 1;
            PaintSwitch("Bass", equalizer.Bass);
            PaintSwitch("Podcast", equalizer.Mode == 2 ? 1 : 0);
        }

        private void DrawBand(int band) { bandValues[band].Text = (bands[band].Value / 10).ToString("+0.0;-0.0;0") + " dB"; }

        private void StartPeerChange(Peer peer)
        {
            if (pendingPeer != null || address == 0) return;
            pendingPeer = peer;
            peerChangeDeadline = DateTime.UtcNow.AddSeconds(15);
            PaintConnections(pages[2].Connections);
            UpdatePanel(device => device.SetPeer(peer), targetPage: 2);
        }

        private bool CompletePeerChange(Connections connections, bool rejected)
        {
            if (pendingPeer == null) return false;
            Peer current = connections.Peers.Find(peer => peer.SameDevice(pendingPeer));
            bool confirmed = current != null && current.Connected != pendingPeer.Connected;
            if (!rejected && !confirmed && current != null && DateTime.UtcNow < peerChangeDeadline) return false;
            pendingPeer = null;
            if (!rejected && !confirmed && tab == 2) Feedback(text["PeerChangeUnconfirmed"]);
            return true;
        }

        private void CancelPeerChange()
        {
            if (pendingPeer == null) return;
            pendingPeer = null;
            if (tab == 2 && pages[2] != null) PaintConnections(pages[2].Connections);
        }

        private void PaintConnections(Connections connections)
        {
            StackPanel rows = Control<StackPanel>("Peers");
            rows.Children.Clear();
            if (connections == null) { Label("DevicesStatus", ""); return; }
            int count = connections.Peers.FindAll(peer => peer.Connected).Count;
            Label("DevicesStatus", connections.Peers.Count == 0 ? text["NoDevices"] : count == 1 ? text["OneDeviceConnected"] : text.Format("DevicesConnected", count));
            foreach (Peer peer in connections.Peers)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var names = new StackPanel { Margin = new Thickness(0, 4, 7, 4) };
                bool computer = connections.Self == peer.Index;
                string name = computer ? text["ThisPc"] : string.IsNullOrEmpty(peer.Name) ? text.Format("UnnamedDevice", peer.Index + 1) : peer.Name;
                names.Children.Add(new TextBlock { Text = name, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                bool changing = pendingPeer != null && peer.SameDevice(pendingPeer);
                string statusKey = changing ? (pendingPeer.Connected ? "Disconnecting" : "Connecting") : (peer.Connected ? "Connected" : "Paired");
                var status = new TextBlock { Text = text[statusKey], FontSize = 11, Margin = new Thickness(0, 1, 0, 0) };
                status.SetResourceReference(TextBlock.ForegroundProperty, peer.Connected ? "AccentText" : "Muted");
                names.Children.Add(status);
                row.Children.Add(names);
                if (!computer && connections.Self >= 0)
                {
                    var action = new Button { Content = text[peer.Connected ? "Disconnect" : "Connect"], IsEnabled = pendingPeer == null, VerticalAlignment = VerticalAlignment.Center, Style = (Style)window.Resources["Button"] };
                    action.Click += delegate { StartPeerChange(peer); };
                    Grid.SetColumn(action, 1);
                    row.Children.Add(action);
                }
                rows.Children.Add(row);
            }
        }

        private void PaintSettings(int[] settings, int timer)
        {
            if (settings == null) settings = new[] { -1, -1, -1, -1, -1 };
            PaintSwitch("HeadDetection", settings[0]);
            PaintSwitch("SmartPause", settings[1], settings[0] == 1);
            PaintSwitch("TouchLock", settings[2]);
            PaintSwitch("ComfortCall", settings[3]);
            PaintSwitch("AutoCall", settings[4], settings[0] == 1);
            Control<StackPanel>("TimerControls").IsEnabled = settings[0] == 1 && timer >= 0;
            for (int i = 0; i < timers.Length; i++) timers[i].IsChecked = timer == timerValues[i];
        }

        private void PaintSwitch(string name, int value, bool available = true)
        {
            var item = Control<CheckBox>(name);
            item.IsChecked = value == 1;
            item.IsEnabled = value >= 0 && available;
        }

        private void DrawStatus()
        {
            bool online = address != 0;
            bool measured = online && lastBattery >= 0 && lastBattery <= 100;
            icon.Icon = online ? connected : disconnected;
            string percent = measured ? text.Format("Percent", lastBattery) : "—";
            icon.Text = online ? "MOMENTUM 4 · " + (measured ? percent : text["BluetoothConnected"]) : "Momentum Tray · " + text["Disconnected"];
            Control<System.Windows.Shapes.Path>("BluetoothMark").Visibility = online ? Visibility.Visible : Visibility.Collapsed;
            Label("Status", online ? "Bluetooth" : text["Disconnected"]);
            Control<StackPanel>("ConnectionStatus").ToolTip = online && connectionFailed ? text["ControlUnresponsive"] : null;
            Control<StackPanel>("BatteryStatus").Visibility = online ? Visibility.Visible : Visibility.Collapsed;
            Control<System.Windows.Shapes.Rectangle>("BatteryFill").Width = measured ? lastBattery * 0.08 : 0;
            Label("Battery", percent);
        }

        private void DrawPage()
        {
            bool offline = address == 0 && discoveryComplete;
            bool unavailable = offline || (connectionFailed && pages[tab] == null);
            bool enabled = address != 0 && pages[tab] != null && !connectionFailed && writingPage != tab;
            Control<Border>("NoisePane").Visibility = tab == 0 && !unavailable ? Visibility.Visible : Visibility.Collapsed;
            Control<Border>("AudioPane").Visibility = tab == 1 && !unavailable ? Visibility.Visible : Visibility.Collapsed;
            Control<Border>("DevicesPane").Visibility = tab == 2 && !unavailable ? Visibility.Visible : Visibility.Collapsed;
            Control<Border>("SettingsPane").Visibility = tab == 3 ? Visibility.Visible : Visibility.Collapsed;
            Control<StackPanel>("HeadsetSwitches").Visibility = tab == 3 && !offline ? Visibility.Visible : Visibility.Collapsed;
            Control<Border>("UnavailablePane").Visibility = unavailable && tab != 3 ? Visibility.Visible : Visibility.Collapsed;
            if (unavailable)
            {
                Label("UnavailableTitle", text[offline ? "HeadphonesDisconnected" : "ControlUnavailable"]);
                Label("UnavailableText", text[offline ? "ConnectHint" : "AutoRetry"]);
            }
            SetPageEnabled(enabled);
            UpdatePeerMonitor();
        }

        private void UpdatePeerMonitor()
        {
            peerRefresh.IsEnabled = !closing && window.IsVisible && tab == 2 && address != 0;
        }

        private void SetPageEnabled(bool enabled)
        {
            Control<Border>("NoisePane").IsEnabled = enabled && HasCurrentNoise;
            Control<Border>("AudioPane").IsEnabled = enabled;
            Control<StackPanel>("Peers").IsEnabled = enabled;
            Control<Button>("RefreshPeers").IsEnabled = address != 0 && writingPage != 2;
            Control<StackPanel>("HeadsetSwitches").IsEnabled = enabled;
        }

        private void Feedback(string value)
        {
            Label("Feedback", value ?? "");
            Control<TextBlock>("Feedback").Visibility = string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ReleaseHeadset()
        {
            if (headset != null) { headset.Dispose(); headset = null; }
        }

        private void ApplyAppearance(Palette palette)
        {
            Icon oldConnected = connected, oldDisconnected = disconnected;
            connected = DrawIcon(palette.Drawing("AccentText"));
            disconnected = DrawIcon(palette.Drawing("TrayInk"));
            menu.BackColor = palette.Drawing("Surface");
            menu.ForeColor = palette.Drawing("Primary");
            foreach (Forms.ToolStripItem item in menu.Items) item.ForeColor = menu.ForeColor;
            menu.Renderer = new Forms.ToolStripProfessionalRenderer(new MenuColors(palette)) { RoundedEdges = false };
            DrawStatus();
            if (oldConnected != null) oldConnected.Dispose();
            if (oldDisconnected != null) oldDisconnected.Dispose();
        }

        public void Dispose()
        {
            closing = true;
            discovery.Stop();
            refresh.Stop();
            peerRefresh.Stop();
            sliderDelay.Stop();
            appearance.Dispose();
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
            connected.Dispose();
            disconnected.Dispose();
            if (!busy) ReleaseHeadset();
        }

        private static Icon DrawIcon(DrawingColor color)
        {
            using (var bitmap = new Bitmap(32, 32))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (var pen = new System.Drawing.Pen(color, 2.8f))
            using (var fill = new SolidBrush(color))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                pen.StartCap = pen.EndCap = LineCap.Round;
                graphics.DrawArc(pen, 5, 4, 22, 23, 180, 180);
                graphics.DrawLine(pen, 5, 15, 5, 22);
                graphics.DrawLine(pen, 27, 15, 27, 22);
                graphics.FillEllipse(fill, 3.5f, 18, 8, 11);
                graphics.FillEllipse(fill, 20.5f, 18, 8, 11);
                IntPtr handle = bitmap.GetHicon();
                try { using (Icon original = Icon.FromHandle(handle)) return (Icon)original.Clone(); }
                finally { DestroyIcon(handle); }
            }
        }

        private sealed class Change
        {
            public readonly int Page;
            public readonly Action<Headset> Apply;
            public readonly bool DiscardEqDraft;

            public Change(int page, Action<Headset> apply, bool discardEqDraft)
            {
                Page = page;
                Apply = apply;
                DiscardEqDraft = discardEqDraft;
            }
        }

        private sealed class Snapshot
        {
            public int Battery, Timer;
            public Exception Feedback;
            public Noise Noise;
            public Equalizer Equalizer;
            public Connections Connections;
            public int[] Settings;
        }

        [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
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
[assembly: AssemblyDescription("Controles Bluetooth para los MOMENTUM 4")]
[assembly: AssemblyVersion("1.1.1.0")]
[assembly: AssemblyFileVersion("1.1.1.0")]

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
        private Icon disconnected, connected;
        private readonly DispatcherTimer discovery, refresh, sliderDelay;
        private readonly Queue<Tuple<Action<Headset>, bool>> queuedChanges = new Queue<Tuple<Action<Headset>, bool>>();
        private readonly Window window;
        private readonly Slider[] bands = new Slider[5];
        private readonly TextBlock[] bandValues = new TextBlock[5];
        private readonly string[] bandNames = { "63 Hz", "250 Hz", "1 kHz", "4 kHz", "8 kHz" };
        private readonly int[] timerValues = { 0, 900, 1800, 3600 };
        private readonly RadioButton[] timers = new RadioButton[4];

        private Headset headset;
        private ulong address;
        private bool scanning, busy, painting, audioEdited, waitingForSlider, pageRefresh, closing, connectionFailed;
        private int tab, shownTab = -1, lastBattery = -1, previousPodcastMode;
        private DateTime lastHidden = DateTime.MinValue;
        private Forms.Screen screen;
        private bool anchoring;

        public Tray()
        {
            using (Stream xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("MomentumTray.Panel.xaml"))
                window = (Window)XamlReader.Load(xaml);
            window.Deactivated += delegate { if (window.IsVisible) HidePanel(); };
            window.PreviewKeyDown += (sender, args) => { if (args.Key == Key.Escape) { args.Handled = true; HidePanel(); } };
            window.SizeChanged += delegate { window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)Anchor); };
            window.Closing += (sender, args) => { if (!closing) { args.Cancel = true; HidePanel(); } };

            menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
            menu.Items.Add("Abrir panel", null, delegate { ShowPanel(); });
            menu.Items.Add("Bluetooth de Windows", null, delegate { OpenBluetooth(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Salir de Momentum Tray", null, delegate { Application.Current.Shutdown(); });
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
                    DrawPage();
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
                if (painting || headset == null || !level.IsEnabled) return;
                waitingForSlider = true;
                sliderDelay.Stop();
                sliderDelay.Start();
            };
            level.PreviewMouseLeftButtonUp += delegate { if (waitingForSlider) { sliderDelay.Stop(); SendLevel(); } };

            Style chip = (Style)window.Resources["Chip"];
            for (int index = 0; index < timers.Length; index++)
            {
                int seconds = timerValues[index];
                var radio = new RadioButton { GroupName = "Power", Style = chip, Content = seconds == 0 ? "Nunca" : seconds / 60 + " min", Padding = new Thickness(3, 4, 3, 4) };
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
                System.Windows.Automation.AutomationProperties.SetName(bands[index], "Ganancia de " + bandNames[index]);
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
                catch (Exception) { Control<CheckBox>("AutoStart").IsChecked = !desired; Feedback("Windows no pudo guardar el inicio automático."); }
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
                if (closing || address == found) return;
                address = found;
                queuedChanges.Clear();
                lastBattery = -1;
                connectionFailed = false;
                if (!busy) ReleaseHeadset();
                DrawStatus();
                DrawPage();
                if (window.IsVisible) UpdatePanel();
            }
            catch (Exception) { if (!closing && window.IsVisible) Feedback("Windows no pudo consultar Bluetooth."); }
            finally { scanning = false; }
        }

        public void ShowPanel()
        {
            if (closing) return;
            appearance.Refresh();
            if (window.IsVisible) { window.Activate(); return; }
            screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
            connectionFailed = false;
            ReadStartupSetting();
            DrawStatus();
            DrawPage();
            var work = screen.WorkingArea;
            window.Left = work.Right - 390;
            window.Top = work.Bottom - 420;
            window.Show();
            Anchor();
            window.Activate();
            Scan();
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
            if (waitingForSlider && !busy) { sliderDelay.Stop(); SendLevel(); }
            if (!busy) ReleaseHeadset();
            audioEdited = false;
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
            catch (Exception) { Feedback("Windows no pudo abrir su configuración de Bluetooth."); }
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
            if (busy) { sliderDelay.Start(); return; }
            waitingForSlider = false;
            int selected = (int)Math.Round(Control<Slider>("Level").Value);
            UpdatePanel(device => device.Request(0x1a02, (byte)selected));
        }

        private async void UpdatePanel(Action<Headset> change = null, bool discardEqDraft = false)
        {
            if (closing || (!window.IsVisible && change == null) || address == 0) return;
            if (busy)
            {
                if (change == null) pageRefresh = true;
                else queuedChanges.Enqueue(Tuple.Create(change, discardEqDraft));
                return;
            }
            if (waitingForSlider && change == null) return;
            int page = tab;
            ulong currentAddress = address;
            busy = true;
            if (change != null) { Feedback(null); SetPageEnabled(false); }
            Headset device = headset;
            try
            {
                device = await Task.Run(() => device ?? new Headset(currentAddress));
                Snapshot result = await Task.Run(() =>
                {
                    string error = null;
                    if (change != null)
                    {
                        try { change(device); }
                        catch (CommandRejected ex) { error = ex.Message; }
                        catch (InvalidOperationException ex) { error = ex.Message; }
                    }
                    Snapshot snapshot = ReadPage(device, page);
                    snapshot.Feedback = error;
                    return snapshot;
                });
                if (closing || currentAddress != address) return;
                headset = device;
                connectionFailed = false;
                lastBattery = result.Battery;
                if (discardEqDraft && result.Feedback == null) audioEdited = false;
                if (page == tab && !waitingForSlider && queuedChanges.Count == 0) Paint(result, page);
                if (result.Feedback != null) Feedback(result.Feedback);
                DrawStatus();
            }
            catch (CommandRejected ex)
            {
                if (!closing && currentAddress == address)
                {
                    headset = device;
                    shownTab = -1;
                    connectionFailed = headset == null;
                    Feedback(ex.Message);
                    DrawStatus();
                }
            }
            catch (Exception ex)
            {
                if (!closing && currentAddress == address)
                {
                    connectionFailed = true;
                    lastBattery = -1;
                    shownTab = -1;
                    string detail = ex is Win32Exception ? "Código de Bluetooth " + ((Win32Exception)ex).NativeErrorCode + "." : null;
                    if (change != null) Feedback("No se pudo confirmar el cambio en los audífonos. " + detail);
                    DrawStatus();
                }
                if (device != null) device.Dispose();
                headset = null;
            }
            finally
            {
                busy = false;
                if (closing || !window.IsVisible || currentAddress != address)
                {
                    if (device != null && device != headset) device.Dispose();
                    ReleaseHeadset();
                }
                if (!closing)
                {
                    DrawPage();
                    SetPageEnabled(true);
                    bool pending = pageRefresh || page != tab;
                    pageRefresh = false;
                    if (queuedChanges.Count > 0 && address != 0)
                    {
                        var next = queuedChanges.Dequeue();
                        DeferUpdate(next.Item1, next.Item2);
                    }
                    else if (pending && window.IsVisible && !connectionFailed) DeferUpdate(null);
                }
            }
        }

        private void DeferUpdate(Action<Headset> change, bool discardEqDraft = false)
        {
            ulong target = address;
            window.Dispatcher.BeginInvoke((Action)(() => { if (address == target) UpdatePanel(change, discardEqDraft); }));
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

        private void Paint(Snapshot state, int page)
        {
            painting = true;
            try
            {
                shownTab = page;
                switch (page)
                {
                    case 0: PaintNoise(state.Noise); break;
                    case 1: PaintAudio(state.Equalizer); break;
                    case 2: PaintConnections(state.Connections); break;
                    case 3: PaintSettings(state.Settings, state.Timer); break;
                }
            }
            finally { painting = false; }
        }

        private void PaintNoise(Noise noise)
        {
            Control<RadioButton>("Off").Visibility = noise.SupportsOff ? Visibility.Visible : Visibility.Collapsed;
            Control<RadioButton>("Off").IsChecked = noise.Off;
            Control<RadioButton>("Adaptive").IsChecked = !noise.Off && noise.Adaptive;
            Control<RadioButton>("Custom").IsChecked = !noise.Off && !noise.Adaptive;
            var level = Control<Slider>("Level");
            level.Value = noise.Level;
            level.IsEnabled = !noise.Off && !noise.Adaptive;
            DrawLevel();
            Control<RadioButton>("WindOff").IsChecked = noise.Wind == 0;
            Control<RadioButton>("WindMax").IsChecked = noise.Wind == 1;
            Control<RadioButton>("WindAuto").IsChecked = noise.Wind == 2;
            PaintSwitch("PauseTransparency", noise.PauseInTransparency);
        }

        private void DrawLevel()
        {
            int level = (int)Math.Round(Control<Slider>("Level").Value);
            bool adaptive = Control<RadioButton>("Adaptive").IsChecked == true;
            bool off = Control<RadioButton>("Off").IsChecked == true;
            Label("LevelLabel", adaptive ? "Ajuste automático" : off ? "Control de ruido apagado" : level < 50 ? "Cancelación activa" : level > 50 ? "Transparencia" : "Equilibrio");
            Label("LevelValue", adaptive || off || level == 50 ? "" : Math.Abs(level - 50) * 2 + " %");
        }

        private void PaintAudio(Equalizer equalizer)
        {
            Control<StackPanel>("EqualizerControls").Visibility = equalizer == null ? Visibility.Collapsed : Visibility.Visible;
            if (equalizer == null) { Label("EqualizerStatus", "El ecualizador de cinco bandas requiere firmware 3.18 o posterior."); return; }
            Label("EqualizerStatus", equalizer.Mode == 1 ? "Ecualizador activo" : equalizer.Mode == 2 ? "Modo pódcast activo" : equalizer.Mode == 0 ? "Sonido neutro" : "Otro modo de sonido activo");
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

        private void PaintConnections(Connections connections)
        {
            StackPanel rows = Control<StackPanel>("Peers");
            rows.Children.Clear();
            int count = connections.Peers.FindAll(peer => peer.Connected).Count;
            Label("DevicesStatus", connections.Peers.Count == 0 ? "Los audífonos no devolvieron dispositivos vinculados." : count == 1 ? "1 dispositivo conectado" : count + " dispositivos conectados");
            foreach (Peer peer in connections.Peers)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var names = new StackPanel { Margin = new Thickness(0, 4, 7, 4) };
                bool computer = connections.Self == peer.Index;
                names.Children.Add(new TextBlock { Text = computer ? "Este PC" : peer.Name, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                var status = new TextBlock { Text = peer.Connected ? "Conectado" : "Vinculado", FontSize = 11, Margin = new Thickness(0, 1, 0, 0) };
                status.SetResourceReference(TextBlock.ForegroundProperty, peer.Connected ? "AccentText" : "Muted");
                names.Children.Add(status);
                row.Children.Add(names);
                if (!computer && connections.Self >= 0)
                {
                    var action = new Button { Content = peer.Connected ? "Desconectar" : "Conectar", VerticalAlignment = VerticalAlignment.Center, Style = (Style)window.Resources["Button"] };
                    action.Click += delegate { UpdatePanel(device => device.SetPeer(peer)); };
                    Grid.SetColumn(action, 1);
                    row.Children.Add(action);
                }
                rows.Children.Add(row);
            }
        }

        private void PaintSettings(int[] settings, int timer)
        {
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
            icon.Text = online ? (measured ? "MOMENTUM 4 · " + lastBattery + " %" : "MOMENTUM 4 · Bluetooth conectado") : "Momentum Tray · Sin conexión";
            Control<System.Windows.Shapes.Path>("BluetoothMark").Visibility = online ? Visibility.Visible : Visibility.Collapsed;
            Label("Status", online ? "Bluetooth" : "Sin conexión");
            Control<StackPanel>("ConnectionStatus").ToolTip = online && connectionFailed ? "Bluetooth conectado. El control de los audífonos no responde." : null;
            Control<StackPanel>("BatteryStatus").Visibility = online ? Visibility.Visible : Visibility.Collapsed;
            Control<System.Windows.Shapes.Rectangle>("BatteryFill").Width = measured ? lastBattery * 0.08 : 0;
            Label("Battery", measured ? lastBattery + " %" : "—");
        }

        private void DrawPage()
        {
            bool ready = headset != null && address != 0 && shownTab == tab;
            Control<Border>("NoisePane").Visibility = tab == 0 && ready ? Visibility.Visible : Visibility.Collapsed;
            Control<Border>("AudioPane").Visibility = tab == 1 && ready ? Visibility.Visible : Visibility.Collapsed;
            Control<Border>("DevicesPane").Visibility = tab == 2 && ready ? Visibility.Visible : Visibility.Collapsed;
            Control<Border>("SettingsPane").Visibility = tab == 3 ? Visibility.Visible : Visibility.Collapsed;
            Control<StackPanel>("HeadsetSwitches").Visibility = tab == 3 && ready ? Visibility.Visible : Visibility.Collapsed;
            Control<Border>("UnavailablePane").Visibility = !ready && tab != 3 ? Visibility.Visible : Visibility.Collapsed;
            Label("UnavailableTitle", address == 0 ? "Esperando los audífonos" : connectionFailed ? "Control Bluetooth no disponible" : "Consultando los audífonos…");
            Label("UnavailableText", address == 0 ? "Conecta tus MOMENTUM 4 por Bluetooth para habilitar los controles." : connectionFailed ? "Cierra Smart Control Plus si está abierto en el teléfono. El panel reintenta automáticamente." : "Leyendo los ajustes guardados en tus MOMENTUM 4.");
            Control<Button>("OpenBluetooth").Visibility = address == 0 || connectionFailed ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SetPageEnabled(bool enabled)
        {
            Control<Border>("NoisePane").IsEnabled = enabled;
            Control<Border>("AudioPane").IsEnabled = enabled;
            Control<Border>("DevicesPane").IsEnabled = enabled;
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
            shownTab = -1;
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

        private sealed class Snapshot
        {
            public int Battery, Timer;
            public string Feedback;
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

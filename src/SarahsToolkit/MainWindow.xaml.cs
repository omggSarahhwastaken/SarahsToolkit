using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using SarahsToolkit.Models;
using SarahsToolkit.Services;

namespace SarahsToolkit
{
    public partial class MainWindow : Window
    {
        private readonly TweakService _tweaks = new TweakService();
        private readonly CleanupService _cleanup = new CleanupService();
        private readonly CleanHistoryService _cleanHistory = new CleanHistoryService();
        private readonly DiagnosticsService _diag = new DiagnosticsService();
        private List<StartupEntry> _startupEntries = new List<StartupEntry>();
        private List<ScheduledTaskEntry> _scheduledTasks = new List<ScheduledTaskEntry>();
        private readonly DebloatService _debloat = new DebloatService();
        private readonly ServiceOptimizerService _services = new ServiceOptimizerService();
        private readonly ToolsService _tools = new ToolsService();
        private readonly UpdateService _updates = new UpdateService();
        private readonly PerformanceTrackerService _perf = new PerformanceTrackerService();
        private readonly SettingsService _settings = new SettingsService();
        private readonly DuplicateFinderService _dups = new DuplicateFinderService();
        private List<DuplicateGroup> _dupGroups = new List<DuplicateGroup>();
        private CancellationTokenSource _dupCts;
        // Last completed clean, for the shareable report.
        private string _reportMode = "";
        private long _reportBytes, _reportFiles, _reportSkipped;
        private double _reportSeconds;
        private DateTime _reportDate;
        private List<Tuple<string, long, long, long, string>> _reportCats = new List<Tuple<string, long, long, long, string>>();
        private bool _applyingSettings;
        private DispatcherTimer _perfTimer;
        private bool _perfSampling;
        private System.Windows.Forms.NotifyIcon _tray;
        private bool _allowClose;
        // Stops the wake watcher when the window is really closing. Read
        // on the watcher thread, written on the UI thread.
        private volatile bool _wakeStop;

        private List<TweakDefinition> _tweakDefs = new List<TweakDefinition>();
        // tweak id -> names of other tweaks that write the same registry value
        // with different data (the last one applied wins).
        private readonly Dictionary<string, List<string>> _tweakConflicts =
            new Dictionary<string, List<string>>();
        private List<PresetDefinition> _presetDefs = new List<PresetDefinition>();
        private readonly PresetService _presets = new PresetService();
        private readonly Dictionary<string, TextBlock> _presetRatingLabels =
            new Dictionary<string, TextBlock>();
        private List<DebloatApp> _debloatApps = new List<DebloatApp>();
        // True when the debloat list failed to load (finding 9): the
        // Debloat page must say so instead of "all good, none installed".
        private bool _debloatLoadFailed;
        private List<ServiceDefinition> _serviceDefs = new List<ServiceDefinition>();
        private readonly List<Tuple<CheckBox, TextBlock>> _serviceRows = new List<Tuple<CheckBox, TextBlock>>();
        private bool _servicesRefreshed = false;
        private bool _dashboardLoaded = false;
        private readonly GameFeedService _games = new GameFeedService();
        private readonly VitalsService _vitals = new VitalsService();
        private readonly HealthService _health = new HealthService();
        // AI tab (right rail): nothing AI-related loads at startup.
        // Specs are fetched the first time the tab is opened (or Ask is
        // pressed), and tweak states are only read when a plan is built
        // — the tab costs nothing while the Releases tab is showing.
        private readonly AiPlanService _aiPlan = new AiPlanService();
        private Task _aiSpecsTask;
        private bool _aiSpecsLoaded;
        private DashboardSnapshot _aiSnap;
        private bool _aiHasBattery;
        private readonly List<Tuple<CheckBox, AiPlanItem>> _aiPlanRows =
            new List<Tuple<CheckBox, AiPlanItem>>();
        private readonly BootService _boot = new BootService();
        private bool _healthLoaded;
        private DateTime _healthScoreAt = DateTime.MinValue;
        private int _healthScore = -1;
        private DateTime _bootStatsAt = DateTime.MinValue;
        private DispatcherTimer _dashTimer;
        private bool _dashboardLoading;
        private CancellationTokenSource _cleanCts;
        // True while an analyze or clean is running (finding 4): a
        // scheduled clean must not start on top of a manual one.
        private bool _cleanRunning;
        private bool _buildingUi;

        private class CategoryAnalysis
        {
            public CleanupCategory Cat;
            public long Bytes;
            public long Files;
            public CheckBox Box;
        }
        private List<CategoryAnalysis> _analyses = new List<CategoryAnalysis>();

        private DispatcherTimer _gaugeTimer;
        private double _gaugeCurrent;
        private double _gaugeTarget;
        private const double GaugeMaxMbps = 1000;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute,
            ref int pvAttribute, int cbAttribute);
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
            SourceInitialized += MainWindow_SourceInitialized;
            StateChanged += MainWindow_StateChanged;
            MainWindow_StateChanged(null, null);
            // Restore the window where the user left it (size, position,
            // maximized) instead of always opening 1340x700 centered.
            _settings.Load();
            RestoreWindowGeometry();
            // Let Windows shut down / restart without being trapped in the tray.
            Application.Current.SessionEnding += (s, e) => _allowClose = true;
        }

        // ---------- Window geometry (remember size & position) ----------

        private void RestoreWindowGeometry()
        {
            var s = _settings.Settings;
            var wa = SystemParameters.WorkArea; // primary monitor, in DIPs
            if (!s.WindowGeometrySaved)
            {
                // No saved position: center on the primary monitor.
                // (CenterScreen would center on the monitor with the
                // mouse cursor instead — the splash did exactly that.)
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
                Top = (SystemParameters.PrimaryScreenHeight - Height) / 2;
                return;
            }
            double w = Math.Max(s.WindowWidth, MinWidth);
            double h = Math.Max(s.WindowHeight, MinHeight);
            // All windows start on the main monitor: clamp the saved
            // position into the primary monitor's working area (keeps
            // the size). A window last closed on the other monitor
            // comes back on the main one instead.
            w = Math.Min(w, wa.Width);
            h = Math.Min(h, wa.Height);
            double left = Math.Max(wa.Left, Math.Min(s.WindowLeft, wa.Right - w));
            double top = Math.Max(wa.Top, Math.Min(s.WindowTop, wa.Bottom - h));
            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = w;
            Height = h;
            Left = left;
            Top = top;
            if (s.WindowMaximized) WindowState = WindowState.Maximized;
        }

        private void SaveWindowGeometry()
        {
            if (WindowState == WindowState.Minimized) return;
            // When maximized, save the normal (restore) bounds, not the
            // maximized ones, so the next launch restores the right size.
            Rect bounds = WindowState == WindowState.Maximized
                ? RestoreBounds
                : new Rect(Left, Top, Width, Height);
            var s = _settings.Settings;
            s.WindowWidth = bounds.Width;
            s.WindowHeight = bounds.Height;
            s.WindowLeft = bounds.Left;
            s.WindowTop = bounds.Top;
            s.WindowMaximized = WindowState == WindowState.Maximized;
            s.WindowGeometrySaved = true;
            _settings.Save();
        }

        // ---------- System tray ----------

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_allowClose)
            {
                _wakeStop = true;
                SaveWindowGeometry();
                if (_tray != null) { _tray.Dispose(); _tray = null; }
                try { _vitals.Dispose(); } catch { }
                base.OnClosing(e);
                return;
            }
            // Closing the window parks the app in the tray instead of exiting,
            // unless the user turned that off in Settings.
            if (!_settings.Settings.MinimizeToTray)
            {
                _wakeStop = true;
                SaveWindowGeometry();
                if (_tray != null) { _tray.Dispose(); _tray = null; }
                try { _vitals.Dispose(); } catch { }
                base.OnClosing(e);
                return;
            }
            e.Cancel = true;
            SaveWindowGeometry();
            Hide();
            EnsureTrayIcon();
            _tray.Visible = true;
            // The balloon explains the tray once, ever. It used to fire on
            // every close, so the first few closes spammed it.
            if (!_settings.Settings.TrayBalloonShown)
            {
                _tray.ShowBalloonTip(3000, "Sarah's Toolkit",
                    "Still running. Double-click the tray icon to reopen, or right-click it to exit.",
                    System.Windows.Forms.ToolTipIcon.Info);
                _settings.Settings.TrayBalloonShown = true;
                _settings.Save();
            }
        }

        private void EnsureTrayIcon()
        {
            if (_tray != null) return;
            _tray = new System.Windows.Forms.NotifyIcon();
            try
            {
                // Environment.ProcessPath works for single-file apps, where
                // Assembly.Location returns an empty string.
                string exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                    _tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            }
            catch { }
            _tray.Text = "Sarah's Toolkit";
            _tray.DoubleClick += (s, a) => ShowFromTray();
            var menu = new System.Windows.Forms.ContextMenuStrip();
            var showItem = new System.Windows.Forms.ToolStripMenuItem("Show Sarah's Toolkit");
            showItem.Click += (s, a) => ShowFromTray();
            var exitItem = new System.Windows.Forms.ToolStripMenuItem("Exit");
            exitItem.Click += (s, a) =>
            {
                _allowClose = true;
                if (_tray != null) { _tray.Dispose(); _tray = null; }
                Application.Current.Shutdown();
            };
            menu.Items.Add(showItem);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(exitItem);
            _tray.ContextMenuStrip = menu;
        }

        private void ShowFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (_tray != null) _tray.Visible = false;
            Activate();
        }

        // Watches the named wake event a second launch signals. A
        // background thread, so it never keeps the process alive on a
        // real exit; it stops when the window really closes (_wakeStop).
        // The window stays alive while parked in the tray, so the watcher
        // keeps running there — that is what brings the window back when
        // the user reopens the app and the tray icon is buried in the
        // Windows 11 overflow.
        private void StartWakeWatcher()
        {
            var wake = App.WakeEvent;
            if (wake == null) return;
            var thread = new Thread(() =>
            {
                while (!_wakeStop)
                {
                    try
                    {
                        if (!wake.WaitOne()) break;
                    }
                    catch { break; }
                    if (_wakeStop) break;
                    try { Dispatcher.Invoke(() => { if (!_wakeStop) ShowFromTray(); }); }
                    catch { break; }
                }
            })
            { IsBackground = true, Name = "WakeWatcher" };
            thread.Start();
        }

        private void MainWindow_SourceInitialized(object sender, EventArgs e)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                // Dark title bar to match the app theme (Windows 10 1809+).
                // The window icon (app.ico) is left alone so it shows in the title bar.
                int dark = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE,
                    ref dark, sizeof(int));
                // Borderless window: edge resizing + maximized-to-work-area
                // are handled in WndProc (the OS provides neither without
                // standard chrome).
                _hwndSource = HwndSource.FromHwnd(hwnd);
                _hwndSource?.AddHook(WndProc);
            }
            catch
            {
                // Cosmetic only; the app works fine without it.
            }
        }

        private HwndSource _hwndSource;

        [StructLayout(LayoutKind.Sequential)]
        private struct WinPoint { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public WinPoint ptReserved;
            public WinPoint ptMaxSize;
            public WinPoint ptMaxPosition;
            public WinPoint ptMinTrackSize;
            public WinPoint ptMaxTrackSize;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct WinRect { public int left; public int top; public int right; public int bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int cbSize;
            public WinRect rcMonitor;
            public WinRect rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_NCHITTEST = 0x0084;
            const int WM_GETMINMAXINFO = 0x0024;
            const int HTCLIENT = 1, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12,
                      HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15,
                      HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
            if (msg == WM_GETMINMAXINFO)
            {
                try
                {
                    var mmi = (MinMaxInfo)Marshal.PtrToStructure(lParam, typeof(MinMaxInfo));
                    IntPtr monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
                    var info = new MonitorInfo { cbSize = Marshal.SizeOf(typeof(MonitorInfo)) };
                    if (GetMonitorInfo(monitor, ref info))
                    {
                        // Maximized = work area only, so the taskbar stays visible.
                        mmi.ptMaxPosition.x = info.rcWork.left - info.rcMonitor.left;
                        mmi.ptMaxPosition.y = info.rcWork.top - info.rcMonitor.top;
                        mmi.ptMaxSize.x = info.rcWork.right - info.rcWork.left;
                        mmi.ptMaxSize.y = info.rcWork.bottom - info.rcWork.top;
                    }
                    Marshal.StructureToPtr(mmi, lParam, true);
                }
                catch { }
                handled = true;
                return IntPtr.Zero;
            }
            if (msg == WM_NCHITTEST && WindowState != WindowState.Maximized)
            {
                int x = (short)(lParam.ToInt32() & 0xFFFF);
                int y = (short)((lParam.ToInt32() >> 16) & 0xFFFF);
                Point p = PointFromScreen(new Point(x, y));
                const double edge = 8;
                bool left = p.X <= edge, right = p.X >= ActualWidth - edge;
                bool top = p.Y <= edge, bottom = p.Y >= ActualHeight - edge;
                int hit = HTCLIENT;
                if (top && left) hit = HTTOPLEFT;
                else if (top && right) hit = HTTOPRIGHT;
                else if (bottom && left) hit = HTBOTTOMLEFT;
                else if (bottom && right) hit = HTBOTTOMRIGHT;
                else if (left) hit = HTLEFT;
                else if (right) hit = HTRIGHT;
                else if (top) hit = HTTOP;
                else if (bottom) hit = HTBOTTOM;
                if (hit != HTCLIENT)
                {
                    handled = true;
                    return (IntPtr)hit;
                }
            }
            return IntPtr.Zero;
        }

        // ---------- Custom title bar ----------

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                ToggleMaximize();
                return;
            }
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                if (WindowState == WindowState.Maximized)
                {
                    // Native behaviour: dragging a maximized window
                    // restores it under the cursor and follows the drag
                    // (how you move it to another monitor). DragMove
                    // alone does nothing when maximized (finding 7).
                    Point rel = e.GetPosition(this);
                    Point screen = PointToScreen(rel);
                    double fracX = ActualWidth > 0 ? rel.X / ActualWidth : 0.5;
                    WindowState = WindowState.Normal;
                    Left = screen.X - RestoreBounds.Width * fracX;
                    Top = screen.Y - rel.Y;
                }
                DragMove();
            }
        }

        private void ToggleMaximize()
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal : WindowState.Maximized;
        }

        private void TitleMin_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void TitleMax_Click(object sender, RoutedEventArgs e)
        {
            ToggleMaximize();
        }

        private void TitleClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void MainWindow_StateChanged(object sender, EventArgs e)
        {
            bool max = WindowState == WindowState.Maximized;
            if (WindowBorder != null)
            {
                // Square corners when maximized (rounded corners would show
                // the desktop through the gaps at the screen edges).
                WindowBorder.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(8);
                WindowBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
            }
            if (TitleMaxButton != null)
            {
                TitleMaxButton.Content = max ? "\uE923" : "\uE922"; // restore : maximize
                TitleMaxButton.ToolTip = max ? "Restore" : "Maximize";
            }
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // A second launch signals the wake event; this watcher is what
            // brings the window back when it is parked in the tray.
            StartWakeWatcher();

            // Clean up the update installer the updater left in %TEMP% — it has
            // already installed by the time the app relaunches. Best effort.
            try
            {
                string leftover = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "SarahsToolkitSetup_update.exe");
                if (System.IO.File.Exists(leftover))
                {
                    try { System.IO.File.Delete(leftover); } catch { }
                }
            }
            catch { }

            try
            {
                string v = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3);
                string vt = "v" + (string.IsNullOrEmpty(v) ? "1.0.0" : v);
                VersionText.Text = vt;
                RailVersionText.Text = vt;
            }
            catch
            {
                VersionText.Text = "v1.0.0";
                RailVersionText.Text = "v1.0.0";
            }

            try
            {
                _tweakDefs = _tweaks.LoadTweaks();
                BuildConflictMap();
                BuildTweakTab(OptimizePanel, new[] { "Privacy", "Gaming", "Performance", "Network", "Power", "AI", "GPU" });
                BuildTweakTab(CustomizePanel, new[] { "Theme", "Taskbar", "Explorer", "Start" });
                BuildTweakTab(SecurityTweaksPanel, new[] { "Security" });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to load tweaks: " + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            try
            {
                _presetDefs = _presets.LoadPresets();
                BuildPresetsTab();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to load presets: " + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            try
            {
                _debloatApps = _debloat.LoadApps();
                BuildDebloatList();
            }
            catch (Exception ex)
            {
                _debloatLoadFailed = true;
                MessageBox.Show("Failed to load debloat list: " + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            try
            {
                _serviceDefs = _services.LoadDefinitions();
                BuildServicesList();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to load service list: " + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            // Performance tracker: sample every 15s, log only while a known game runs.
            _perfTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _perfTimer.Tick += PerfTimer_Tick;
            _perfTimer.Start();

            DrawGauge(0);
            SetStatus("Ready.");
            await RefreshDebloatInstalledAsync();

            // Settings: load, apply, and honor the startup-page choice.
            _settings.Load();
            if (_settings.HadFile && !_settings.LoadedOk)
                SetStatus("Your settings file couldn't be read, so defaults are loaded and " +
                    "won't be saved over it. Use Settings > Reset to start a fresh config.");
            ApplySettings();

            // Silent update check on every launch (unless disabled in Settings):
            // only speaks up if an update exists.
            if (_settings.Settings.CheckUpdatesOnLaunch)
                await CheckForUpdatesOnLaunchAsync();

            // Home dashboard: load on launch (Nav_Checked can fire before the pages
            // exist, so it can't be trusted to do the first load) and keep it live
            // with a 1-second refresh while Home is visible.
            // Each step is independent: a failure in the snapshot, the feed or
            // the timer must not take the others down (v2.7.7 left the feed
            // empty and the live vitals stuck when startup aborted early).
            // The timer starts first so the vitals run even if the snapshot
            // or the feed is slow or fails.
            _dashboardLoaded = true;
            try
            {
                _dashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _dashTimer.Tick += DashTimer_Tick;
                _dashTimer.Start();
            }
            catch (Exception ex)
            {
                SetStatus("Live vitals unavailable: " + ex.Message);
            }
            try
            {
                await LoadDashboardAsync();
            }
            catch (Exception ex)
            {
                SetStatus("System info unavailable: " + ex.Message);
            }
            try
            {
                BuildGameFeed();
            }
            catch (Exception ex)
            {
                SetStatus("Game feed unavailable: " + ex.Message);
            }

            // Open on the user's chosen page.
            if (_settings.Settings.DefaultPage == "Last" &&
                !string.IsNullOrEmpty(_settings.Settings.LastPage) &&
                _settings.Settings.LastPage != "Home")
                NavigateToPage(_settings.Settings.LastPage);

            // Startup work is done: the splash can close (it also has an
            // 8-second cap in App, so a slow step can't hold it forever).
            try { StartupComplete?.Invoke(this, EventArgs.Empty); } catch { }

            // Scheduled cleaning runs after the splash has closed, in the
            // background, so it never holds up launch.
            _ = RunScheduledCleanIfDueAsync();
        }

        /// <summary>Raised when the first-launch work in MainWindow_Loaded finishes.</summary>
        public event EventHandler StartupComplete;

        // ---------- Navigation ----------

        private async void Nav_Checked(object sender, RoutedEventArgs e)
        {
            var rb = sender as RadioButton;
            if (rb == null || rb.IsChecked != true) return;
            // Fires during InitializeComponent before the pages exist.
            if (PageDashboard == null || PageHost == null) return;

            PageDashboard.Visibility = Visibility.Collapsed;
            PageHealth.Visibility = Visibility.Collapsed;
            PageCleanup.Visibility = Visibility.Collapsed;
            PageSchedule.Visibility = Visibility.Collapsed;
            PageDebloat.Visibility = Visibility.Collapsed;
            PageServices.Visibility = Visibility.Collapsed;
            PageOptimize.Visibility = Visibility.Collapsed;
            PagePresets.Visibility = Visibility.Collapsed;
            PageCustomize.Visibility = Visibility.Collapsed;
            PageNetwork.Visibility = Visibility.Collapsed;
            PageSecurity.Visibility = Visibility.Collapsed;
            PageTools.Visibility = Visibility.Collapsed;
            PageDev.Visibility = Visibility.Collapsed;
            PageAbout.Visibility = Visibility.Collapsed;
            PageSettings.Visibility = Visibility.Collapsed;

            // Remember where the user was, for the "last page" startup option.
            _settings.Settings.LastPage = rb.Content.ToString();
            _settings.Save();

            switch (rb.Name)
            {
                case "NavDashboard":
                    PageDashboard.Visibility = Visibility.Visible;
                    PageTitle.Text = "Home";
                    PageSubtitle.Text = "System overview";
                    if (!_dashboardLoaded)
                    {
                        _dashboardLoaded = true;
                        await LoadDashboardAsync();
                    }
                    break;
                case "NavHealth":
                    PageHealth.Visibility = Visibility.Visible;
                    PageTitle.Text = "Health";
                    PageSubtitle.Text = "Battery, storage and system maintenance";
                    if (!_healthLoaded)
                    {
                        _healthLoaded = true;
                        _ = LoadHealthAsync();
                    }
                    break;
                case "NavCleanup":
                    PageCleanup.Visibility = Visibility.Visible;
                    PageTitle.Text = "Cleanup";
                    PageSubtitle.Text = "Temporary files and caches";
                    break;
                case "NavSchedule":
                    PageSchedule.Visibility = Visibility.Visible;
                    PageTitle.Text = "Schedule";
                    PageSubtitle.Text = "Automatic cleaning and freed space";
                    RefreshSchedulePage();
                    break;
                case "NavDebloat":
                    PageDebloat.Visibility = Visibility.Visible;
                    PageTitle.Text = "Debloat";
                    PageSubtitle.Text = "Remove unwanted preinstalled apps";
                    break;
                case "NavServices":
                    PageServices.Visibility = Visibility.Visible;
                    PageTitle.Text = "Services";
                    PageSubtitle.Text = "Trim unnecessary Windows services";
                    if (!_servicesRefreshed)
                    {
                        _servicesRefreshed = true;
                        await RefreshServiceStatesAsync();
                    }
                    break;
                case "NavOptimize":
                    PageOptimize.Visibility = Visibility.Visible;
                    PageTitle.Text = "Optimize";
                    PageSubtitle.Text = "Privacy, gaming and performance tweaks";
                    break;
                case "NavPresets":
                    PagePresets.Visibility = Visibility.Visible;
                    PageTitle.Text = "Presets";
                    PageSubtitle.Text = "One-click tweak bundles";
                    RefreshPresetRatings();
                    break;
                case "NavCustomize":
                    PageCustomize.Visibility = Visibility.Visible;
                    PageTitle.Text = "Customize";
                    PageSubtitle.Text = "Theme, taskbar, Explorer and Start";
                    break;
                case "NavNetwork":
                    PageNetwork.Visibility = Visibility.Visible;
                    PageTitle.Text = "Network";
                    PageSubtitle.Text = "DNS, speed test and rescue";
                    break;
                case "NavSecurity":
                    PageSecurity.Visibility = Visibility.Visible;
                    PageTitle.Text = "Security";
                    PageSubtitle.Text = "Defender exclusions";
                    RefreshDefenderPanel();
                    break;
                case "NavTools":
                    PageTools.Visibility = Visibility.Visible;
                    PageTitle.Text = "Tools";
                    PageSubtitle.Text = "Diagnostics and system utilities";
                    RefreshMemoryLabel();
                    break;
                case "NavDev":
                    PageDev.Visibility = Visibility.Visible;
                    PageTitle.Text = "Dev";
                    PageSubtitle.Text = "Validation suite for the app itself";
                    break;
                case "NavAbout":
                    PageAbout.Visibility = Visibility.Visible;
                    PageTitle.Text = "About";
                    PageSubtitle.Text = "Sarah's Toolkit";
                    break;
                case "NavSettings":
                    PageSettings.Visibility = Visibility.Visible;
                    PageTitle.Text = "Settings";
                    PageSubtitle.Text = "Appearance and behavior";
                    RefreshStorageLabel();
                    break;
            }

            // Short fade + slide so page switches don't snap.
            foreach (var child in PageHost.Children)
            {
                if (child is Grid page && page.Visibility == Visibility.Visible)
                {
                    AnimatePageIn(page);
                    break;
                }
            }
        }

        private static void AnimatePageIn(UIElement page)
        {
            page.Opacity = 0;
            var slide = new TranslateTransform(10, 0);
            page.RenderTransform = slide;
            page.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
            slide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(150))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        }

        // ---------- Settings ----------

        private void ApplySettings()
        {
            _applyingSettings = true;
            try
            {
                ApplyGuiScale();
                ApplyAccent();
                _perf.Fahrenheit = _settings.Settings.TempFahrenheit;
                ApplyStartWithWindows();

                SettingsScaleCombo.SelectedIndex = ScaleToIndex(_settings.Settings.GuiScale);
                SettingsTrayCheck.IsChecked = _settings.Settings.MinimizeToTray;
                SettingsUpdatesCheck.IsChecked = _settings.Settings.CheckUpdatesOnLaunch;
                SettingsStartupCheck.IsChecked = _settings.Settings.StartWithWindows;
                SettingsDefaultPageCombo.SelectedIndex =
                    _settings.Settings.DefaultPage == "Last" ? 1 : 0;
                SettingsTempCombo.SelectedIndex =
                    _settings.Settings.TempFahrenheit ? 1 : 0;
                PerfTrackEnabled.IsChecked = _settings.Settings.LogPerformance;
                UpdatePerfBaselineLabel();
            }
            catch (Exception ex)
            {
                // Applying settings must never break launch: the dashboard,
                // the game feed and the live vitals all start after this.
                SetStatus("Settings couldn't be fully applied: " + ex.Message);
            }
            finally { _applyingSettings = false; }
        }

        private static int ScaleToIndex(double scale)
        {
            double[] steps = { 0.8, 0.9, 1.0, 1.1, 1.25, 1.5 };
            int best = 2;
            for (int i = 0; i < steps.Length; i++)
                if (Math.Abs(steps[i] - scale) < Math.Abs(steps[best] - scale)) best = i;
            return best;
        }

        private void ApplyGuiScale()
        {
            double s = _settings.Settings.GuiScale;
            if (RootGrid != null)
                RootGrid.LayoutTransform = new ScaleTransform(s, s);
        }

        // ---------- Accent colour ----------

        private class AccentTheme
        {
            public string Name;
            public string Base, Hover, Deep, Light, Selection;
        }

        // Base / hover / deep / light / selection. Purple is the original
        // palette, kept pixel-identical so existing users see no change.
        private static readonly AccentTheme[] AccentThemes = new[]
        {
            new AccentTheme { Name = "Purple", Base = "#8B5CF6", Hover = "#A78BFA", Deep = "#6D28D9", Light = "#C4B5FD", Selection = "#2E2A52" },
            new AccentTheme { Name = "Pink", Base = "#EC4899", Hover = "#F472B6", Deep = "#BE185D", Light = "#F9A8D4", Selection = "#3A2233" },
            new AccentTheme { Name = "Cyan", Base = "#06B6D4", Hover = "#22D3EE", Deep = "#0E7490", Light = "#A5F3FC", Selection = "#1D3238" },
            new AccentTheme { Name = "Green", Base = "#22C55E", Hover = "#4ADE80", Deep = "#15803D", Light = "#BBF7D0", Selection = "#1E3327" },
            new AccentTheme { Name = "Orange", Base = "#F97316", Hover = "#FB923C", Deep = "#C2410C", Light = "#FED7AA", Selection = "#3A2A1E" },
            new AccentTheme { Name = "Red", Base = "#EF4444", Hover = "#F87171", Deep = "#B91C1C", Light = "#FECACA", Selection = "#3A2226" },
        };

        private void ApplyAccent()
        {
            // The accent is cosmetic: if anything goes wrong here, keep the
            // default purple and never let it break launch (ApplySettings
            // runs before the dashboard, the game feed and the live vitals).
            try
            {
                string hex = _settings.Settings.AccentColor;
                AccentTheme theme = null;
                foreach (var t in AccentThemes)
                    if (string.Equals(t.Base, hex, StringComparison.OrdinalIgnoreCase))
                    {
                        theme = t;
                        break;
                    }
                if (theme == null)
                {
                    // Unknown or corrupt value: fall back to purple and fix the
                    // stored setting so it doesn't keep failing.
                    theme = AccentThemes[0];
                    _settings.Settings.AccentColor = theme.Base;
                    _settings.Save();
                }
                // Mutating the shared brushes re-themes every control that uses
                // them (buttons, toggles, nav indicator, gauge, selection).
                var res = Application.Current.Resources;
                SetBrushColor(res, "DkAccentBrush", theme.Base);
                SetBrushColor(res, "DkAccentHoverBrush", theme.Hover);
                SetBrushColor(res, "DkAccentDeepBrush", theme.Deep);
                SetBrushColor(res, "DkAccentLightBrush", theme.Light);
                SetBrushColor(res, "DkSelectionBrush", theme.Selection);
                res["DkAccent"] = ParseColor(theme.Base);
                res["DkAccentHover"] = ParseColor(theme.Hover);
                res["DkAccentDeep"] = ParseColor(theme.Deep);
                res["DkAccentLight"] = ParseColor(theme.Light);
                res["DkSelection"] = ParseColor(theme.Selection);
                // The CPU sparkline uses a hardcoded purple in XAML; follow the accent.
                if (VitalCpuGraph != null) VitalCpuGraph.LineColor = ParseColor(theme.Base);
                UpdateAccentSwatches(theme.Base);
            }
            catch { /* default purple stays; the accent picker can retry */ }
        }

        private static void SetBrushColor(ResourceDictionary res, string key, string hex)
        {
            var brush = res[key] as SolidColorBrush;
            if (brush != null) brush.Color = ParseColor(hex);
        }

        private static Color ParseColor(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }

        private void UpdateAccentSwatches(string selectedHex)
        {
            var swatches = new[]
            {
                AccentSwatchPurple, AccentSwatchPink, AccentSwatchCyan,
                AccentSwatchGreen, AccentSwatchOrange, AccentSwatchRed
            };
            var selectedBorder = (Brush)Application.Current.Resources["DkTextBrush"];
            var normalBorder = (Brush)Application.Current.Resources["DkBorderBrush"];
            foreach (var b in swatches)
            {
                if (b == null) continue;
                bool sel = string.Equals(b.Tag as string, selectedHex, StringComparison.OrdinalIgnoreCase);
                b.Content = sel ? "✓" : "";
                b.BorderBrush = sel ? selectedBorder : normalBorder;
                b.BorderThickness = sel ? new Thickness(2) : new Thickness(1);
            }
        }

        private void AccentSwatch_Click(object sender, RoutedEventArgs e)
        {
            var b = sender as Button;
            if (b == null) return;
            _settings.Settings.AccentColor = b.Tag as string;
            _settings.Save();
            ApplyAccent();
        }

        private void ApplyStartWithWindows()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (_settings.Settings.StartWithWindows)
                    {
                        key.SetValue("SarahsToolkit",
                            "\"" + Process.GetCurrentProcess().MainModule.FileName + "\"");
                        // Clear any "disabled in Task Manager" flag, so ON really means ON.
                        using (var approved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", true))
                            approved?.DeleteValue("SarahsToolkit", false);
                    }
                    else if (key.GetValue("SarahsToolkit") != null)
                        key.DeleteValue("SarahsToolkit");
                }
            }
            catch { }
        }

        private void NavigateToPage(string pageName)
        {
            RadioButton target;
            switch (pageName)
            {
                case "Cleanup": target = NavCleanup; break;
                case "Schedule": target = NavSchedule; break;
                case "Debloat": target = NavDebloat; break;
                case "Services": target = NavServices; break;
                case "Optimize": target = NavOptimize; break;
                case "Health": target = NavHealth; break;
                case "Presets": target = NavPresets; break;
                case "Customize": target = NavCustomize; break;
                case "Network": target = NavNetwork; break;
                case "Security": target = NavSecurity; break;
                case "Tools": target = NavTools; break;
                case "Dev": target = NavDev; break;
                case "About": target = NavAbout; break;
                case "Settings": target = NavSettings; break;
                default: target = NavDashboard; break;
            }
            if (target != null) target.IsChecked = true;
        }

        private void SettingsScale_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_applyingSettings || SettingsScaleCombo.SelectedIndex < 0) return;
            double[] steps = { 0.8, 0.9, 1.0, 1.1, 1.25, 1.5 };
            _settings.Settings.GuiScale = steps[SettingsScaleCombo.SelectedIndex];
            _settings.Save();
            ApplyGuiScale();
        }

        private void SettingsFlag_Changed(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            if (sender == SettingsTrayCheck)
                _settings.Settings.MinimizeToTray = SettingsTrayCheck.IsChecked == true;
            else if (sender == SettingsUpdatesCheck)
                _settings.Settings.CheckUpdatesOnLaunch = SettingsUpdatesCheck.IsChecked == true;
            _settings.Save();
        }

        private void SettingsStartup_Changed(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            _settings.Settings.StartWithWindows = SettingsStartupCheck.IsChecked == true;
            _settings.Save();
            ApplyStartWithWindows();
        }

        private void SettingsDefaultPage_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_applyingSettings || SettingsDefaultPageCombo.SelectedIndex < 0) return;
            _settings.Settings.DefaultPage =
                SettingsDefaultPageCombo.SelectedIndex == 1 ? "Last" : "Home";
            _settings.Save();
        }

        private void SettingsTemp_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_applyingSettings || SettingsTempCombo.SelectedIndex < 0) return;
            _settings.Settings.TempFahrenheit = SettingsTempCombo.SelectedIndex == 1;
            _settings.Save();
            _perf.Fahrenheit = _settings.Settings.TempFahrenheit;
        }

        private void HelpJump_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string page)
                NavigateToPage(page);
        }

        private void LeaveReview_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://github.com/omggSarahhwastaken/SarahsToolkit")
                    { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open the GitHub page:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SettingsOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(_settings.FolderPath);
                Process.Start(new ProcessStartInfo("explorer.exe", _settings.FolderPath)
                    { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open the settings folder:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // Shows the app's total disk footprint: program files + settings/logs.
        private void RefreshStorageLabel()
        {
            try
            {
                long appBytes = DirSize(AppDomain.CurrentDomain.BaseDirectory);
                long dataBytes = DirSize(_settings.FolderPath);
                SettingsStorageText.Text =
                    "App: " + FormatBytes(appBytes) +
                    "    Data (settings + logs): " + FormatBytes(dataBytes) +
                    "    Total: " + FormatBytes(appBytes + dataBytes);
            }
            catch
            {
                SettingsStorageText.Text = "Could not measure disk usage.";
            }
        }

        private static long DirSize(string path)
        {
            long total = 0;
            try
            {
                foreach (string f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
            return total;
        }

        private void SettingsReset_Click(object sender, RoutedEventArgs e)
        {
            var res = MessageBox.Show("Reset all settings to their defaults?",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
            _settings.Settings.StartWithWindows = false;
            ApplyStartWithWindows();
            _settings.Reset();
            ApplySettings();
        }

        private void SettingsExport_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "Settings file (*.json)|*.json",
                FileName = "sarahs-toolkit-settings.json",
                Title = "Export settings"
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                _settings.ExportTo(dlg.FileName);
                SettingsBackupLabel.Text = "Settings exported to " + dlg.FileName + ".";
                SetStatus("Settings exported.");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not export settings:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SettingsImport_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "Settings file (*.json)|*.json",
                Title = "Import settings"
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                _settings.ImportFrom(dlg.FileName);
                ApplySettings();
                SettingsBackupLabel.Text = "Settings imported from " + dlg.FileName + ".";
                SetStatus("Settings imported.");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not import settings:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // ---------- Dashboard ----------

        private void DashTimer_Tick(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Minimized) return;
            if (PageDashboard == null || PageDashboard.Visibility != Visibility.Visible) return;
            _ = LoadDashboardAsync(quiet: true);
            _ = UpdateVitalsAsync();
        }

        private bool _vitalsUpdating;

        private async Task UpdateVitalsAsync()
        {
            if (_vitalsUpdating) return;
            _vitalsUpdating = true;
            try
            {
                await _vitals.SampleAsync().ConfigureAwait(true);

                SetVital(VitalCpuVal, VitalCpuGraph, VitalCpuDot, _vitals.Cpu, _vitals.CpuHistory,
                    v => v.ToString("0") + "%");
                if (_vitals.HasGpu)
                {
                    VitalGpuCard.Visibility = Visibility.Visible;
                    SetVital(VitalGpuVal, VitalGpuGraph, VitalGpuDot, _vitals.Gpu, _vitals.GpuHistory,
                        v => v.ToString("0") + "%");
                }
                else
                {
                    VitalGpuCard.Visibility = Visibility.Collapsed;
                }
                SetVital(VitalRamVal, VitalRamGraph, VitalRamDot, _vitals.Ram, _vitals.RamHistory,
                    v => double.IsNaN(_vitals.RamUsedGb) || double.IsNaN(_vitals.RamTotalGb)
                        ? "—"
                        : _vitals.RamUsedGb.ToString("0.0") + "/" + _vitals.RamTotalGb.ToString("0.0") + " GB");
                VitalRamPct.Text = double.IsNaN(_vitals.Ram) ? "" : _vitals.Ram.ToString("0") + "% used";
                SetVital(VitalDiskVal, VitalDiskGraph, VitalDiskDot, _vitals.Disk, _vitals.DiskHistory,
                    v => v.ToString("0") + "%");
                SetVital(VitalNetVal, VitalNetGraph, VitalNetDot, _vitals.NetMbps, _vitals.NetHistory,
                    FormatMbps, DotColor.Blue);
                SetVital(VitalPingVal, VitalPingGraph, VitalPingDot, _vitals.PingMs, _vitals.PingHistory,
                    v => v.ToString("0") + " ms",
                    double.IsNaN(_vitals.PingMs) ? DotColor.Gray
                        : _vitals.PingMs >= 150 ? DotColor.Red
                        : _vitals.PingMs >= 80 ? DotColor.Amber : DotColor.Green);
            }
            catch { /* vitals are best-effort; never break the dashboard */ }
            finally { _vitalsUpdating = false; }
        }

        private static string FormatMbps(double mbps)
        {
            if (mbps < 1) return (mbps * 1000).ToString("0") + " Kbps";
            if (mbps < 1000) return mbps.ToString("0.0") + " Mbps";
            return (mbps / 1000).ToString("0.00") + " Gbps";
        }

        private void SetVital(TextBlock val, Controls.Sparkline graph, Ellipse dot,
            double current, double[] history, Func<double, string> format, DotColor? dotOverride = null)
        {
            if (double.IsNaN(current))
            {
                val.Text = "—";
                SetDot(dot, DotColor.Gray);
            }
            else
            {
                val.Text = format(current);
                SetDot(dot, dotOverride ?? (current >= 90 ? DotColor.Red : current >= 75 ? DotColor.Amber : DotColor.Green));
            }
            graph.Values = history;
        }

        // ---------- Health ----------

        private async Task LoadHealthAsync()
        {
            var batteryTask = _health.GetBatteryInfoAsync();
            var disksTask = _health.GetDiskHealthAsync();
            var updatesTask = _health.GetWindowsUpdateInfoAsync();

            var battery = await batteryTask;
            if (battery.HasBattery)
            {
                HealthBatteryEmpty.Visibility = Visibility.Collapsed;
                HealthBatteryFacts.Visibility = Visibility.Visible;
                if (!double.IsNaN(battery.HealthPercent))
                {
                    HealthBatteryPct.Text = battery.HealthPercent.ToString("0") + "%";
                    HealthBatteryBar.Value = Math.Max(0, Math.Min(100, battery.HealthPercent));
                    SetDot(HealthBatteryDot, battery.HealthPercent >= 80 ? DotColor.Green
                        : battery.HealthPercent >= 60 ? DotColor.Amber : DotColor.Red);
                }
                else
                {
                    HealthBatteryPct.Text = "—";
                    SetDot(HealthBatteryDot, DotColor.Gray);
                }
                HealthBatteryDesign.Text = battery.DesignCapacityMwh > 0
                    ? (battery.DesignCapacityMwh / 1000.0).ToString("0.0") + " Wh" : "—";
                HealthBatteryFull.Text = battery.FullChargeCapacityMwh > 0
                    ? (battery.FullChargeCapacityMwh / 1000.0).ToString("0.0") + " Wh" : "—";
                HealthBatteryCycles.Text = battery.CycleCount >= 0 ? battery.CycleCount.ToString() : "—";
                string charge = battery.ChargePercent >= 0 ? battery.ChargePercent + "%" : "—";
                if (!string.IsNullOrEmpty(battery.PowerState)) charge += " · " + battery.PowerState;
                HealthBatteryCharge.Text = charge;
            }
            else
            {
                HealthBatteryFacts.Visibility = Visibility.Collapsed;
                HealthBatteryEmpty.Visibility = Visibility.Visible;
                HealthBatteryPct.Text = "—";
                SetDot(HealthBatteryDot, DotColor.Gray);
            }

            var disks = await disksTask;
            HealthDisksPanel.Children.Clear();
            if (disks.Count == 0)
            {
                HealthDisksPanel.Children.Add(new TextBlock
                {
                    Text = "Couldn't read disk health on this machine.",
                    Style = (Style)FindResource("Muted12")
                });
            }
            foreach (var d in disks)
            {
                var dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
                bool healthy = d.HealthStatus.Equals("Healthy", StringComparison.OrdinalIgnoreCase);
                bool worn = d.WearPercent >= 80;
                dot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                    !healthy || worn ? "#EF5350" : d.WearPercent >= 50 ? "#FFA726" : "#4CAF50"));

                var name = new TextBlock
                {
                    Text = d.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                };
                var sub = new TextBlock
                {
                    FontSize = 11,
                    Foreground = (Brush)FindResource("DkMutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(d.MediaType) && !d.MediaType.Equals("Unspecified", StringComparison.OrdinalIgnoreCase))
                    parts.Add(d.MediaType);
                parts.Add(healthy ? "Healthy" : d.HealthStatus);
                if (d.SizeBytes > 0) parts.Add((d.SizeBytes / 1073741824.0).ToString("0") + " GB");
                if (d.WearPercent >= 0) parts.Add("Wear " + d.WearPercent + "%");
                if (d.TemperatureC >= 0) parts.Add(d.TemperatureC + "°C");
                sub.Text = string.Join(" · ", parts);

                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
                row.Children.Add(dot);
                var textCol = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
                textCol.Children.Add(name);
                textCol.Children.Add(sub);
                row.Children.Add(textCol);
                HealthDisksPanel.Children.Add(row);
            }

            var updates = await updatesTask;
            if (updates.Checked)
            {
                if (updates.PendingCount == 0)
                {
                    HealthUpdatesVal.Text = "Up to date";
                    SetDot(HealthUpdatesDot, DotColor.Green);
                }
                else
                {
                    HealthUpdatesVal.Text = updates.PendingCount + " pending";
                    SetDot(HealthUpdatesDot, DotColor.Amber);
                }
            }
            else
            {
                HealthUpdatesVal.Text = "Couldn't check";
                SetDot(HealthUpdatesDot, DotColor.Gray);
            }
        }

        private bool _maintRunning;

        private void SetMaintRunning(bool running)
        {
            _maintRunning = running;
            MaintRetrimBtn.IsEnabled = !running;
            MaintDismBtn.IsEnabled = !running;
            MaintSfcBtn.IsEnabled = !running;
        }

        private async void MaintRetrim_Click(object sender, RoutedEventArgs e)
        {
            if (_maintRunning) return;
            SetMaintRunning(true);
            MaintRetrimStatus.Text = "Running…";
            try
            {
                var r = await _health.RunRetrimAsync();
                MaintRetrimStatus.Text = r.Summary;
            }
            catch (Exception ex) { MaintRetrimStatus.Text = "Failed: " + ex.Message; }
            finally { SetMaintRunning(false); }
        }

        private async void MaintDism_Click(object sender, RoutedEventArgs e)
        {
            if (_maintRunning) return;
            SetMaintRunning(true);
            MaintDismStatus.Text = "Running. This can take several minutes…";
            try
            {
                var r = await _health.RunComponentCleanupAsync();
                MaintDismStatus.Text = r.Summary;
            }
            catch (Exception ex) { MaintDismStatus.Text = "Failed: " + ex.Message; }
            finally { SetMaintRunning(false); }
        }

        private async void MaintSfc_Click(object sender, RoutedEventArgs e)
        {
            if (_maintRunning) return;
            SetMaintRunning(true);
            MaintSfcStatus.Text = "Running. This can take several minutes…";
            try
            {
                var r = await _health.RunSfcAsync();
                MaintSfcStatus.Text = r.Summary;
            }
            catch (Exception ex) { MaintSfcStatus.Text = "Failed: " + ex.Message; }
            finally { SetMaintRunning(false); }
        }

        private async Task LoadDashboardAsync(bool quiet = false)
        {
            if (_dashboardLoading) return;
            _dashboardLoading = true;
            try
            {
                // Top process lists refresh on their own slower cadence so the
                // 1-second snapshot loop stays light (GPU sampling takes ~2s).
                if ((DateTime.UtcNow - _topProcsAt).TotalSeconds >= 10)
                {
                    _topProcsAt = DateTime.UtcNow;
                    _ = RefreshTopProcsAsync();
                }
                if (!quiet)
                {
                    SetStatus("Reading system info...");
                    DashCpu.Text = "Reading…";
                    DashGpu.Text = "Reading…";
                }
                var snap = await _diag.GetDashboardSnapshotAsync();

                DashCpu.Text = string.IsNullOrWhiteSpace(snap.Cpu) ? "Unknown" : snap.Cpu;
                DashGpu.Text = string.IsNullOrWhiteSpace(snap.Gpu) ? "Unknown" : snap.Gpu;

                if (snap.DiskTotalGb > 0)
                {
                    double used = Math.Max(0, snap.DiskTotalGb - snap.DiskFreeGb);
                    double pct = used / snap.DiskTotalGb * 100;
                    double freePct = 100 - pct;
                    DashDisk.Text = snap.DiskFreeGb.ToString("0.0") + " GB free of " + snap.DiskTotalGb.ToString("0.0") + " GB";
                    DashDiskBar.Value = pct;
                    DashDiskSub.Text = pct.ToString("0") + "% used";
                    SetDot(DashDiskDot, freePct <= 10 ? DotColor.Red : freePct <= 20 ? DotColor.Amber : DotColor.Green);
                }
                else
                {
                    DashDisk.Text = "Unknown";
                    SetDot(DashDiskDot, DotColor.Gray);
                }

                DashUptime.Text = string.IsNullOrWhiteSpace(snap.Uptime) ? "Unknown" : snap.Uptime;
                DashBuild.Text = string.IsNullOrWhiteSpace(snap.WindowsBuild)
                    ? "" : "Windows build " + snap.WindowsBuild;

                if (snap.PendingReboot)
                {
                    DashReboot.Text = "Restart pending";
                    SetDot(DashRebootDot, DotColor.Red);
                    RebootBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    DashReboot.Text = "No restart needed";
                    SetDot(DashRebootDot, DotColor.Green);
                    RebootBanner.Visibility = Visibility.Collapsed;
                }

                // Boot time card: the event-log read is cheap but not 1-second cheap.
                if (!quiet || (DateTime.UtcNow - _bootStatsAt).TotalSeconds >= 60)
                {
                    _bootStatsAt = DateTime.UtcNow;
                    RefreshBootCardAsync();
                }
                // Health score: fast inputs are free, the deep checks run on a
                // 5-minute cadence in the background.
                RefreshHealthScoreAsync(snap);

                if (!quiet) SetStatus("Ready.");
            }
            catch (Exception ex)
            {
                if (!quiet)
                {
                    SetStatus("System info unavailable: " + ex.Message);
                    DashCpu.Text = "Unavailable";
                    DashGpu.Text = "Unavailable";
                }
            }
            finally
            {
                _dashboardLoading = false;
            }
        }

        private async void RefreshBootCardAsync()
        {
            try
            {
                var stats = await _boot.GetBootStatsAsync();
                Dispatcher.Invoke(() =>
                {
                    if (stats.SampleCount == 0 || double.IsNaN(stats.LatestSec))
                    {
                        DashBoot.Text = "Unavailable";
                        DashBootSub.Text = "";
                        SetDot(DashBootDot, DotColor.Gray);
                        return;
                    }
                    DashBoot.Text = stats.LatestSec.ToString("0") + "s";
                    DashBootSub.Text = stats.SampleCount > 1
                        ? "Avg " + stats.AvgSec.ToString("0") + "s over last " +
                          stats.SampleCount + " boots"
                        : "Last boot";
                    SetDot(DashBootDot, stats.LatestSec <= 30 ? DotColor.Green
                        : stats.LatestSec <= 60 ? DotColor.Amber : DotColor.Red);
                });
            }
            catch { /* card keeps its previous value */ }
        }

        private async void RefreshHealthScoreAsync(DashboardSnapshot snap)
        {
            if (_healthScore >= 0 &&
                (DateTime.UtcNow - _healthScoreAt).TotalMinutes < 5) return;
            _healthScoreAt = DateTime.UtcNow;
            int score = 100;
            var fixes = new List<Tuple<string, string>>();
            try
            {
                if (snap.DiskTotalGb > 0)
                {
                    double freePct = snap.DiskFreeGb / snap.DiskTotalGb * 100;
                    if (freePct <= 10)
                    {
                        score -= 20;
                        fixes.Add(Tuple.Create(
                            "Disk C: is almost full (" + snap.DiskFreeGb.ToString("0") +
                            " GB free)", "Cleanup"));
                    }
                    else if (freePct <= 20)
                    {
                        score -= 10;
                        fixes.Add(Tuple.Create("Disk C: is getting full", "Cleanup"));
                    }
                }
                if (snap.PendingReboot)
                {
                    score -= 10;
                    fixes.Add(Tuple.Create("A restart is pending", "Home"));
                }
                try
                {
                    var wu = await _health.GetWindowsUpdateInfoAsync();
                    if (wu.Checked && wu.PendingCount > 0)
                    {
                        score -= 10;
                        fixes.Add(Tuple.Create(
                            (wu.PendingCount == 1 ? "1 Windows update waiting" : wu.PendingCount + " Windows updates waiting"), "Health"));
                    }
                }
                catch { }
                try
                {
                    var disks = await _health.GetDiskHealthAsync();
                    foreach (var d in disks)
                    {
                        if (d.HealthStatus == "Unhealthy" || d.HealthStatus == "Warning")
                        {
                            score -= 20;
                            fixes.Add(Tuple.Create("Drive '" + d.Name + "' reports " +
                                                   d.HealthStatus.ToLower(), "Health"));
                            break;
                        }
                    }
                    var worn = disks.FirstOrDefault(d => d.WearPercent >= 80);
                    if (worn != null)
                    {
                        score -= 10;
                        fixes.Add(Tuple.Create("SSD wear at " + worn.WearPercent +
                                               "% on " + worn.Name, "Health"));
                    }
                }
                catch { }
                try
                {
                    var batt = await _health.GetBatteryInfoAsync();
                    if (batt.HasBattery && !double.IsNaN(batt.HealthPercent) &&
                        batt.HealthPercent < 70)
                    {
                        score -= 10;
                        fixes.Add(Tuple.Create("Battery health is " +
                            batt.HealthPercent.ToString("0") +
                            "% of design capacity", "Health"));
                    }
                }
                catch { }
                score = Math.Max(0, score);
                _healthScore = score;
                int scoreCopy = score;
                var fixesCopy = fixes;
                Dispatcher.Invoke(() => RenderHealthScore(scoreCopy, fixesCopy));
            }
            catch { /* score keeps its previous value */ }
        }

        private void RenderHealthScore(int score, List<Tuple<string, string>> fixes)
        {
            if (HealthScoreNum == null) return;
            AnimateHealthScore(score);
            string hex = score >= 80 ? "#4CAF50" : score >= 60 ? "#F0A832" : "#EF5350";
            HealthScoreNum.Foreground =
                new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            HealthScoreLabel.Text = score >= 80 ? "EXCELLENT"
                : score >= 60 ? "GOOD"
                : score >= 40 ? "NEEDS ATTENTION" : "POOR";
            HealthScoreSub.Text = fixes.Count == 0
                ? "Everything looks good. Nice."
                : "Top things to fix:";
            HealthFixesPanel.Children.Clear();
            foreach (var f in fixes.Take(3))
            {
                var btn = new Button
                {
                    Content = "→ " + f.Item1,
                    Tag = f.Item2,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 4),
                    Padding = new Thickness(10, 4, 10, 4),
                    FontSize = 12
                };
                btn.Click += HealthFix_Click;
                HealthFixesPanel.Children.Add(btn);
            }
        }

        // ---------- Animated health score ----------

        private DispatcherTimer _scoreTimer;
        private int _scoreAnimFrom, _scoreAnimTo;
        private DateTime _scoreAnimStart;
        private const int ScoreAnimMs = 600;

        private void AnimateHealthScore(int to)
        {
            int from = 0;
            if (HealthScoreNum != null && int.TryParse(HealthScoreNum.Text, out int cur))
                from = cur;
            if (from == to)
            {
                if (HealthScoreNum != null) HealthScoreNum.Text = to.ToString();
                return;
            }
            _scoreAnimFrom = from;
            _scoreAnimTo = to;
            _scoreAnimStart = DateTime.UtcNow;
            if (_scoreTimer == null)
            {
                _scoreTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _scoreTimer.Tick += (s, e) =>
                {
                    double t = (DateTime.UtcNow - _scoreAnimStart).TotalMilliseconds / ScoreAnimMs;
                    if (t >= 1)
                    {
                        _scoreTimer.Stop();
                        if (HealthScoreNum != null) HealthScoreNum.Text = _scoreAnimTo.ToString();
                        return;
                    }
                    // Ease-out: fast start, gentle landing.
                    double eased = 1 - Math.Pow(1 - t, 3);
                    int val = _scoreAnimFrom + (int)Math.Round((_scoreAnimTo - _scoreAnimFrom) * eased);
                    if (HealthScoreNum != null) HealthScoreNum.Text = val.ToString();
                };
            }
            _scoreTimer.Start();
        }

        private void HealthFix_Click(object sender, RoutedEventArgs e)
        {
            string page = (string)((Button)sender).Tag;
            switch (page)
            {
                case "Cleanup": NavCleanup.IsChecked = true; break;
                case "Health": NavHealth.IsChecked = true; break;
                default: NavDashboard.IsChecked = true; break;
            }
        }

        private enum DotColor { Green, Amber, Red, Blue, Gray }

        private static void SetDot(Ellipse dot, DotColor color)
        {
            string hex = color == DotColor.Green ? "#4CAF50"
                : color == DotColor.Amber ? "#FFA726"
                : color == DotColor.Red ? "#EF5350"
                : color == DotColor.Blue ? "#42A5F5" : "#616161";
            dot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }

        private void DashRefresh_Click(object sender, RoutedEventArgs e)
        {
            _ = LoadDashboardAsync();
        }

        // ---------- Top processes (Home): memory / CPU / GPU ----------

        private DateTime _topProcsAt = DateTime.MinValue;

        private async Task RefreshTopProcsAsync()
        {
            await Task.WhenAll(RefreshTopMemAsync(), RefreshTopCpuAsync(), RefreshTopGpuAsync());
        }

        private async Task RefreshTopMemAsync()
        {
            List<(string name, double v)> items;
            try
            {
                var r = await Task.Run(() => PowerShellRunner.RunScript(
                    "Get-Process -ErrorAction SilentlyContinue | Group-Object ProcessName | " +
                    "ForEach-Object { [pscustomobject]@{ N=$_.Name; MB=[math]::Round((($_.Group | " +
                    "Measure-Object WorkingSet64 -Sum).Sum) / 1MB) } } | " +
                    "Sort-Object MB -Descending | Select-Object -First 6 | " +
                    "ForEach-Object { $_.N + '|' + $_.MB }", 2));
                items = ParseProcLines(r.Output);
            }
            catch { return; }
            if (items.Count == 0) return; // keep the old list on failure
            FillProcPanel(TopMemPanel, items, v =>
                v >= 1024 ? (v / 1024).ToString("0.0") + " GB" : ((int)v).ToString("N0") + " MB");
        }

        private async Task RefreshTopCpuAsync()
        {
            List<(string name, double v)> items;
            try
            {
                var r = await Task.Run(() => PowerShellRunner.RunScript(
                    "$c=$env:NUMBER_OF_PROCESSORS; $a=@{}; " +
                    "Get-Process -ErrorAction SilentlyContinue | ForEach-Object { " +
                    "$a[$_.Id]=@($_.ProcessName,$_.TotalProcessorTime.TotalMilliseconds) }; " +
                    "Start-Sleep -Milliseconds 800; " +
                    "Get-Process -ErrorAction SilentlyContinue | ForEach-Object { " +
                    "if ($a.ContainsKey($_.Id)) { " +
                    "$d=$_.TotalProcessorTime.TotalMilliseconds - $a[$_.Id][1]; " +
                    "if ($d -gt 0) { [pscustomobject]@{ N=$_.ProcessName; P=$d/800/$c*100 } } } } | " +
                    "Group-Object N | ForEach-Object { [pscustomobject]@{ N=$_.Name; " +
                    "P=[math]::Round(($_.Group | Measure-Object P -Sum).Sum,1) } } | " +
                    "Sort-Object P -Descending | Select-Object -First 6 | " +
                    "ForEach-Object { $_.N + '|' + $_.P }", 2));
                items = ParseProcLines(r.Output);
            }
            catch { return; }
            if (items.Count == 0) return; // keep the old list on failure
            FillProcPanel(TopCpuPanel, items, v => v.ToString("0.0") + "%");
        }

        private bool _topGpuHasData;

        private async Task RefreshTopGpuAsync()
        {
            List<(string name, double v)> items;
            try
            {
                var r = await Task.Run(() => PowerShellRunner.RunScript(
                    "$s=(Get-Counter '\\GPU Engine(*)\\Utilization Percentage' " +
                    "-SampleInterval 1 -MaxSamples 2 -ErrorAction SilentlyContinue).CounterSamples | " +
                    "Where-Object { $_.Path -match 'pid_(\\d+)' } | " +
                    "Group-Object { ([regex]::Match($_.Path,'pid_(\\d+)')).Groups[1].Value } | " +
                    "ForEach-Object { [pscustomobject]@{ Pid=$_.Name; " +
                    "Pct=($_.Group | Measure-Object CookedValue -Average).Average } } | " +
                    "Where-Object { $_.Pct -gt 0.5 } | Sort-Object Pct -Descending | " +
                    "Select-Object -First 6; $p=@{}; " +
                    "Get-Process -ErrorAction SilentlyContinue | " +
                    "ForEach-Object { $p[$_.Id]=$_.ProcessName }; " +
                    "foreach ($x in $s) { $id=[int]$x.Pid; " +
                    "if ($p.ContainsKey($id)) { $p[$id] + '|' + [math]::Round($x.Pct,1) } }", 2));
                items = ParseProcLines(r.Output);
            }
            catch { return; }
            if (items.Count == 0)
            {
                if (!_topGpuHasData)
                {
                    TopGpuPanel.Children.Clear();
                    TopGpuPanel.Children.Add(new TextBlock
                    {
                        Text = "No per-process GPU data on this machine.",
                        Style = (Style)FindResource("Muted12")
                    });
                }
                return;
            }
            _topGpuHasData = true;
            FillProcPanel(TopGpuPanel, items, v => v.ToString("0.0") + "%");
        }

        private static List<(string name, double v)> ParseProcLines(string output)
        {
            var items = new List<(string name, double v)>();
            foreach (var line in (output ?? "").Split(
                new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = line.Trim().Split('|');
                if (p.Length == 2 && double.TryParse(p[1], out double v) && v > 0)
                    items.Add((p[0], v));
            }
            return items;
        }

        private void FillProcPanel(StackPanel panel, List<(string name, double v)> items,
            Func<double, string> format)
        {
            panel.Children.Clear();
            double max = items.Max(i => i.v);
            var muted = (Brush)FindResource("DkMutedBrush");
            var normal = (Brush)FindResource("DkTextBrush");
            var barStyle = (Style)FindResource("RoundProgress");
            foreach (var item in items)
            {
                var row = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
                var top = new DockPanel();
                var right = new TextBlock
                {
                    Foreground = muted,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Text = format(item.v)
                };
                right.SetValue(DockPanel.DockProperty, Dock.Right);
                top.Children.Add(right);
                top.Children.Add(new TextBlock
                {
                    Text = item.name,
                    Foreground = normal,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                row.Children.Add(top);
                row.Children.Add(new ProgressBar
                {
                    Style = barStyle,
                    Height = 4,
                    Minimum = 0,
                    Maximum = 100,
                    Value = max > 0 ? item.v / max * 100 : 0,
                    Margin = new Thickness(0, 3, 0, 0)
                });
                panel.Children.Add(row);
            }
        }

        // ---------- Game ping test (Network) ----------

        private async void PingTest_Click(object sender, RoutedEventArgs e)
        {
            PingResultsPanel.Children.Clear();
            PingResultsPanel.Children.Add(new TextBlock
            {
                Text = "Pinging game servers (takes ~20 seconds)…",
                Style = (Style)FindResource("Muted12")
            });
            SetStatus("Pinging game servers...");
            List<PingTargetResult> results;
            try
            {
                results = await _diag.PingGameServersAsync();
            }
            catch (Exception ex)
            {
                SetStatus("Ping test failed: " + ex.Message);
                return;
            }
            PingResultsPanel.Children.Clear();
            var muted = (Brush)FindResource("DkMutedBrush");
            var normal = (Brush)FindResource("DkTextBrush");
            foreach (var pr in results)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var right = new TextBlock
                {
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                right.SetValue(DockPanel.DockProperty, Dock.Right);
                if (pr.AvgMs < 0)
                {
                    right.Text = "no reply";
                    right.Foreground = muted;
                }
                else
                {
                    right.Text = pr.AvgMs + " ms" +
                        (pr.LossPct > 0 ? " • " + pr.LossPct + "% loss" : "");
                    string hex = pr.AvgMs < 50 ? "#4CAF50"
                        : pr.AvgMs < 120 ? "#FFA726" : "#EF5350";
                    right.Foreground =
                        new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                }
                row.Children.Add(right);
                row.Children.Add(new TextBlock
                {
                    Text = pr.Name,
                    Foreground = normal,
                    FontSize = 13
                });
                PingResultsPanel.Children.Add(row);
            }
            SetStatus("Ping test complete.");
        }

        // ---------- Game release feed (right rail) ----------

        private void BuildGameFeed()
        {
            try
            {
                var games = _games.LoadUpcoming();
                GameFeedPanel.Children.Clear();
                GameFeedCount.Text = games.Count == 1 ? "1 game on the way"
                    : games.Count + " games on the way";
                if (games.Count == 0)
                {
                    GameFeedPanel.Children.Add(new TextBlock
                    {
                        Text = "No upcoming releases in the feed.",
                        FontSize = 12,
                        Foreground = (Brush)FindResource("DkMutedBrush"),
                        TextWrapping = TextWrapping.Wrap
                    });
                    return;
                }
                var muted = (Brush)FindResource("DkMutedBrush");
                var accent = (Brush)FindResource("DkAccentBrush");
                string lastMonth = null;
                for (int i = 0; i < games.Count; i++)
                {
                    var g = games[i];
                    string month = g.Date.ToString("MMMM yyyy").ToUpperInvariant();
                    if (month != lastMonth)
                    {
                        lastMonth = month;
                        GameFeedPanel.Children.Add(new TextBlock
                        {
                            Text = month,
                            FontSize = 11,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = muted,
                            Margin = new Thickness(0, i == 0 ? 0 : 14, 0, 6)
                        });
                    }
                    var card = new Border
                    {
                        Style = (Style)FindResource("Card"),
                        Margin = new Thickness(0, 0, 0, 8),
                        Padding = new Thickness(12)
                    };
                    var stack = new StackPanel();
                    stack.Children.Add(new TextBlock
                    {
                        Text = g.Title,
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap
                    });
                    var dateRow = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(0, 4, 0, 0)
                    };
                    dateRow.Children.Add(new TextBlock
                    {
                        Text = g.Date.ToString("MMM d"),
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = accent
                    });
                    dateRow.Children.Add(new TextBlock
                    {
                        Text = "  ·  " + GameFeedService.RelativeLabel(g.Date),
                        FontSize = 12,
                        Foreground = muted
                    });
                    stack.Children.Add(dateRow);
                    if (!string.IsNullOrWhiteSpace(g.Platforms))
                    {
                        stack.Children.Add(new TextBlock
                        {
                            Text = g.Platforms,
                            FontSize = 11,
                            Foreground = muted,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 2, 0, 0)
                        });
                    }
                    card.Child = stack;
                    GameFeedPanel.Children.Add(card);
                }
            }
            catch (Exception ex)
            {
                // The sidebar must never break the app, but a silent empty
                // rail looks like "no games" — say so instead.
                GameFeedCount.Text = "Couldn't load the feed";
                GameFeedPanel.Children.Add(new TextBlock
                {
                    Text = "The game feed failed to load (" + ex.Message + ").",
                    FontSize = 12,
                    Foreground = (Brush)FindResource("DkMutedBrush"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }

        private async void DashQuickClean_Click(object sender, RoutedEventArgs e)
        {
            ModeQuick.IsChecked = true;
            NavCleanup.IsChecked = true;
            await AnalyzeAsync();
            await CleanSelectedAsync();
        }

        private async void DashFullClean_Click(object sender, RoutedEventArgs e)
        {
            ModeFull.IsChecked = true;
            NavCleanup.IsChecked = true;
            await AnalyzeAsync();
        }

        private void DashDebloat_Click(object sender, RoutedEventArgs e)
        {
            NavDebloat.IsChecked = true;
        }

        private async void DashSpeedTest_Click(object sender, RoutedEventArgs e)
        {
            NavNetwork.IsChecked = true;
            await RunSpeedTestAsync();
        }

        // ---------- AI tab (right rail) ----------

        private void RailTab_Click(object sender, RoutedEventArgs e)
        {
            bool ai = string.Equals((string)((Button)sender).Tag, "AI",
                StringComparison.OrdinalIgnoreCase);
            RailReleasesPanel.Visibility = ai ? Visibility.Collapsed : Visibility.Visible;
            RailAiPanel.Visibility = ai ? Visibility.Visible : Visibility.Collapsed;
            var accent = (Brush)FindResource("DkAccentBrush");
            var control = (Brush)FindResource("DkControlBrush");
            RailReleasesTab.Background = ai ? control : accent;
            RailAiTab.Background = ai ? accent : control;
            RailReleasesTab.FontWeight = ai ? FontWeights.Normal : FontWeights.SemiBold;
            RailAiTab.FontWeight = ai ? FontWeights.SemiBold : FontWeights.Normal;
            // First open starts the spec read in the background so Ask is
            // instant; nothing was fetched before this point.
            if (ai) _ = EnsureAiSpecsAsync();
        }

        private void AiRequestBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            AiRequestHint.Visibility = string.IsNullOrWhiteSpace(AiRequestBox.Text)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AiRequestBox_KeyDown(object sender, KeyEventArgs e)
        {
            // Enter asks (Shift+Enter keeps the newline).
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                _ = BuildAiPlanAsync();
            }
        }

        private void AiChip_Click(object sender, RoutedEventArgs e)
        {
            AiRequestBox.Text = (string)((Button)sender).Tag;
            _ = BuildAiPlanAsync();
        }

        // Fetches the spec snapshot + battery once, on first use. A failed
        // read must not block the tab: the plan falls back to the request
        // alone, with a note saying so.
        private Task EnsureAiSpecsAsync()
        {
            if (_aiSpecsLoaded) return Task.CompletedTask;
            if (_aiSpecsTask != null) return _aiSpecsTask;
            AiStatus.Text = "Reading your PC…";
            _aiSpecsTask = Task.Run(async () =>
            {
                try
                {
                    var snapTask = _diag.GetDashboardSnapshotAsync();
                    var battTask = _health.GetBatteryInfoAsync();
                    await Task.WhenAll(snapTask, battTask);
                    _aiSnap = snapTask.Result;
                    var batt = battTask.Result;
                    _aiHasBattery = batt != null && batt.HasBattery;
                }
                catch
                {
                    _aiSnap = null;
                    _aiHasBattery = false;
                }
                _aiSpecsLoaded = true;
                Dispatcher.Invoke(() =>
                {
                    if (_aiSnap != null)
                        AiStatus.Text = _aiSnap.Cpu + " · " + _aiSnap.Gpu + " · " +
                            _aiSnap.RamTotalGb.ToString("0") + " GB RAM" +
                            (_aiHasBattery ? " · laptop" : "");
                    else
                        AiStatus.Text = "Couldn't read your PC's specs. The plan will use your request only.";
                });
            });
            return _aiSpecsTask;
        }

        private async void AiAsk_Click(object sender, RoutedEventArgs e)
        {
            await BuildAiPlanAsync();
        }

        private async Task BuildAiPlanAsync()
        {
            AiAskButton.IsEnabled = false;
            AiApplyButton.IsEnabled = false;
            AiPlanPanel.Children.Clear();
            _aiPlanRows.Clear();
            AiStatus.Text = "Reading your PC…";
            await EnsureAiSpecsAsync();
            string request = AiRequestBox.Text ?? "";
            AiPlan plan;
            try
            {
                // Tweak states are only read here, on Ask — never at
                // startup and never while the Releases tab is showing.
                plan = await Task.Run(() =>
                    _aiPlan.BuildPlan(request, _tweakDefs, _tweaks, _aiSnap, _aiHasBattery));
            }
            catch (Exception ex)
            {
                AiStatus.Text = "Couldn't build a plan: " + ex.Message;
                AiAskButton.IsEnabled = true;
                return;
            }
            var muted = (Brush)FindResource("DkMutedBrush");
            foreach (string note in plan.Notes)
            {
                AiPlanPanel.Children.Add(new TextBlock
                {
                    Text = note,
                    FontSize = 11,
                    Foreground = muted,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8)
                });
            }
            if (plan.Items.Count == 0)
            {
                AiStatus.Text = "Everything that fits is already on. Try a different request.";
                AiAskButton.IsEnabled = true;
                return;
            }
            foreach (var item in plan.Items)
            {
                var cb = new CheckBox
                {
                    Margin = new Thickness(0, 4, 0, 4),
                    VerticalAlignment = VerticalAlignment.Top,
                    IsChecked = true
                };
                var content = new StackPanel();
                content.Children.Add(new TextBlock
                {
                    Text = item.Tweak.Name + (item.Tweak.RequiresReboot ? " (restart needed)" : ""),
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                content.Children.Add(new TextBlock
                {
                    Text = item.Reason,
                    FontSize = 11,
                    Foreground = muted,
                    TextWrapping = TextWrapping.Wrap
                });
                cb.Content = content;
                cb.Checked += AiPlanCheck_Changed;
                cb.Unchecked += AiPlanCheck_Changed;
                AiPlanPanel.Children.Add(cb);
                _aiPlanRows.Add(Tuple.Create(cb, item));
            }
            AiStatus.Text = plan.Items.Count + " tweaks in your plan. Uncheck any you don't want, then Apply.";
            AiApplyButton.IsEnabled = true;
            AiAskButton.IsEnabled = true;
        }

        private void AiPlanCheck_Changed(object sender, RoutedEventArgs e)
        {
            AiApplyButton.IsEnabled = _aiPlanRows.Any(r => r.Item1.IsChecked == true);
        }

        private async void AiApply_Click(object sender, RoutedEventArgs e)
        {
            var selected = _aiPlanRows.Where(r => r.Item1.IsChecked == true)
                .Select(r => r.Item2.Tweak).ToList();
            if (selected.Count == 0) return;
            bool needsReboot = selected.Any(t => t.RequiresReboot);
            var confirm = MessageBox.Show(
                "Apply " + selected.Count + (selected.Count == 1 ? " tweak" : " tweaks") + " from your AI plan?" +
                (needsReboot ? "\n\nRestart Windows afterwards for full effect." : ""),
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            AiAskButton.IsEnabled = false;
            AiApplyButton.IsEnabled = false;
            AiStatus.Text = "Applying…";
            int applied = 0, failed = 0;
            var errors = new List<string>();
            // Same order rule as presets (finding 1): the Ultimate
            // Performance plan switch must run before any plan-scoped
            // power setting, regardless of the plan's order.
            var ordered = selected.OrderBy(t =>
                string.Equals(t.Id, "power.ultimatePerf", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
            await Task.Run(() =>
            {
                foreach (var tw in ordered)
                {
                    if (_tweaks.GetState(tw) != TweakState.NotApplied) continue;
                    try { _tweaks.Apply(tw); applied++; }
                    catch (Exception ex) { failed++; errors.Add(tw.Name + ": " + ex.Message); }
                }
            });
            // _tweaks.Apply already records the power backup (same path
            // presets use), so reverting from Optimize still restores
            // the user's own values.
            string result = applied > 0 ? "Applied " + applied + (applied == 1 ? " tweak" : " tweaks") : "Nothing applied";
            if (failed > 0) result += ", " + failed + " failed";
            if (needsReboot && applied > 0) result += ". Restart Windows for full effect";
            if (failed > 0)
                MessageBox.Show("Some changes failed:\n" + string.Join("\n", errors),
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            // Re-sync the Optimize/Customize/Security toggles and the
            // preset ratings, like a preset apply does.
            BuildTweakTab(OptimizePanel, new[] { "Privacy", "Gaming", "Performance", "Network", "Power", "AI", "GPU" });
            BuildTweakTab(CustomizePanel, new[] { "Theme", "Taskbar", "Explorer", "Start" });
            BuildTweakTab(SecurityTweaksPanel, new[] { "Security" });
            RefreshPresetRatings();
            // Re-check states so applied tweaks leave the plan.
            await BuildAiPlanAsync();
            AiStatus.Text = result + ".";
            AiAskButton.IsEnabled = true;
        }

        // ---------- Tweaks (toggle switches) ----------

        private void BuildTweakTab(StackPanel panel, string[] categories)
        {
            _buildingUi = true;
            try
            {
                panel.Children.Clear();
                foreach (string cat in categories)
                {
                    var tweaks = _tweakDefs.Where(t => t.Category == cat).ToList();
                    if (tweaks.Count == 0) continue;

                    var group = new GroupBox
                    {
                        Header = cat,
                        Margin = new Thickness(0, 0, 0, 12),
                        Padding = new Thickness(12, 8, 12, 8)
                    };
                    var stack = new StackPanel();
                    foreach (var tw in tweaks)
                    {
                        TweakState state = _tweaks.GetState(tw);
                        var row = new Grid { Margin = new Thickness(0, 8, 0, 8) };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                        var left = new StackPanel();
                        var nameRow = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        nameRow.Children.Add(new TextBlock
                        {
                            Text = tw.Name,
                            FontWeight = FontWeights.SemiBold,
                            TextWrapping = TextWrapping.Wrap,
                            VerticalAlignment = VerticalAlignment.Center
                        });
                        if (tw.Recommended)
                        {
                            nameRow.Children.Add(new Border
                            {
                                Background = (Brush)FindResource("DkAccentBrush"),
                                CornerRadius = new CornerRadius(4),
                                Padding = new Thickness(8, 2, 8, 2),
                                Margin = new Thickness(8, 0, 0, 0),
                                VerticalAlignment = VerticalAlignment.Center,
                                Child = new TextBlock
                                {
                                    Text = "★ Recommended",
                                    FontSize = 11,
                                    FontWeight = FontWeights.SemiBold,
                                    Foreground = Brushes.White,
                                    VerticalAlignment = VerticalAlignment.Center
                                }
                            });
                        }
                        left.Children.Add(nameRow);
                        left.Children.Add(new TextBlock
                        {
                            Text = tw.Description + (tw.RequiresReboot ? " (Restart required.)" : ""),
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = (Brush)FindResource("DkMutedBrush"),
                            Margin = new Thickness(0, 2, 0, 0),
                            FontSize = 12
                        });
                        if (_tweakConflicts.TryGetValue(tw.Id, out var conflicts) && conflicts.Count > 0)
                        {
                            left.Children.Add(new TextBlock
                            {
                                Text = "⚠ Conflicts with " + string.Join(", ", conflicts) +
                                       ". They change the same setting, so the last one applied wins.",
                                TextWrapping = TextWrapping.Wrap,
                                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F0A832")),
                                Margin = new Thickness(0, 2, 0, 0),
                                FontSize = 12
                            });
                        }
                        row.Children.Add(left);
                        row.Tag = tw;

                        var toggle = new CheckBox
                        {
                            Style = (Style)FindResource("ToggleSwitch"),
                            Tag = tw,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(16, 0, 0, 0)
                        };
                        toggle.IsChecked = state == TweakState.Applied;
                        if (state == TweakState.Unknown)
                        {
                            toggle.IsEnabled = false;
                            string why = _tweaks.GetStateError(tw);
                            toggle.ToolTip = "Could not read current state" +
                                (string.IsNullOrEmpty(why) ? "" : ": " + why);
                        }
                        toggle.Checked += TweakBox_Toggled;
                        toggle.Unchecked += TweakBox_Toggled;
                        Grid.SetColumn(toggle, 1);
                        row.Children.Add(toggle);

                        stack.Children.Add(row);
                        if (tw != tweaks[tweaks.Count - 1])
                            stack.Children.Add(new Separator
                            {
                                Background = (Brush)FindResource("DkCardBorderBrush"),
                                Margin = new Thickness(0, 2, 0, 2)
                            });
                    }
                    group.Content = stack;
                    panel.Children.Add(group);
                }
            }
            finally
            {
                _buildingUi = false;
            }
        }

        // Two tweaks conflict when their Apply operations write different data to
        // the same registry value — applying both means the last one silently wins.
        private void BuildConflictMap()
        {
            _tweakConflicts.Clear();
            var byTarget = new Dictionary<string, List<TweakDefinition>>();
            foreach (var tw in _tweakDefs)
            {
                foreach (var op in tw.Apply ?? Enumerable.Empty<RegistryOperation>())
                {
                    string key = ((op.Hive ?? "").ToUpperInvariant() + "\\" +
                                  (op.KeyPath ?? "").ToUpperInvariant() + "\\" +
                                  (op.ValueName ?? "").ToUpperInvariant());
                    if (!byTarget.TryGetValue(key, out var list))
                        byTarget[key] = list = new List<TweakDefinition>();
                    if (!list.Contains(tw)) list.Add(tw);
                }
            }
            foreach (var kv in byTarget)
            {
                var writers = kv.Value;
                if (writers.Count < 2) continue;
                var dataGroups = writers
                    .Select(tw => (tw.Apply ?? Enumerable.Empty<RegistryOperation>())
                        .FirstOrDefault(o => ((o.Hive ?? "").ToUpperInvariant() + "\\" +
                                              (o.KeyPath ?? "").ToUpperInvariant() + "\\" +
                                              (o.ValueName ?? "").ToUpperInvariant()) == kv.Key))
                    .Where(o => o != null)
                    .Select(o => (o.Data ?? "<delete>").ToUpperInvariant())
                    .Distinct()
                    .ToList();
                if (dataGroups.Count < 2) continue; // same value, no real conflict
                foreach (var tw in writers)
                    _tweakConflicts[tw.Id] = writers.Where(o => o != tw)
                        .Select(o => o.Name).Distinct().ToList();
            }
        }

        private void TweakSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (TweakSearchBox == null || OptimizePanel == null) return;
            string q = (TweakSearchBox.Text ?? "").Trim().ToLowerInvariant();
            bool anyGroup = false;
            foreach (var child in OptimizePanel.Children)
            {
                var group = child as GroupBox;
                if (group == null) continue;
                var stack = group.Content as StackPanel;
                if (stack == null) continue;
                bool anyRow = false;
                foreach (var rowChild in stack.Children)
                {
                    var row = rowChild as Grid;
                    if (row == null) continue;
                    var tw = row.Tag as TweakDefinition;
                    bool show = tw != null && (q.Length == 0 ||
                        (tw.Name ?? "").ToLowerInvariant().Contains(q) ||
                        (tw.Description ?? "").ToLowerInvariant().Contains(q) ||
                        (tw.Category ?? "").ToLowerInvariant().Contains(q));
                    row.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    if (show) anyRow = true;
                }
                foreach (var rowChild in stack.Children)
                    if (rowChild is Separator sep)
                        sep.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                group.Visibility = anyRow ? Visibility.Visible : Visibility.Collapsed;
                if (anyRow) anyGroup = true;
            }
            TweakSearchEmpty.Visibility = anyGroup ? Visibility.Collapsed : Visibility.Visible;
        }

        private void TweakBox_Toggled(object sender, RoutedEventArgs e)
        {
            if (_buildingUi) return;var cb = (CheckBox)sender;
            var tw = (TweakDefinition)cb.Tag;
            try
            {
                if (cb.IsChecked == true)
                    _tweaks.Apply(tw);
                else
                    _tweaks.Revert(tw);
                SetStatus(tw.Name + (cb.IsChecked == true ? " applied." : " reverted.")
                    + (tw.RequiresReboot ? " Restart Windows to take full effect." : ""));
            }
            catch (Exception ex)
            {
                _buildingUi = true;
                try { cb.IsChecked = _tweaks.GetState(tw) == TweakState.Applied; }
                finally { _buildingUi = false; }
                SetStatus("Error: " + ex.Message);
                MessageBox.Show("Failed to change setting:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // ---------- Presets (visual cards) ----------

        private static readonly Dictionary<string, string> PresetDotColors =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Balanced", "#4CAF50" },
                { "Gaming", "#42A5F5" },
                { "Max Performance", "#FFA726" }
            };

        private void BuildPresetsTab()
        {
            PresetsPanel.Children.Clear();
            _presetRatingLabels.Clear();
            foreach (var preset in _presetDefs)
            {
                string dotHex = PresetDotColors.TryGetValue(preset.Name, out var hex)
                    ? hex : "#8B5CF6";

                var card = new Border
                {
                    Style = (Style)FindResource("Card"),
                    Margin = new Thickness(0, 0, 12, 12)
                };
                var stack = new StackPanel();

                var header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                header.Children.Add(new Ellipse
                {
                    Width = 12, Height = 12,
                    Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dotHex)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                });
                header.Children.Add(new TextBlock
                {
                    Text = preset.Name,
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                });
                stack.Children.Add(header);

                stack.Children.Add(new TextBlock
                {
                    Text = preset.Description,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (Brush)FindResource("DkMutedBrush"),
                    Margin = new Thickness(0, 0, 0, 10),
                    FontSize = 12,
                    MinHeight = 48
                });

                var ratingLabel = new TextBlock
                {
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 10),
                    MinHeight = 36
                };
                stack.Children.Add(ratingLabel);

                if (PresetNeedsReboot(preset))
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = "Restart Windows afterwards for full effect.",
                        Foreground = (Brush)FindResource("DkMutedBrush"),
                        FontSize = 12,
                        Margin = new Thickness(0, 0, 0, 10)
                    });
                }

                var applyBtn = new Button
                {
                    Content = "Apply preset",
                    Style = (Style)FindResource("AccentButton"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Tag = preset
                };
                applyBtn.Click += PresetApply_Click;
                stack.Children.Add(applyBtn);

                card.Child = stack;
                PresetsPanel.Children.Add(card);
                _presetRatingLabels[preset.Id] = ratingLabel;
            }
            RefreshPresetRatings();
            _ = UpdatePresetBootImpactAsync();
        }

        private bool PresetNeedsReboot(PresetDefinition preset)
        {
            var ids = (preset.Tweaks ?? Enumerable.Empty<string>())
                .Concat(PresetService.ResolveRevertIds(preset, _tweakDefs));
            return ids.Select(id => _tweakDefs.FirstOrDefault(t => t.Id == id))
                .Any(tw => tw != null && tw.RequiresReboot);
        }

        private void RefreshPresetRatings()
        {
            if (_presetRatingLabels.Count == 0) return;
            foreach (var preset in _presetDefs)
            {
                if (!_presetRatingLabels.TryGetValue(preset.Id, out var label)) continue;
                label.Text = ImpactRatingText(_presets.Evaluate(preset, _tweakDefs, _tweaks));
            }
        }

        // The rating is measured live on this PC: the share of the preset's
        // improvements that are not active yet. More pending = more it helps.
        private static string ImpactRatingText(PresetImpact impact)
        {
            if (impact.Measurable == 0)
                return "☆☆☆☆☆  Can't measure on this PC";
            if (impact.Pending == 0)
                return "✓ Already applied. Nothing to gain right now";
            double frac = (double)impact.Pending / impact.Measurable;
            string stars = frac >= 0.8 ? "★★★★★"
                : frac >= 0.6 ? "★★★★☆"
                : frac >= 0.4 ? "★★★☆☆"
                : frac >= 0.2 ? "★★☆☆☆"
                : "★☆☆☆☆";
            string level = frac >= 0.8 ? "very high impact"
                : frac >= 0.6 ? "high impact"
                : frac >= 0.4 ? "moderate impact"
                : frac >= 0.2 ? "low impact"
                : "minimal impact";
            return stars + "  " + impact.Pending + " of " + impact.Measurable +
                " changes pending. " + char.ToUpper(level[0]) + level.Substring(1);
        }

        private void PresetApply_Click(object sender, RoutedEventArgs e)
        {
            var preset = (PresetDefinition)((Button)sender).Tag;
            var impact = _presets.Evaluate(preset, _tweakDefs, _tweaks);
            if (impact.Pending == 0)
            {
                SetStatus(preset.Name + " preset is already fully applied.");
                return;
            }
            bool needsReboot = PresetNeedsReboot(preset);
            var confirm = MessageBox.Show(
                "Apply the " + preset.Name + " preset?\n\nThis will change " +
                impact.Pending + (impact.Pending == 1 ? " setting." : " settings.") +
                (needsReboot ? "\n\nRestart Windows afterwards for full effect." : ""),
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            int applied = 0, reverted = 0, failed = 0;
            var errors = new List<string>();
            // Plan-scoped power settings are written to the active plan, so
            // the plan switch must run before any of them — regardless of
            // the order in presets.json (finding 1).
            var applyIds = (preset.Tweaks ?? Enumerable.Empty<string>())
                .OrderBy(id => string.Equals(id, "power.ultimatePerf", StringComparison.OrdinalIgnoreCase) ? 0 : 1);
            foreach (string id in applyIds)
            {
                var tw = _tweakDefs.FirstOrDefault(t => t.Id == id);
                if (tw == null) continue;
                if (_tweaks.GetState(tw) != TweakState.NotApplied) continue;
                try { _tweaks.Apply(tw); applied++; }
                catch (Exception ex) { failed++; errors.Add(tw.Name + ": " + ex.Message); }
            }
            foreach (string id in PresetService.ResolveRevertIds(preset, _tweakDefs))
            {
                var tw = _tweakDefs.FirstOrDefault(t => t.Id == id);
                if (tw == null) continue;
                if (_tweaks.GetState(tw) != TweakState.Applied) continue;
                try { _tweaks.Revert(tw); reverted++; }
                catch (Exception ex) { failed++; errors.Add(tw.Name + ": " + ex.Message); }
            }
            var changedParts = new List<string>();
            if (applied > 0) changedParts.Add(applied + " applied");
            if (reverted > 0) changedParts.Add(reverted + " reverted");
            string changed = changedParts.Count > 0 ? string.Join(", ", changedParts) : "no changes";
            SetStatus(preset.Name + " preset: " + changed +
                (failed > 0 ? ", " + failed + " failed." : ".") +
                (needsReboot ? " Restart Windows for full effect." : ""));
            if (failed > 0)
                MessageBox.Show("Some preset changes failed:\n" + string.Join("\n", errors),
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            // Re-sync the Optimize/Customize/Security toggles and the ratings.
            BuildTweakTab(OptimizePanel, new[] { "Privacy", "Gaming", "Performance", "Network", "Power", "AI", "GPU" });
            BuildTweakTab(CustomizePanel, new[] { "Theme", "Taskbar", "Explorer", "Start" });
            BuildTweakTab(SecurityTweaksPanel, new[] { "Security" });
            RefreshPresetRatings();
            _ = RecordBootBaselineAsync(preset);
        }

        // Snapshot boot performance when a preset is applied, so the next
        // boots can be measured against it (see UpdatePresetBootImpactAsync).
        private async Task RecordBootBaselineAsync(PresetDefinition preset)
        {
            try
            {
                var stats = await _boot.GetBootStatsAsync();
                var lastBoot = await _boot.GetLastBootTimeAsync();
                if (stats.SampleCount == 0 || double.IsNaN(stats.AvgSec)) return;
                var s = _settings.Settings;
                s.BootBaselinePreset = preset.Name;
                s.BootBaselineAvgSec = stats.AvgSec;
                s.BootBaselineBootId =
                    lastBoot == DateTime.MinValue ? "" : lastBoot.Ticks.ToString();
                s.BootBaselineDate = DateTime.Now.ToString("MMM d");
                _settings.Save();
                await UpdatePresetBootImpactAsync();
            }
            catch { }
        }

        private async Task UpdatePresetBootImpactAsync()
        {
            try
            {
                var s = _settings.Settings;
                if (PresetBootImpact == null ||
                    string.IsNullOrEmpty(s.BootBaselinePreset) || s.BootBaselineAvgSec < 0)
                {
                    if (PresetBootImpact != null)
                        PresetBootImpact.Visibility = Visibility.Collapsed;
                    return;
                }
                var stats = await _boot.GetBootStatsAsync();
                var lastBoot = await _boot.GetLastBootTimeAsync();
                string bootId =
                    lastBoot == DateTime.MinValue ? "" : lastBoot.Ticks.ToString();
                Dispatcher.Invoke(() =>
                {
                    if (double.IsNaN(stats.AvgSec) || stats.SampleCount == 0)
                    {
                        PresetBootImpact.Visibility = Visibility.Collapsed;
                        return;
                    }
                    double delta = s.BootBaselineAvgSec - stats.AvgSec; // + = faster now
                    string change = Math.Abs(delta) < 0.5 ? "about the same"
                        : Math.Abs(delta).ToString("0") + "s " +
                          (delta > 0 ? "faster" : "slower");
                    string note = bootId != s.BootBaselineBootId
                        ? ". Measured across reboots since then"
                        : ". Restart Windows to measure the difference";
                    PresetBootImpact.Text = "Measured boot impact: " + s.BootBaselinePreset +
                        " applied " + s.BootBaselineDate + ", boot went " +
                        s.BootBaselineAvgSec.ToString("0") + "s → " +
                        stats.AvgSec.ToString("0") + "s (" + change + ")" + note + ".";
                    PresetBootImpact.Visibility = Visibility.Visible;
                });
            }
            catch { }
        }

        // ---------- Cleanup: analyze + determinate clean + summary ----------

        private void CleanMode_Changed(object sender, RoutedEventArgs e)
        {
            if (ModeHint == null) return;
            bool quick = ModeQuick.IsChecked == true;
            ModeHint.Text = quick
                ? "Quick Clean targets the fast, safe temp locations. Full Clean covers every category below."
                : "Full Clean covers every category below. This takes longer than Quick Clean.";
            // Mode changed -> any previous analysis no longer applies.
            _analyses.Clear();
            CatList.Children.Clear();
            CatCard.Visibility = Visibility.Collapsed;
            SummaryCard.Visibility = Visibility.Collapsed;
            CleanButton.IsEnabled = false;
            FreedLabel.Text = "";
        }

        private async void Analyze_Click(object sender, RoutedEventArgs e)
        {
            await AnalyzeAsync();
        }

        private async Task AnalyzeAsync(bool silent = false, bool? quickOverride = null)
        {
            // Re-entrancy guard (finding 4): a scheduled clean can start
            // while a manual one runs.
            if (_cleanRunning) return;
            _cleanRunning = true;
            try
            {
                await AnalyzeCoreAsync(silent, quickOverride);
            }
            finally
            {
                _cleanRunning = false;
            }
        }

        private async Task AnalyzeCoreAsync(bool silent, bool? quickOverride)
        {
            AnalyzeButton.IsEnabled = false;
            CatCard.Visibility = Visibility.Collapsed;
            SummaryCard.Visibility = Visibility.Collapsed;
            CleanButton.IsEnabled = false;
            FreedLabel.Text = "";
            CatList.Children.Clear();
            _analyses.Clear();

            bool quick = quickOverride ?? (ModeQuick.IsChecked == true);
            var allCats = _cleanup.LoadCategories();
            if (allCats.Count == 0)
            {
                // LoadCategories returns empty on a missing/corrupt
                // Data\cleanup.json instead of throwing; say so plainly
                // rather than showing a 0-category analysis (or crashing,
                // as before). This also covers the Quick/Full Clean buttons,
                // which route through here.
                SetStatus("Analysis failed: cleanup data could not be loaded.");
                if (!silent)
                    MessageBox.Show("Could not load the cleanup categories (Data\\cleanup.json is missing or corrupt). " +
                        "Reinstalling the app restores it; nothing was cleaned.",
                        "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
                AnalyzeButton.IsEnabled = true;
                return;
            }
            var cats = allCats.Where(c => !quick || c.QuickClean).ToList();
            SetStatus("Analyzing " + cats.Count + " categories...");

            // Scan the categories in parallel: each one walks an
            // independent directory tree, so on an SSD this is far
            // faster than one at a time. Capped at 4 at once so
            // spinning disks don't thrash. Each scan stays
            // fault-isolated, like the old sequential loop.
            using var gate = new SemaphoreSlim(4);
            var scanTasks = cats.Select(async cat =>
            {
                await gate.WaitAsync();
                try { return await _cleanup.ScanDetailedAsync(cat); }
                catch { return new ScanResult(); }
                finally { gate.Release(); }
            }).ToList();
            var results = await Task.WhenAll(scanTasks);

            for (int i = 0; i < cats.Count; i++)
            {
                _analyses.Add(new CategoryAnalysis
                {
                    Cat = cats[i],
                    Bytes = results[i].Bytes,
                    Files = results[i].Files,
                    Box = null
                });
            }

            RefreshCategoryRows();
            SetStatus("Analysis complete: " + FormatBytes(_analyses.Sum(a => a.Bytes)) + " found.");
            AnalyzeButton.IsEnabled = true;
        }

        /// <summary>
        /// (Re)builds the category list rows from _analyses, in category
        /// order. Used by Analyze and by the post-clean refresh, which
        /// updates the numbers from the clean's own results instead of
        /// re-walking every category.
        /// </summary>
        private void RefreshCategoryRows()
        {
            var muted = (Brush)FindResource("DkMutedBrush");
            CatList.Children.Clear();
            long totalBytes = 0, totalFiles = 0;
            foreach (var a in _analyses)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var cb = new CheckBox { Margin = new Thickness(0, 4, 0, 4), VerticalAlignment = VerticalAlignment.Center };
                var content = new StackPanel();
                content.Children.Add(new TextBlock
                {
                    Text = a.Cat.Name,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                content.Children.Add(new TextBlock
                {
                    Text = a.Cat.Description,
                    FontSize = 11,
                    Foreground = muted,
                    TextWrapping = TextWrapping.Wrap
                });
                cb.Content = content;
                cb.IsChecked = a.Bytes > 0;
                cb.IsEnabled = a.Bytes > 0;
                row.Children.Add(cb);

                row.Children.Add(new TextBlock
                {
                    Text = FormatBytes(a.Bytes) + " · " + a.Files + " files",
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = muted,
                    Margin = new Thickness(16, 0, 0, 0)
                });
                Grid.SetColumn(row.Children[1], 1);

                CatList.Children.Add(row);
                a.Box = cb;
                totalBytes += a.Bytes;
                totalFiles += a.Files;
            }

            AnalyzeTotal.Text = _analyses.Count + " categories · " + FormatBytes(totalBytes) +
                " reclaimable · " + totalFiles + " files";
            CatCard.Visibility = Visibility.Visible;
            CleanButton.IsEnabled = _analyses.Any(a => a.Bytes > 0);
        }

        private async void Clean_Click(object sender, RoutedEventArgs e)
        {
            await CleanSelectedAsync();
        }

        private void CancelClean_Click(object sender, RoutedEventArgs e)
        {
            if (_cleanCts != null) _cleanCts.Cancel();
        }

        // Returns true when the clean ran to completion (or there was
        // nothing to clean); false when it was cancelled, failed, declined,
        // or another clean was already running. The scheduled run stamps
        // LastScheduledClean only on true (finding 1).
        private async Task<bool> CleanSelectedAsync(bool silent = false, bool? quickOverride = null)
        {
            if (_cleanRunning) return false;
            _cleanRunning = true;
            try
            {
                return await CleanSelectedCoreAsync(silent, quickOverride);
            }
            finally
            {
                _cleanRunning = false;
            }
        }

        private async Task<bool> CleanSelectedCoreAsync(bool silent, bool? quickOverride)
        {
            var selected = _analyses.Where(a => a.Box.IsChecked == true && a.Bytes > 0).ToList();
            if (selected.Count == 0)
            {
                if (!silent)
                    MessageBox.Show("Tick at least one category with files to clean first. Press Analyze if you haven't yet.",
                        "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return true;
            }
            string mode = (quickOverride ?? (ModeQuick.IsChecked == true)) ? "Quick Clean" : "Full Clean";
            if (!silent)
            {
                var confirm = MessageBox.Show(
                    mode + " will delete temporary and cache files in " + selected.Count +
                    " categor" + (selected.Count == 1 ? "y" : "ies") +
                    " (" + FormatBytes(selected.Sum(a => a.Bytes)) + ").\n\nYour personal files are not touched. Continue?",
                    "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return false;
            }

            SetCleanUiRunning(true);
            _cleanCts = new CancellationTokenSource();
            SummaryCard.Visibility = Visibility.Collapsed;
            ProgressCard.Visibility = Visibility.Visible;
            CleanProgress.Value = 0;
            CleanProgress.IsIndeterminate = false;
            ProgressPct.Text = "0%";
            ProgressFile.Text = "";
            CleanLog.Items.Clear();
            CleanLog.Items.Add("=== " + mode + " ===");
            FreedLabel.Text = "";

            long totalFilesPlanned = Math.Max(1, selected.Sum(a => a.Files));
            long bytesFreed = 0, filesDeleted = 0, filesSkipped = 0;
            string currentCat = null;
            long catStartBytes = 0, catStartFiles = 0, catStartSkipped = 0;
            string catSkipKind = "";
            string topSkipKind = "";
            long topSkipped = 0;
            var perCat = new List<Tuple<string, long, long, long, string>>();

            var progress = new Progress<CleanupProgress>(p =>
            {
                if (p.Category == "Done")
                {
                    bytesFreed = p.BytesFreed;
                    filesDeleted = p.FilesDeleted;
                    filesSkipped = p.SkippedFiles;
                    ProgressStage.Text = "Finishing…";
                    return;
                }
                if (p.Category != currentCat)
                {
                    if (currentCat != null)
                    {
                        long cs = filesSkipped - catStartSkipped;
                        perCat.Add(Tuple.Create(currentCat, bytesFreed - catStartBytes,
                            filesDeleted - catStartFiles, cs, catSkipKind));
                        if (cs > topSkipped) { topSkipped = cs; topSkipKind = catSkipKind; }
                    }
                    currentCat = p.Category;
                    catStartBytes = bytesFreed;
                    catStartFiles = filesDeleted;
                    catStartSkipped = filesSkipped;
                    catSkipKind = "";
                    ProgressStage.Text = "Cleaning " + p.Category + "…";
                }
                bytesFreed = p.BytesFreed;
                filesDeleted = p.FilesDeleted;
                filesSkipped = p.SkippedFiles;
                if (!string.IsNullOrEmpty(p.SkipKind)) catSkipKind = p.SkipKind;
                double pct = Math.Min(100, (double)filesDeleted / totalFilesPlanned * 100);
                CleanProgress.Value = pct;
                ProgressPct.Text = ((int)pct) + "%";
                if (!string.IsNullOrEmpty(p.CurrentFile))
                {
                    string shown = CensorUserName(p.CurrentFile);
                    ProgressFile.Text = shown;
                    CleanLog.Items.Add(shown);
                    if (CleanLog.Items.Count > 400) CleanLog.Items.RemoveAt(0);
                    CleanLog.ScrollIntoView(CleanLog.Items[CleanLog.Items.Count - 1]);
                }
                FreedLabel.Text = FormatBytes(bytesFreed) + " freed · " + filesDeleted + " files";
            });

            var cleanStarted = DateTime.Now;
            try
            {
                await _cleanup.CleanAsync(selected.Select(a => a.Cat).ToList(), progress, _cleanCts.Token);
                if (currentCat != null)
                {
                    long cs = filesSkipped - catStartSkipped;
                    perCat.Add(Tuple.Create(currentCat, bytesFreed - catStartBytes,
                        filesDeleted - catStartFiles, cs, catSkipKind));
                    if (cs > topSkipped) { topSkipped = cs; topSkipKind = catSkipKind; }
                }

                CleanProgress.Value = 100;
                ProgressPct.Text = "100%";
                ProgressStage.Text = "Done";
                ProgressFile.Text = "";
                CleanLog.Items.Add("=== Done: " + FormatBytes(bytesFreed) + " freed ===");
                if (filesSkipped > 0)
                    CleanLog.Items.Add("=== " + filesSkipped + " files could not be deleted" +
                        (string.IsNullOrEmpty(topSkipKind) ? "" : " (" + topSkipKind + ")") + " ===");

                // Post-clean summary, per category.
                SummaryList.Children.Clear();
                var muted = (Brush)FindResource("DkMutedBrush");
                foreach (var pc in perCat)
                {
                    var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.Children.Add(new TextBlock { Text = pc.Item1, TextWrapping = TextWrapping.Wrap });
                    var amtText = FormatBytes(pc.Item2) + " · " + pc.Item3 + " files";
                    if (pc.Item4 > 0)
                        amtText += " · " + pc.Item4 + " skipped" +
                            (string.IsNullOrEmpty(pc.Item5) ? "" : " (" + pc.Item5 + ")");
                    var amt = new TextBlock
                    {
                        Text = amtText,
                        Foreground = muted,
                        Margin = new Thickness(16, 0, 0, 0)
                    };
                    Grid.SetColumn(amt, 1);
                    row.Children.Add(amt);
                    SummaryList.Children.Add(row);
                }
                SummaryTotal.Text = FormatBytes(bytesFreed) + " · " + filesDeleted + " files";
                SummaryCard.Visibility = Visibility.Visible;
                _reportMode = mode;
                _reportBytes = bytesFreed;
                _reportFiles = filesDeleted;
                _reportSkipped = filesSkipped;
                _reportSeconds = (DateTime.Now - cleanStarted).TotalSeconds;
                _reportDate = DateTime.Now;
                _reportCats = new List<Tuple<string, long, long, long, string>>(perCat);

                SetStatus("Clean complete: " + FormatBytes(bytesFreed) + " freed.");
                // Record it for the Schedule page stats (this week / all time).
                _cleanHistory.Record(bytesFreed, silent ? "Scheduled" : mode);
                RefreshSchedulePage();
                if (!silent)
                    MessageBox.Show(mode + " complete.\n" + FormatBytes(bytesFreed) + " freed in " +
                        filesDeleted + " files.", "Sarah's Toolkit", MessageBoxButton.OK,
                        MessageBoxImage.Information);
                // No follow-up re-analyze: it re-walked every category a
                // third time (analyze -> clean -> re-analyze) just to show
                // ~0 remaining. The clean already measured what was freed
                // per category, so update the list from that instead.
                // Skipped files stay counted in the remainder.
                foreach (var pc in perCat)
                {
                    var a = _analyses.FirstOrDefault(x => x.Cat.Name == pc.Item1);
                    if (a != null)
                    {
                        a.Bytes = Math.Max(0, a.Bytes - pc.Item2);
                        a.Files = Math.Max(0, a.Files - pc.Item3);
                    }
                }
                RefreshCategoryRows();
                return true;
            }
            catch (OperationCanceledException)
            {
                SetStatus("Clean cancelled.");
                CleanLog.Items.Add("=== Cancelled ===");
                ProgressStage.Text = "Cancelled";
                return false;
            }
            catch (Exception ex)
            {
                SetStatus("Clean failed.");
                if (!silent)
                    MessageBox.Show("Clean failed:\n" + ex.Message,
                        "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            finally
            {
                SetCleanUiRunning(false);
            }
        }

        private void SetCleanUiRunning(bool running)
        {
            AnalyzeButton.IsEnabled = !running;
            CleanButton.IsEnabled = !running;
            CancelCleanButton.IsEnabled = running;
            if (running) ProgressCard.Visibility = Visibility.Visible;
        }

        // ---------- Scheduled cleaning ----------

        private static readonly string[] ScheduleOptions =
            { "Off", "Startup", "Daily", "Weekly", "Monthly" };

        private void ScheduleFrequency_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_applyingSettings || ScheduleFrequencyCombo.SelectedIndex < 0) return;
            _settings.Settings.ScheduledClean = ScheduleOptions[ScheduleFrequencyCombo.SelectedIndex];
            _settings.Save();
            RefreshSchedulePage();
        }

        private void RefreshSchedulePage()
        {
            if (ScheduleFrequencyCombo == null) return;
            int idx = Array.IndexOf(ScheduleOptions, _settings.Settings.ScheduledClean);
            if (idx < 0) idx = 0;
            if (ScheduleFrequencyCombo.SelectedIndex != idx)
                ScheduleFrequencyCombo.SelectedIndex = idx;

            FreedWeekValue.Text = FormatBytes(_cleanHistory.FreedThisWeek);
            FreedAllTimeValue.Text = FormatBytes(_cleanHistory.FreedAllTime);

            var last = _cleanHistory.LastClean;
            ScheduleLastClean.Text = last == null
                ? "No cleans recorded yet."
                : "Last clean: " + last.Timestamp.ToString("MMM d, h:mm tt") +
                  " · " + FormatBytes(last.BytesFreed) + " · " + last.Kind;

            string freq = _settings.Settings.ScheduledClean;
            DateTime lastRun;
            bool hasLastRun = DateTime.TryParse(_settings.Settings.LastScheduledClean, out lastRun);
            if (freq == "Off")
                ScheduleStatus.Text = "Scheduled cleaning is off.";
            else if (!hasLastRun)
                ScheduleStatus.Text = "Never run on a schedule yet. First run is on the next launch.";
            else if (freq == "Startup")
                ScheduleStatus.Text = "Last scheduled clean: " + lastRun.ToString("MMM d, h:mm tt") +
                    " · Runs again every time the app starts.";
            else
            {
                DateTime next = freq == "Daily" ? lastRun.AddDays(1)
                    : freq == "Weekly" ? lastRun.AddDays(7) : lastRun.AddDays(30);
                ScheduleStatus.Text = "Last scheduled clean: " + lastRun.ToString("MMM d, h:mm tt") +
                    " · Next run around " + next.ToString("MMM d, h:mm tt") + ".";
            }

            // Recent cleans, newest first (up to 8).
            ScheduleHistoryList.Children.Clear();
            var muted = (Brush)FindResource("DkMutedBrush");
            var recent = _cleanHistory.Records.Reverse().Take(8).ToList();
            if (recent.Count == 0)
            {
                ScheduleHistoryList.Children.Add(new TextBlock
                {
                    Text = "Nothing here yet. Run a clean and it'll show up.",
                    Foreground = muted
                });
            }
            else
            {
                foreach (var r in recent)
                {
                    var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.Children.Add(new TextBlock
                    {
                        Text = r.Timestamp.ToString("MMM d, h:mm tt") + " · " + r.Kind,
                        TextWrapping = TextWrapping.Wrap
                    });
                    var amt = new TextBlock
                    {
                        Text = FormatBytes(r.BytesFreed),
                        Foreground = muted,
                        Margin = new Thickness(16, 0, 0, 0)
                    };
                    Grid.SetColumn(amt, 1);
                    row.Children.Add(amt);
                    ScheduleHistoryList.Children.Add(row);
                }
            }
        }

        /// <summary>Decides whether a scheduled clean is due, and runs it
        /// silently in the background if so. Called after the splash has
        /// closed so it never holds up launch.</summary>
        private async Task RunScheduledCleanIfDueAsync()
        {
            string freq = _settings.Settings.ScheduledClean;
            if (string.IsNullOrEmpty(freq) || freq == "Off") return;

            if (freq != "Startup")
            {
                DateTime lastRun;
                if (DateTime.TryParse(_settings.Settings.LastScheduledClean, out lastRun))
                {
                    double days = (DateTime.Now - lastRun).TotalDays;
                    if (freq == "Daily" && days < 1) return;
                    if (freq == "Weekly" && days < 7) return;
                    if (freq == "Monthly" && days < 30) return;
                }
            }

            await RunScheduledCleanAsync();
        }

        private async void ScheduleRunNow_Click(object sender, RoutedEventArgs e)
        {
            await RunScheduledCleanAsync();
        }

        private async Task RunScheduledCleanAsync()
        {
            if (_cleanRunning) return;
            if (ScheduleRunNowButton != null) ScheduleRunNowButton.IsEnabled = false;
            try
            {
                // AnalyzeAsync pops a dialog when the cleanup data can't be
                // loaded; a scheduled run must stay silent, so check first.
                if (_cleanup.LoadCategories().Count == 0) return;
                // Run as Quick Clean without touching the user's Cleanup
                // page: the mode is a parameter now, so the radio button
                // stays where they left it and their analysis survives.
                try { await AnalyzeAsync(silent: true, quickOverride: true); }
                catch { return; }
                if (_analyses == null || _analyses.Count == 0) return;
                bool ok = await CleanSelectedAsync(silent: true, quickOverride: true);
                // Only stamp the run when it actually cleaned: a cancelled
                // or failed run must retry next time, not a full interval
                // later (finding 1).
                if (ok)
                {
                    _settings.Settings.LastScheduledClean = DateTime.Now.ToString("o");
                    _settings.Save();
                }
                RefreshSchedulePage();
            }
            finally
            {
                if (ScheduleRunNowButton != null) ScheduleRunNowButton.IsEnabled = true;
            }
        }

        // ---------- Duplicate finder (Tools > Files) ----------

        private async void FindDuplicates_Click(object sender, RoutedEventArgs e)
        {
            FindDuplicatesBtn.IsEnabled = false;
            CancelDupScanBtn.IsEnabled = true;
            _dupCts = new CancellationTokenSource();
            ToolsOutput.Text = "Scanning Downloads and Documents for identical files…\r\n";
            var progress = new Progress<string>(s => ToolsOutput.AppendText(s + "\r\n"));
            try
            {
                var result = await _dups.ScanAsync(progress, _dupCts.Token);
                _dupGroups = result.Groups;
                ToolsOutput.AppendText($"Done: {result.FilesScanned} files scanned, {result.Groups.Count} duplicate groups, " +
                    $"{FormatBytes(result.TotalReclaimable)} reclaimable.\r\n");
                if (result.SkippedFiles > 0)
                    ToolsOutput.AppendText($"{result.SkippedFiles} files skipped (locked or unreadable).\r\n");
                int shown = 0;
                foreach (var g in result.Groups)
                {
                    if (shown >= 200)
                    {
                        ToolsOutput.AppendText($"…and {result.Groups.Count - shown} more groups (still deletable by index).\r\n");
                        break;
                    }
                    ToolsOutput.AppendText($"Group {shown}: {g.Files.Count} files × {FormatBytes(g.SizeEach)} " +
                        $"(frees {FormatBytes(g.Reclaimable)})\r\n");
                    foreach (var f in g.Files.Take(10))
                        ToolsOutput.AppendText("  " + f.Path + "\r\n");
                    if (g.Files.Count > 10)
                        ToolsOutput.AppendText($"  …and {g.Files.Count - 10} more\r\n");
                    shown++;
                }
                if (result.Groups.Count == 0)
                    ToolsOutput.AppendText("No duplicates found. Nice.\r\n");
            }
            catch (OperationCanceledException)
            {
                ToolsOutput.AppendText("Scan cancelled.\r\n");
            }
            catch (Exception ex)
            {
                ToolsOutput.AppendText("Scan failed: " + ex.Message + "\r\n");
            }
            finally
            {
                FindDuplicatesBtn.IsEnabled = true;
                CancelDupScanBtn.IsEnabled = false;
            }
        }

        private void CancelDupScan_Click(object sender, RoutedEventArgs e)
        {
            _dupCts?.Cancel();
        }

        private void DeleteDuplicates_Click(object sender, RoutedEventArgs e)
        {
            if (_dupGroups == null || _dupGroups.Count == 0)
            {
                MessageBox.Show("Scan for duplicates first.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string raw = (DupIndicesBox.Text ?? "").Trim();
            var indices = new HashSet<int>();
            if (raw.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < _dupGroups.Count; i++) indices.Add(i);
            }
            else
            {
                foreach (var part in raw.Split(','))
                {
                    if (int.TryParse(part.Trim(), out int idx) && idx >= 0 && idx < _dupGroups.Count)
                        indices.Add(idx);
                }
            }
            if (indices.Count == 0)
            {
                MessageBox.Show("Type group numbers (e.g. 0,2,3) or 'all'.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var chosen = indices.Select(i => _dupGroups[i]).ToList();
            long reclaim = chosen.Sum(g => g.Reclaimable);
            int fileCount = chosen.Sum(g => g.Files.Count - 1);
            var confirm = MessageBox.Show(
                $"Delete {fileCount} duplicate files ({FormatBytes(reclaim)}) to the Recycle Bin?\n\n" +
                "The first file in each group is kept. Deleted copies can be restored from the Recycle Bin.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            var (deleted, failed, bytesFreed) = _dups.DeleteGroups(chosen);
            ToolsOutput.AppendText($"Deleted {deleted} files ({FormatBytes(bytesFreed)}) to the Recycle Bin." +
                (failed > 0 ? $" {failed} could not be deleted." : "") + "\r\n");
            _dupGroups = new List<DuplicateGroup>();
            ToolsOutput.AppendText("Scan again to refresh the list.\r\n");
        }

        // ---------- Shareable clean report ----------

        private static string FormatDuration(double seconds)
        {
            if (seconds < 60) return ((int)seconds) + "s";
            return ((int)(seconds / 60)) + "m " + ((int)(seconds % 60)) + "s";
        }

        private string BuildReportText()
        {
            var top = _reportCats.Where(c => c.Item2 > 0).OrderByDescending(c => c.Item2).Take(4).ToList();
            var sb = new StringBuilder();
            sb.AppendLine("Sarah's Toolkit: " + _reportMode);
            sb.AppendLine("💾 " + FormatBytes(_reportBytes) + " freed · " + _reportFiles.ToString("N0") + " files");
            sb.AppendLine("⏱ " + FormatDuration(_reportSeconds) + " · 📅 " + _reportDate.ToString("MMM d, yyyy"));
            if (_reportSkipped > 0)
                sb.AppendLine("⚠ " + _reportSkipped.ToString("N0") + " files skipped");
            if (top.Count > 0)
            {
                sb.AppendLine("Top categories:");
                foreach (var c in top)
                    sb.AppendLine("• " + c.Item1 + ": " + FormatBytes(c.Item2) + " · " + c.Item3.ToString("N0") + " files");
            }
            return sb.ToString().TrimEnd();
        }

        private void CopyReport_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_reportMode))
            {
                MessageBox.Show("Clean something first.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            Clipboard.SetText(BuildReportText());
            SetStatus("Report copied. Paste it into Discord.");
        }

        private void CopyCardImage_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_reportMode))
            {
                MessageBox.Show("Clean something first.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var card = BuildReportCard();
            card.Measure(new Size(640, 360));
            card.Arrange(new Rect(0, 0, 640, 360));
            card.UpdateLayout();
            var bmp = new RenderTargetBitmap(1280, 720, 192, 192, PixelFormats.Pbgra32);
            bmp.Render(card);
            Clipboard.SetImage(bmp);
            SetStatus("Card image copied. Paste it into Discord.");
        }

        private Border BuildReportCard()
        {
            var accent = (Brush)FindResource("DkAccentBrush");
            var muted = (Brush)FindResource("DkMutedBrush");
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = "Sarah's Toolkit", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 4) });
            stack.Children.Add(new TextBlock { Text = _reportMode, FontSize = 15, Foreground = muted, Margin = new Thickness(0, 0, 0, 16) });
            stack.Children.Add(new TextBlock { Text = FormatBytes(_reportBytes) + " freed", FontSize = 46, FontWeight = FontWeights.Bold, Foreground = accent, Margin = new Thickness(0, 0, 0, 4) });
            stack.Children.Add(new TextBlock { Text = _reportFiles.ToString("N0") + " files · " + FormatDuration(_reportSeconds) + " · " + _reportDate.ToString("MMM d, yyyy"), FontSize = 14, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 16) });
            foreach (var c in _reportCats.Where(c => c.Item2 > 0).OrderByDescending(c => c.Item2).Take(3))
                stack.Children.Add(new TextBlock { Text = c.Item1 + ": " + FormatBytes(c.Item2), FontSize = 13, Foreground = muted, Margin = new Thickness(0, 0, 0, 2) });
            stack.Children.Add(new TextBlock { Text = "Cleaned with Sarah's Toolkit", FontSize = 11, Foreground = muted, Margin = new Thickness(0, 16, 0, 0) });
            return new Border
            {
                Width = 640, Height = 360,
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x26)),
                CornerRadius = new CornerRadius(18),
                BorderBrush = accent, BorderThickness = new Thickness(2),
                Padding = new Thickness(28), Child = stack
            };
        }

        // ---------- Copy buttons (paste output into Discord) ----------

        private void CopyCleanLog_Click(object sender, RoutedEventArgs e)
        {
            CopyItemsToClipboard(CleanLog.Items);
        }

        private void CopyToolsOutput_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(ToolsOutput.Text))
                Clipboard.SetText(ToolsOutput.Text);
        }

        private void CopyDevLog_Click(object sender, RoutedEventArgs e)
        {
            CopyItemsToClipboard(DevLog.Items);
        }

        private void CopyItemsToClipboard(System.Collections.IList items)
        {
            var lines = items.Cast<object>().Select(o => o == null ? "" : o.ToString());
            string text = string.Join("\r\n", lines);
            if (!string.IsNullOrEmpty(text))
                Clipboard.SetText(text);
        }

        // ---------- Debloat ----------

        private void BuildDebloatList()
        {
            DebloatPanel.Children.Clear();
            foreach (var app in _debloatApps)
            {
                var cb = new CheckBox
                {
                    Content = app.Name,
                    Tag = app,
                    Margin = new Thickness(0, 2, 0, 2),
                    IsEnabled = false
                };
                DebloatPanel.Children.Add(cb);
            }
        }

        private async void RefreshDebloat_Click(object sender, RoutedEventArgs e)
        {
            await RefreshDebloatInstalledAsync();
        }

        private async Task RefreshDebloatInstalledAsync()
        {
            SetStatus("Checking installed apps (this takes a moment)...");
            try
            {
                await _debloat.RefreshInstalledAsync(_debloatApps);
            }
            catch (Exception ex)
            {
                SetStatus("App check failed: " + ex.Message);
                return;
            }
            var normal = (Brush)FindResource("DkTextBrush");
            // Only installed apps are shown at all; anything not installed is hidden.
            DebloatPanel.Children.Clear();
            foreach (var app in _debloatApps.Where(a => a.Installed))
            {
                DebloatPanel.Children.Add(new CheckBox
                {
                    Content = app.Name,
                    Tag = app,
                    Margin = new Thickness(0, 2, 0, 2),
                    Foreground = normal
                });
            }
            int installed = _debloatApps.Count(a => a.Installed);
            int hidden = _debloatApps.Count - installed;
            if (installed == 0)
            {
                DebloatPanel.Children.Add(new TextBlock
                {
                    Text = _debloatLoadFailed
                        ? "Couldn't load the debloat list. The check didn't run."
                        : "All good. None of the listed bloatware apps are installed on this PC.",
                    Foreground = (Brush)FindResource("DkMutedBrush"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            SetStatus(installed + (installed == 1 ? " installed app shown" : " installed apps shown") +
                (hidden > 0 ? ", " + hidden + " not installed (hidden)" : "") + ".");
        }

        private async void RemoveDebloat_Click(object sender, RoutedEventArgs e)
        {
            var selected = new List<DebloatApp>();
            foreach (CheckBox cb in DebloatPanel.Children.OfType<CheckBox>())
            {
                var app = (DebloatApp)cb.Tag;
                if (cb.IsChecked == true && app.Installed) selected.Add(app);
            }
            if (selected.Count == 0)
            {
                MessageBox.Show("Tick at least one installed app first.",
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var confirm = MessageBox.Show(
                "Remove " + selected.Count + (selected.Count == 1 ? " app?\n\n" : " apps?\n\n") +
                string.Join("\n", selected.Select(a => "• " + a.Name)) +
                "\n\nTo get one back later, reinstall it from the Microsoft Store.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            SetStatus("Removing apps...");
            PowerShellResult result;
            try
            {
                result = await _debloat.RemoveAsync(selected);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Removal failed:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
                SetStatus("Removal failed.");
                return;
            }

            int ok = 0, fail = 0;
            var failedNames = new List<string>();
            foreach (var line in result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = line.Trim();
                if (t.StartsWith("OK=")) ok++;
                else if (t.StartsWith("FAIL=")) { fail++; failedNames.Add(t.Substring(5)); }
            }
            MessageBox.Show("Removed: " + ok + "\nFailed: " + fail +
                (fail > 0 ? "\n\n" + string.Join("\n", failedNames) : ""),
                "Sarah's Toolkit", MessageBoxButton.OK,
                fail > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);

            BuildDebloatList();
            await RefreshDebloatInstalledAsync();
        }

        // ---------- Services ----------

        private void BuildServicesList()
        {
            ServicesPanel.Children.Clear();
            _serviceRows.Clear();
            var muted = (Brush)FindResource("DkMutedBrush");
            foreach (var def in _serviceDefs)
            {
                var cb = new CheckBox
                {
                    Tag = def,
                    Margin = new Thickness(0, 4, 0, 0),
                    FontWeight = FontWeights.SemiBold,
                    IsEnabled = false
                };
                cb.Content = def.DisplayName + "  (" + def.Name + ")";
                ServicesPanel.Children.Add(cb);

                var desc = new TextBlock
                {
                    Text = def.Description,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = muted,
                    Margin = new Thickness(20, 0, 0, 0)
                };
                ServicesPanel.Children.Add(desc);
                _serviceRows.Add(Tuple.Create(cb, desc));
                if (!string.IsNullOrWhiteSpace(def.Impact))
                {
                    ServicesPanel.Children.Add(new TextBlock
                    {
                        Text = "If disabled: " + def.Impact,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = muted,
                        FontStyle = FontStyles.Italic,
                        Margin = new Thickness(20, 0, 0, 4)
                    });
                }
                else
                {
                    ServicesPanel.Children.Add(new TextBlock { Margin = new Thickness(0, 0, 0, 2) });
                }
            }
        }

        private async void RefreshServices_Click(object sender, RoutedEventArgs e)
        {
            await RefreshServiceStatesAsync();
        }

        private async Task RefreshServiceStatesAsync()
        {
            SetStatus("Reading service states...");
            try
            {
                await _services.RefreshStatesAsync(_serviceDefs);
            }
            catch (Exception ex)
            {
                SetStatus("Service check failed: " + ex.Message);
                return;
            }
            var muted = (Brush)FindResource("DkMutedBrush");
            var normal = (Brush)FindResource("DkTextBrush");
            foreach (var row in _serviceRows)
            {
                var cb = row.Item1;
                var desc = row.Item2;
                var def = (ServiceDefinition)cb.Tag;
                cb.IsEnabled = def.Status != "Missing";
                cb.IsChecked = false;
                desc.Text = def.Description + " | Status: " + def.Status +
                            ", Startup: " + def.StartType +
                            (def.Status == "Missing" ? " (not present on this PC)" : "");
                cb.Foreground = def.StartType == "Disabled" ? muted : normal;
            }
            SetStatus(_serviceDefs.Count + " services checked.");
        }

        private List<ServiceDefinition> GetCheckedServices()
        {
            var list = new List<ServiceDefinition>();
            foreach (var child in ServicesPanel.Children)
            {
                var cb = child as CheckBox;
                if (cb != null && cb.IsChecked == true)
                    list.Add((ServiceDefinition)cb.Tag);
            }
            return list;
        }

        private async void DisableServices_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetCheckedServices();
            if (selected.Count == 0)
            {
                MessageBox.Show("Tick at least one service first.",
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var confirm = MessageBox.Show(
                "Disable " + selected.Count + (selected.Count == 1 ? " service? It will be set to Disabled and stopped.\n\n" : " services? They will be set to Disabled and stopped.\n\n") +
                string.Join("\n", selected.Select(s => "• " + s.DisplayName)) +
                "\n\nRestore any of them later with 'Restore selected'.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
            SetStatus("Disabling services...");
            PowerShellResult r;
            try { r = await _services.DisableAsync(selected); }
            catch (Exception ex)
            {
                MessageBox.Show("Failed:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
                SetStatus("Ready.");
                return;
            }
            string line = FirstLineStartingWith(r.Output, "Done=");
            string changed = line.StartsWith("Done=") ? line.Substring(5) : "?";
            SetStatus("Service optimization done (" + changed + " changed). Reboot recommended.");
            await RefreshServiceStatesAsync();
        }

        private async void RestoreServices_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetCheckedServices();
            if (selected.Count == 0)
            {
                MessageBox.Show("Tick at least one service first.",
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            SetStatus("Restoring services...");
            PowerShellResult r;
            try { r = await _services.RestoreAsync(selected); }
            catch (Exception ex)
            {
                MessageBox.Show("Failed:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
                SetStatus("Ready.");
                return;
            }
            string line = FirstLineStartingWith(r.Output, "Done=");
            string changed = line.StartsWith("Done=") ? line.Substring(5) : "?";
            SetStatus("Services restored (" + changed + " changed). Reboot recommended.");
            await RefreshServiceStatesAsync();
        }

        // ---------- Tools ----------

        private async void Dns_Click(object sender, RoutedEventArgs e)
        {
            var btn = (Button)sender;
            string[] ips = ((string)btn.Tag).Split(',');
            SetStatus("Setting DNS to " + btn.Content + "...");
            try
            {
                var r = await _tools.SetDnsAsync(ips);
                SetStatus(r.Output.Contains("DNS updated") ? "DNS set to " + btn.Content + ". Cache flushed." : "DNS change attempted - check output.");
            }
            catch (Exception ex)
            {
                SetStatus("DNS change failed.");
                MessageBox.Show("DNS change failed:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void AutoDns_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                SetStatus("Pinging DNS providers to find the fastest...");
                var r = await _tools.AutoSelectDnsAsync();
                string line = FirstLineStartingWith(r.Output, "DNS auto-selected:");
                if (string.IsNullOrEmpty(line))
                    line = FirstLineStartingWith(r.Output, "DNS auto-select failed");
                SetStatus(!string.IsNullOrEmpty(line) ? line : "DNS auto-select finished.");
            }
            catch (Exception ex)
            {
                SetStatus("DNS auto-select failed: " + ex.Message);
            }
        }

        private async void SpeedTest_Click(object sender, RoutedEventArgs e)
        {
            await RunSpeedTestAsync();
        }

        private async Task RunSpeedTestAsync()
        {
            SpeedTestButton.IsEnabled = false;
            SpeedDetails.Text = "Getting Speedtest ready…";
            GaugeValue.Text = "— Mbps";
            SetGaugeTarget(0);
            try
            {
                // Phase 1: make sure the Ookla CLI is on disk. It stays
                // cached in %TEMP% between runs now, so this is instant
                // after the first test and only downloads when missing.
                string ensureError = null;
                var ensure = await _tools.EnsureSpeedTestCliAsync();
                foreach (var line in (ensure.Output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("ERROR|")) ensureError = line.Substring(6);
                }
                if (ensureError != null)
                {
                    SpeedDetails.Text = "Speed test failed: " + ensureError + ". Check your connection or try speedtest.net in your browser.";
                    SpeedUrl.Text = "";
                }
                else
                {
                    // Phase 2: run the test. The status now says what is
                    // actually happening instead of sitting on
                    // "Downloading…" for the whole test.
                    SpeedDetails.Text = "Finding best server and running test (about 30 seconds)…";
                    var r = await _tools.SpeedTestCliAsync();
                    string wifi = null, result = null, url = null, error = null;
                    foreach (var line in (r.Output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("WIFI|")) wifi = line.Substring(5);
                        else if (line.StartsWith("RESULT|")) result = line.Substring(7);
                        else if (line.StartsWith("URL|")) url = line.Substring(4);
                        else if (line.StartsWith("ERROR|")) error = line.Substring(6);
                    }
                    if (result != null)
                    {
                        var parts = result.Split('|');
                        if (parts.Length < 4)
                        {
                            // Malformed RESULT| line: report a partial failure
                            // instead of throwing on parts[1..3] and reporting
                            // the whole test as failed.
                            SpeedDetails.Text = "Speed test returned an incomplete result: " + result;
                            SpeedUrl.Text = "";
                        }
                        else
                        {
                            double down = 0;
                            double.TryParse(parts[1], out down);
                            SetGaugeTarget(down);
                            GaugeValue.Text = parts[1] + " Mbps";
                            SpeedDetails.Text =
                                "ISP: " + parts[3] + "\n" +
                                "Ping: " + parts[0] + " ms\n" +
                                "Download: " + parts[1] + " Mbps\n" +
                                "Upload: " + parts[2] + " Mbps\n" +
                                (wifi ?? "").TrimEnd('\n');
                            SpeedUrl.Text = url != null ? "Full results: " + url : "";
                        }
                    }
                    else
                    {
                        SpeedDetails.Text = "Speed test failed" + (error != null ? ": " + error + "." : ".") +
                            " Check your connection or try speedtest.net in your browser.";
                        SpeedUrl.Text = "";
                    }
                }
            }
            catch (Exception ex)
            {
                SpeedDetails.Text = "Speed test failed: " + ex.Message;
                SpeedUrl.Text = "";
            }
            SpeedTestButton.IsEnabled = true;
        }

        // ---------- Speed-test gauge ----------

        private void SetGaugeTarget(double mbps)
        {
            _gaugeTarget = Math.Max(0, mbps);
            if (_gaugeTimer == null)
            {
                _gaugeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
                _gaugeTimer.Tick += (s, e) =>
                {
                    _gaugeCurrent += (_gaugeTarget - _gaugeCurrent) * 0.18;
                    if (Math.Abs(_gaugeTarget - _gaugeCurrent) < 0.5)
                    {
                        _gaugeCurrent = _gaugeTarget;
                        _gaugeTimer.Stop();
                    }
                    DrawGauge(_gaugeCurrent);
                };
            }
            _gaugeTimer.Start();
        }

        private static Point GaugePoint(double cx, double cy, double r, double deg)
        {
            double rad = deg * Math.PI / 180;
            return new Point(cx + r * Math.Cos(rad), cy - r * Math.Sin(rad));
        }

        private static PathGeometry GaugeArc(double cx, double cy, double r, double startDeg, double endDeg)
        {
            var seg = new ArcSegment(
                GaugePoint(cx, cy, r, endDeg),
                new Size(r, r), 0, false, SweepDirection.Clockwise, true);
            var fig = new PathFigure(GaugePoint(cx, cy, r, startDeg),
                new PathSegmentCollection { seg }, false);
            return new PathGeometry(new PathFigureCollection { fig });
        }

        private void DrawGauge(double value)
        {
            GaugeCanvas.Children.Clear();
            double cx = 160, cy = 170, r = 128;
            var track = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x38));
            var accent = (Brush)FindResource("DkAccentHoverBrush");
            var muted = (Brush)FindResource("DkMutedBrush");

            var bg = new System.Windows.Shapes.Path
            {
                Stroke = track,
                StrokeThickness = 14,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Data = GaugeArc(cx, cy, r, 180, 0)
            };
            GaugeCanvas.Children.Add(bg);

            if (value > 0.5)
            {
                double endDeg = 180 - 180 * Math.Min(value, GaugeMaxMbps) / GaugeMaxMbps;
                var fg = new System.Windows.Shapes.Path
                {
                    Stroke = accent,
                    StrokeThickness = 14,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Data = GaugeArc(cx, cy, r, 180, endDeg)
                };
                GaugeCanvas.Children.Add(fg);
            }

            // Ticks every 100 Mbps, labels every 250.
            for (int v = 0; v <= 1000; v += 100)
            {
                double deg = 180 - 180.0 * v / 1000;
                Point p1 = GaugePoint(cx, cy, r - 14, deg);
                Point p2 = GaugePoint(cx, cy, r - 22, deg);
                GaugeCanvas.Children.Add(new Line
                {
                    X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                    Stroke = muted, StrokeThickness = v % 250 == 0 ? 2.5 : 1.2
                });
                if (v % 250 == 0)
                {
                    Point lp = GaugePoint(cx, cy, r - 36, deg);
                    var label = new TextBlock
                    {
                        Text = v.ToString(),
                        FontSize = 10,
                        Foreground = muted
                    };
                    Canvas.SetLeft(label, lp.X - 12);
                    Canvas.SetTop(label, lp.Y - 8);
                    GaugeCanvas.Children.Add(label);
                }
            }

            // Needle (accent colored - only text may be white).
            double needleDeg = 180 - 180 * Math.Min(value, GaugeMaxMbps) / GaugeMaxMbps;
            Point tip = GaugePoint(cx, cy, r - 28, needleDeg);
            GaugeCanvas.Children.Add(new Line
            {
                X1 = cx, Y1 = cy, X2 = tip.X, Y2 = tip.Y,
                Stroke = accent, StrokeThickness = 3,
                StrokeStartLineCap = PenLineCap.Round
            });
            GaugeCanvas.Children.Add(new Ellipse
            {
                Width = 14, Height = 14,
                Fill = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x26)),
                Stroke = accent, StrokeThickness = 2
            });
            var hub = (Ellipse)GaugeCanvas.Children[GaugeCanvas.Children.Count - 1];
            Canvas.SetLeft(hub, cx - 7);
            Canvas.SetTop(hub, cy - 7);
        }

        private async void ReTrim_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Run SSD ReTrim on drive C:? This re-optimizes SSD/NVMe storage cells and can take a few minutes.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            SetStatus("Running SSD ReTrim (can take a few minutes)...");
            await _tools.ReTrimAsync();
            SetStatus("ReTrim complete.");
            MessageBox.Show("SSD ReTrim complete.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private async void NetworkRescue_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Run network rescue? This flushes DNS, resets Winsock and TCP/IP, and renews the DHCP lease. Your connection will drop briefly.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            try
            {
                SetStatus("Running network rescue...");
                var r = await _tools.NetworkRescueAsync();
                SetStatus(r.Output.Contains("done") ? "Network rescue done. Reboot recommended." : "Network rescue attempted - check Tools output.");
                ToolsLog("=== Network rescue ===");
                ToolsLog((r.Output ?? "").Trim());
            }
            catch (Exception ex)
            {
                SetStatus("Network rescue failed: " + ex.Message);
                ToolsLog("Network rescue FAILED: " + ex.Message);
            }
        }

        // ---------- Diagnostics (Tools tab) ----------

        private void ToolsLog(string text)
        {
            ToolsOutput.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " +
                CensorUserName(text) + "\r\n");
            ToolsOutput.ScrollToEnd();
        }

        private async Task RunToolAsync(string title, Func<Task<PowerShellResult>> run)
        {
            SetStatus(title + "...");
            ToolsLog("=== " + title + " ===");
            try
            {
                var r = await run();
                string output = (r.Output ?? "").Trim();
                ToolsLog(string.IsNullOrEmpty(output) ? "(no output)" : output);
                if (!string.IsNullOrEmpty(r.Error))
                    ToolsLog("Errors: " + r.Error.Trim());
            }
            catch (Exception ex)
            {
                ToolsLog("FAILED: " + ex.Message);
            }
            SetStatus(title + " finished.");
        }

        private async void SpecsCheck_Click(object sender, RoutedEventArgs e)
        {
            await RunToolAsync("Specs check", () => _diag.SpecsCheckAsync());
        }

        private async void DriverVersions_Click(object sender, RoutedEventArgs e)
        {
            await RunToolAsync("Driver versions", () => _diag.DriverCheckAsync());
        }

        private void RefreshMemoryLabel()
        {
            try
            {
                ulong avail = MemoryService.GetAvailableBytes();
                MemoryAvailLabel.Text = "Available: " + MemoryService.FormatGb(avail);
            }
            catch
            {
                MemoryAvailLabel.Text = "Available: —";
            }
        }

        private void ApplyRecommended_Click(object sender, RoutedEventArgs e)
        {
            var recs = _tweakDefs.Where(t => t.Recommended).ToList();
            int applied = 0, already = 0, skipped = 0, failed = 0;
            bool needsReboot = false;
            var errors = new List<string>();
            foreach (var tw in recs)
            {
                TweakState state;
                try { state = _tweaks.GetState(tw); }
                catch { state = TweakState.Unknown; }
                if (state == TweakState.Applied) { already++; continue; }
                if (state == TweakState.Unknown) { skipped++; continue; }
                try
                {
                    _tweaks.Apply(tw);
                    applied++;
                    if (tw.RequiresReboot) needsReboot = true;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add(tw.Name + ": " + ex.Message);
                }
            }
            // Re-sync the Optimize toggles.
            BuildTweakTab(OptimizePanel, new[] { "Privacy", "Gaming", "Performance", "Network", "Power", "AI", "GPU" });
            string msg = "Recommended tweaks: " + applied + " applied";
            if (already > 0) msg += ", " + already + " already on";
            if (skipped > 0) msg += ", " + skipped + " unreadable";
            if (failed > 0) msg += ", " + failed + " failed";
            msg += "." + (needsReboot ? " Restart Windows for full effect." : "");
            SetStatus(msg);
            if (failed > 0)
                MessageBox.Show("Some tweaks failed:\n" + string.Join("\n", errors),
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private async void RefreshDefenderPanel()
        {
            try
            {
            DefenderStatusLabel.Text = "Scanning for installed apps…";
            var apps = await Task.Run(() => DefenderExclusionService.DetectKnownApps());
            string err = "";
            var exclusions = await Task.Run(() => DefenderExclusionService.GetExclusions(out err));
            var excluded = new HashSet<string>(exclusions.Select(DefenderExclusionService.Normalize));

            DefenderAppsPanel.Children.Clear();
            var visible = apps.Where(a => !excluded.Contains(DefenderExclusionService.Normalize(a.Path))).ToList();
            if (visible.Count == 0)
            {
                DefenderAppsPanel.Children.Add(new TextBlock
                {
                    Text = apps.Count == 0
                        ? "No known apps detected on this PC."
                        : "All detected apps are already excluded.",
                    Foreground = (Brush)FindResource("DkMutedBrush")
                });
            }
            foreach (var app in visible)
            {
                var cb = new CheckBox
                {
                    Tag = app.Path,
                    Margin = new Thickness(0, 2, 0, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsChecked = true
                };
                var label = new StackPanel { Orientation = Orientation.Horizontal };
                label.Children.Add(new TextBlock { Text = app.Name, FontWeight = FontWeights.SemiBold });
                label.Children.Add(new TextBlock
                {
                    Text = "  " + CensorUserName(app.Path),
                    Foreground = (Brush)FindResource("DkMutedBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                cb.Content = label;
                DefenderAppsPanel.Children.Add(cb);
            }

            DefenderExclusionsList.Items.Clear();
            foreach (string p in exclusions)
                DefenderExclusionsList.Items.Add(CensorUserName(p));
            DefenderStatusLabel.Text = visible.Count == 0
                ? (apps.Count == 0
                    ? "No known apps found. You can still add folders manually below."
                    : "Everything detected is already excluded. You can still add folders manually below.")
                : "Found " + visible.Count + (visible.Count == 1 ? " known app. Uncheck it if you don't want it excluded." : " known apps. Uncheck any you don't want excluded.");
            if (!string.IsNullOrEmpty(err))
                DefenderStatusLabel.Text = "Could not read current exclusions: " + err;
            }
            catch (Exception ex)
            {
                // Runs on every switch to the Security page; a failure here
                // (e.g. PowerShell failing to start) must not kill the app.
                DefenderStatusLabel.Text = "Could not load Defender exclusions: " + ex.Message;
            }
        }

        private void DefenderRefresh_Click(object sender, RoutedEventArgs e)
        {
            RefreshDefenderPanel();
        }

        private async void DefenderExcludeSelected_Click(object sender, RoutedEventArgs e)
        {
            var btn = (Button)sender;
            btn.IsEnabled = false;
            try
            {
                var paths = DefenderAppsPanel.Children.OfType<CheckBox>()
                    .Where(cb => cb.IsEnabled && cb.IsChecked == true)
                    .Select(cb => (string)cb.Tag).ToList();
                if (paths.Count == 0)
                {
                    DefenderStatusLabel.Text = "Nothing selected.";
                    return;
                }
                DefenderStatusLabel.Text = "Adding " + paths.Count + (paths.Count == 1 ? " exclusion…" : " exclusions…");
                string err = "";
                bool ok = await Task.Run(() => DefenderExclusionService.TryAddExclusions(paths, out err));
                if (ok)
                {
                    DefenderStatusLabel.Text = "Excluded " + paths.Count + (paths.Count == 1 ? " folder. Defender will skip it in real-time scans." : " folders. Defender will skip them in real-time scans.");
                    ToolsLog("Defender exclusions added: " + string.Join(", ", paths.Select(CensorUserName)));
                }
                else
                {
                    DefenderStatusLabel.Text = "Failed: " + err;
                    ToolsLog("Defender exclusion FAILED: " + err);
                }
                RefreshDefenderPanel();
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private async void DefenderRemoveSelected_Click(object sender, RoutedEventArgs e)
        {
            string shown = DefenderExclusionsList.SelectedItem as string;
            if (string.IsNullOrEmpty(shown))
            {
                DefenderStatusLabel.Text = "Select an exclusion to remove.";
                return;
            }
            try
            {
            // The list shows censored paths; re-read the real ones and match by censored form.
            string err = "";
            var real = await Task.Run(() => DefenderExclusionService.GetExclusions(out err));
            string target = real.FirstOrDefault(p => CensorUserName(p) == shown);
            if (target == null)
            {
                DefenderStatusLabel.Text = "Could not match the selected exclusion.";
                return;
            }
            bool ok = await Task.Run(() => DefenderExclusionService.TryRemoveExclusion(target, out err));
            DefenderStatusLabel.Text = ok ? "Removed exclusion." : "Failed: " + err;
            ToolsLog((ok ? "Defender exclusion removed: " : "Defender exclusion removal FAILED: ") + CensorUserName(target));
            RefreshDefenderPanel();
            }
            catch (Exception ex)
            {
                DefenderStatusLabel.Text = "Failed: " + ex.Message;
            }
        }

        private async void DefenderAddCustom_Click(object sender, RoutedEventArgs e)
        {
            string path = DefenderCustomPath.Text.Trim().Trim('"');
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                DefenderStatusLabel.Text = "Enter an existing folder path first.";
                return;
            }
            try
            {
                string err = "";
                bool ok = await Task.Run(() => DefenderExclusionService.TryAddExclusions(new[] { path }, out err));
                DefenderStatusLabel.Text = ok ? "Excluded." : "Failed: " + err;
                ToolsLog((ok ? "Defender exclusion added: " : "Defender exclusion FAILED: ") + CensorUserName(path));
                if (ok) DefenderCustomPath.Text = "";
                RefreshDefenderPanel();
            }
            catch (Exception ex)
            {
                DefenderStatusLabel.Text = "Failed: " + ex.Message;
            }
        }

        private async void PurgeMemory_Click(object sender, RoutedEventArgs e)
        {
            var btn = (Button)sender;
            btn.IsEnabled = false;
            try
            {
                ulong before = MemoryService.GetAvailableBytes();
                MemoryAvailLabel.Text = "Available: " + MemoryService.FormatGb(before) + ". Purging…";
                SetStatus("Purging standby cache...");
                string err = "";
                bool ok = await Task.Run(() => MemoryService.TryPurgeStandbyList(out err));
                ulong after = MemoryService.GetAvailableBytes();
                MemoryAvailLabel.Text = "Available: " + MemoryService.FormatGb(after);
                if (ok)
                {
                    double freedGb = Math.Max(0, (after - before) / 1073741824.0);
                    string msg = "Purged the standby cache. Freed " + freedGb.ToString("0.0") + " GB (" +
                        MemoryService.FormatGb(before) + " → " + MemoryService.FormatGb(after) + " available).";
                    MemoryResultLabel.Text = msg;
                    ToolsLog("Memory purge: " + msg);
                    SetStatus("Memory purge finished.");
                }
                else
                {
                    MemoryResultLabel.Text = "Purge failed: " + err;
                    ToolsLog("Memory purge FAILED: " + err);
                    SetStatus("Memory purge failed.");
                }
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private async void FreeMemoryDeep_Click(object sender, RoutedEventArgs e)
        {
            var btn = (Button)sender;
            btn.IsEnabled = false;
            try
            {
                ulong before = MemoryService.GetAvailableBytes();
                MemoryAvailLabel.Text = "Available: " + MemoryService.FormatGb(before) + ". Freeing memory…";
                SetStatus("Freeing memory (deep)...");
                string err = "";
                int trimmed = 0;
                bool ok = await Task.Run(() => MemoryService.TryFreeMemoryDeep(out err, out trimmed));
                ulong after = MemoryService.GetAvailableBytes();
                MemoryAvailLabel.Text = "Available: " + MemoryService.FormatGb(after);
                if (ok)
                {
                    double freedGb = Math.Max(0, (after - before) / 1073741824.0);
                    string msg = "Freed " + freedGb.ToString("0.0") + " GB (" +
                        MemoryService.FormatGb(before) + " → " + MemoryService.FormatGb(after) +
                        " available, " + trimmed + " apps trimmed).";
                    MemoryResultLabel.Text = msg;
                    ToolsLog("Deep memory clean: " + msg);
                    SetStatus("Memory freed.");
                }
                else
                {
                    MemoryResultLabel.Text = "Free up memory failed: " + err;
                    ToolsLog("Deep memory clean FAILED: " + err);
                    SetStatus("Memory clean failed.");
                }
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private async void SpaceAnalyzer_Click(object sender, RoutedEventArgs e)
        {
            await RunToolAsync("Space analyzer", () => _diag.SpaceAnalyzerAsync());
        }

        private async void DriveHealth_Click(object sender, RoutedEventArgs e)
        {
            await RunToolAsync("Drive health", () => _diag.DriveHealthAsync());
        }

        private async void SfcScan_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Run sfc /scannow? This scans and repairs Windows system files and usually takes 10-20 minutes.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("SFC scan", () => _diag.SfcScanAsync());
        }

        /// <summary>
        /// True when a startup entry is already disabled via Task Manager / Settings
        /// (flagged in the StartupApproved keys, so Win32_StartupCommand still lists it).
        /// These are hidden from the startup manager list.
        /// </summary>
        private static bool IsStartupEntryDisabled(string name, string location)
        {
            try
            {
                // Scheduled tasks and UWP tasks are pre-filtered by the scan
                // (disabled ones are never emitted), so they always count
                // as enabled here.
                if (location.StartsWith("SCHED:", StringComparison.OrdinalIgnoreCase) ||
                    location.StartsWith("UWP:", StringComparison.OrdinalIgnoreCase))
                    return false;
                bool isRegistry = location.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase) ||
                                  location.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase);
                if (!isRegistry)
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", false))
                    {
                        if (key == null) return false;
                        var v = key.GetValue(name) as byte[] ?? key.GetValue(name + ".lnk") as byte[];
                        return v != null && v.Length > 0 && v[0] == 0x03;
                    }
                }
                RegistryKey hive = location.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase)
                    ? Registry.LocalMachine : Registry.CurrentUser;
                string[] subs =
                {
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32"
                };
                foreach (var sub in subs)
                {
                    using (var key = hive.OpenSubKey(sub, false))
                    {
                        if (key == null) continue;
                        var v = key.GetValue(name) as byte[];
                        if (v != null && v.Length > 0 && v[0] == 0x03) return true;
                    }
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>
        /// WMI reports per-user registry startup locations as HKU\&lt;sid&gt;\...
        /// Map the current user's SID back to HKCU so the disabled-check and the
        /// disable flow treat it like any other per-user entry.
        /// </summary>
        private static string NormalizeStartupLocation(string location)
        {
            try
            {
                var sid = System.Security.Principal.WindowsIdentity.GetCurrent()?.User?.Value;
                if (!string.IsNullOrEmpty(sid) &&
                    location.StartsWith("HKU\\" + sid, StringComparison.OrdinalIgnoreCase))
                    return "HKCU" + location.Substring(4 + sid.Length);
            }
            catch { }
            return location;
        }

        private async void StartupManager_Click(object sender, RoutedEventArgs e)
        {
            await RefreshStartupListAsync();
        }

        private async Task RefreshStartupListAsync()
        {
            SetStatus("Reading startup entries...");
            ToolsLog("=== Startup manager ===");
            try
            {
                var r = await _diag.ListStartupAsync();
                _startupEntries.Clear();
                ToolsLog("Idx | Name | Command");
                // Same app registered in several places (HKCU Run, HKLM Run,
                // Startup folder...) shows once; all locations are remembered
                // so disabling hits every one of them.
                var seen = new Dictionary<string, StartupEntry>(StringComparer.OrdinalIgnoreCase);
                int visible = 0, hidden = 0, merged = 0;
                foreach (var line in (r.Output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split('|');
                    if (parts.Length < 4) continue;
                    string name = parts[1].Trim(), command = parts[2].Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    string location = NormalizeStartupLocation(parts[3].Trim());
                    if (IsStartupEntryDisabled(name, location)) { hidden++; continue; }
                    string key = name + "\n" + command;
                    if (seen.TryGetValue(key, out var existing))
                    {
                        if (!existing.Locations.Contains(location))
                            existing.Locations.Add(location);
                        merged++;
                        continue;
                    }
                    var entry = new StartupEntry
                    {
                        Index = visible,
                        Name = name,
                        Command = command,
                        Location = location
                    };
                    entry.Locations.Add(location);
                    seen[key] = entry;
                    _startupEntries.Add(entry);
                    string cmd = command;
                    if (cmd.Length > 80) cmd = cmd.Substring(0, 80) + "...";
                    ToolsLog(visible + " | " + name + " | " + cmd);
                    visible++;
                }
                if (hidden > 0)
                    ToolsLog("(" + hidden + " already-disabled " + (hidden == 1 ? "entry" : "entries") + " hidden)");
                if (merged > 0)
                    ToolsLog("(" + merged + " duplicate " + (merged == 1 ? "row" : "rows") + " merged)");
                if (_startupEntries.Count == 0)
                    ToolsLog("(no startup entries found)");
                else
                    ToolsLog("Type indices to disable (e.g. 0,2,3) in the box above and press Disable. A backup is kept under HKCU\\SOFTWARE\\SarahsToolkit\\DisabledStartup.");
            }
            catch (Exception ex)
            {
                ToolsLog("FAILED: " + ex.Message);
            }
            SetStatus("Startup list ready.");
        }

        private async void DisableStartup_Click(object sender, RoutedEventArgs e)
        {
            if (_startupEntries.Count == 0)
            {
                MessageBox.Show("Press 'Startup manager' first to list the entries.",
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var selected = new List<StartupEntry>();
            foreach (var token in StartupIndicesBox.Text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int idx;
                if (!int.TryParse(token.Trim(), out idx)) continue;
                var entry = _startupEntries.Find(x => x.Index == idx);
                if (entry != null && !selected.Contains(entry)) selected.Add(entry);
            }
            if (selected.Count == 0)
            {
                MessageBox.Show("No valid indices. Example: 0,2,3",
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var confirm = MessageBox.Show(
                "Disable " + selected.Count + " startup entr" + (selected.Count == 1 ? "y" : "ies") + "? A backup is kept in the registry.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Disable startup entries", () => _diag.DisableStartupAsync(selected));
            await RefreshStartupListAsync();
        }

        private async void RestoreStartup_Click(object sender, RoutedEventArgs e)
        {
            await RunToolAsync("Restore startup entries", () => _diag.RestoreStartupAsync());
            await RefreshStartupListAsync();
        }

        private void OpenStartupLocation_Click(object sender, RoutedEventArgs e)
        {
            if (_startupEntries.Count == 0)
            {
                MessageBox.Show("Press 'Startup manager' first to list the entries.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var indices = ParseIndexTokens(StartupIndicesBox.Text);
            if (indices.Count == 0)
            {
                MessageBox.Show("Type one index (e.g. 0) in the box first.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var entry = _startupEntries.Find(x => x.Index == indices[0]);
            if (entry == null)
            {
                MessageBox.Show("No startup entry with index " + indices[0] + ".", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string path = ExtractExecutablePath(entry.Command);
            if (string.IsNullOrEmpty(path))
            {
                MessageBox.Show("Could not work out a file path for '" + entry.Name + "'.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                if (File.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
                else if (Directory.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
                else
                    MessageBox.Show("File not found: " + path, "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open the location: " + ex.Message, "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>
        /// Pulls the executable out of a startup command line. Handles quoted
        /// paths ("C:\App\app.exe" --flag) and bare paths, and skips past
        /// launcher wrappers (cmd /c, powershell -File, rundll32...) to the
        /// first quoted path after them.
        /// </summary>
        private static string ExtractExecutablePath(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return "";
            string c = command.Trim();
            if (c.StartsWith("\""))
            {
                int end = c.IndexOf('"', 1);
                return end > 1 ? c.Substring(1, end - 1) : "";
            }
            int sp = c.IndexOf(' ');
            string first = sp < 0 ? c : c.Substring(0, sp);
            string lower = first.ToLowerInvariant();
            if (lower == "cmd" || lower == "cmd.exe" || lower == "powershell" || lower == "powershell.exe" ||
                lower == "pwsh" || lower == "pwsh.exe" || lower == "rundll32" || lower == "rundll32.exe" ||
                lower == "explorer" || lower == "explorer.exe" || lower == "wscript" || lower == "cscript" || lower == "mshta")
            {
                int q = c.IndexOf('"', sp < 0 ? 0 : sp);
                if (q >= 0)
                {
                    int end = c.IndexOf('"', q + 1);
                    if (end > q + 1) return c.Substring(q + 1, end - q - 1);
                }
                return "";
            }
            return first;
        }

        private static List<int> ParseIndexTokens(string text)
        {
            var result = new List<int>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            foreach (var token in text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(token.Trim(), out int v)) result.Add(v);
            }
            return result;
        }

        // ---------- Scheduled Tasks manager ----------

        private async void ScheduledTasks_Click(object sender, RoutedEventArgs e)
        {
            await RefreshScheduledTasksAsync();
        }

        private async Task RefreshScheduledTasksAsync()
        {
            SetStatus("Reading scheduled tasks...");
            ToolsLog("=== Scheduled tasks ===");
            try
            {
                var r = await _diag.ListScheduledTasksAsync();
                _scheduledTasks.Clear();
                ToolsLog("Idx | Name | State | Path | Last run | Next run");
                int visible = 0;
                foreach (var line in (r.Output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split('|');
                    if (parts.Length < 6) continue;
                    var entry = new ScheduledTaskEntry
                    {
                        Index = visible,
                        Name = parts[1].Trim(),
                        Path = parts[2].Trim(),
                        State = parts[3].Trim(),
                        LastRun = parts[4].Trim(),
                        NextRun = parts[5].Trim()
                    };
                    _scheduledTasks.Add(entry);
                    string p = entry.Path + entry.Name;
                    if (p.Length > 70) p = p.Substring(0, 70) + "...";
                    ToolsLog(visible + " | " + entry.Name + " | " + entry.State + " | " + p +
                        (string.IsNullOrEmpty(entry.LastRun) ? "" : " | last " + entry.LastRun) +
                        (string.IsNullOrEmpty(entry.NextRun) ? "" : " | next " + entry.NextRun));
                    visible++;
                }
                if (_scheduledTasks.Count == 0)
                    ToolsLog("(no scheduled tasks found)");
                else
                    ToolsLog("Type indices (e.g. 0,2,3) in the box to enable, disable, run or delete them. Deleting a task cannot be undone.");
            }
            catch (Exception ex)
            {
                ToolsLog("FAILED: " + ex.Message);
            }
            SetStatus("Scheduled task list ready.");
        }

        private List<ScheduledTaskEntry> ParseSelectedScheduledTasks()
        {
            var result = new List<ScheduledTaskEntry>();
            if (_scheduledTasks.Count == 0)
            {
                MessageBox.Show("Press 'List tasks' first to load the scheduled tasks.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return result;
            }
            var indices = ParseIndexTokens(ScheduledTaskIndicesBox.Text);
            if (indices.Count == 0)
            {
                MessageBox.Show("Type one or more indices (e.g. 0,2,3) in the box first.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return result;
            }
            foreach (int i in indices)
            {
                var entry = _scheduledTasks.Find(x => x.Index == i);
                if (entry != null) result.Add(entry);
            }
            return result;
        }

        private async void EnableScheduledTasks_Click(object sender, RoutedEventArgs e)
        {
            var selected = ParseSelectedScheduledTasks();
            if (selected.Count == 0) return;
            await RunToolAsync("Enable scheduled tasks", () => _diag.SetScheduledTaskStateAsync(selected, true));
            await RefreshScheduledTasksAsync();
        }

        private async void DisableScheduledTasks_Click(object sender, RoutedEventArgs e)
        {
            var selected = ParseSelectedScheduledTasks();
            if (selected.Count == 0) return;
            await RunToolAsync("Disable scheduled tasks", () => _diag.SetScheduledTaskStateAsync(selected, false));
            await RefreshScheduledTasksAsync();
        }

        private async void RunScheduledTask_Click(object sender, RoutedEventArgs e)
        {
            var selected = ParseSelectedScheduledTasks();
            if (selected.Count == 0) return;
            if (selected.Count > 1)
            {
                MessageBox.Show("Run works on one task at a time. Type a single index.", "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await RunToolAsync("Run scheduled task", () => _diag.RunScheduledTaskAsync(selected[0]));
            await RefreshScheduledTasksAsync();
        }

        private async void DeleteScheduledTask_Click(object sender, RoutedEventArgs e)
        {
            var selected = ParseSelectedScheduledTasks();
            if (selected.Count == 0) return;
            string names = string.Join(", ", selected.Select(x => "'" + x.Name + "'"));
            if (MessageBox.Show("Delete " + selected.Count + (selected.Count == 1 ? " scheduled task?\n\n" : " scheduled tasks?\n\n") + names + "\n\nThis cannot be undone.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            foreach (var entry in selected)
                await RunToolAsync("Delete scheduled task", () => _diag.DeleteScheduledTaskAsync(entry));
            await RefreshScheduledTasksAsync();
        }

        private async void ShaderSweep_Click(object sender, RoutedEventArgs e)
        {
            await RunToolAsync("Shader sweep", () => _diag.ShaderSweepAsync());
        }

        private async void UpdateFixer_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Reset Windows Update components? This stops update services and renames the SoftwareDistribution and catroot2 folders.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Update fixer", () => _diag.UpdateFixerAsync());
        }

        private async void Troubleshoot_Click(object sender, RoutedEventArgs e)
        {
            SetStatus("Auto-troubleshoot...");
            ToolsLog("=== Auto-troubleshoot ===");
            DiagnosticsService.TroubleshootReport report;
            try
            {
                report = await _diag.TroubleshootWithReportAsync();
                string output = string.IsNullOrEmpty(report.DisplayOutput)
                    ? "(no output)" : report.DisplayOutput;
                ToolsLog(output);
                if (!string.IsNullOrEmpty(report.Result.Error))
                    ToolsLog("Errors: " + report.Result.Error.Trim());
            }
            catch (Exception ex)
            {
                ToolsLog("FAILED: " + ex.Message);
                SetStatus("Auto-troubleshoot finished.");
                return;
            }
            SetStatus("Auto-troubleshoot finished.");

            // Reporting is opt-in per run: the webhook URL lives in a
            // private gist (never in the repo) and is fetched here. If it
            // can't be reached, the report just isn't offered.
            string webhookUrl = await DiagnosticsService.FetchTroubleshootWebhookUrlAsync();
            if (string.IsNullOrWhiteSpace(webhookUrl))
            {
                ToolsLog("Troubleshoot report: Discord webhook unavailable, skipping.");
                return;
            }
            var confirm = MessageBox.Show(
                "Send this troubleshoot report to Discord?\n\n" +
                "Reporter: " + Environment.MachineName + "\n" +
                "Issues found: " + report.Issues.Count + "\n" +
                "Fixes applied: " + report.Fixes.Count + "\n\n" +
                "Nothing is sent unless you say yes.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
            string build = Environment.OSVersion.Version.Build.ToString();
            bool posted = await DiagnosticsService.PostTroubleshootReportAsync(
                webhookUrl, report, version, build);
            ToolsLog(posted
                ? "Troubleshoot report posted to Discord."
                : "Troubleshoot report could not be posted.");
        }

        private async void PackageUpdater_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Update all packages? This runs winget upgrades (10 minute limit) and then Microsoft Store updates.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Package updater (winget)", () => _diag.PackageUpdaterAsync());
            await RunToolAsync("Package updater (Store)", () => _diag.StoreUpdaterAsync());
        }

        private async void SystemMaintenance_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Run system maintenance? This clears event logs and runs DISM component cleanup (takes a while).",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("System maintenance", () => _diag.SystemMaintenanceAsync());
        }

        // ---------- Extra cleanup (Tools, not Cleanup) ----------

        private async void EmptyRecycleBin_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Empty the Recycle Bin? This cannot be undone.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Empty Recycle Bin", () => _diag.EmptyRecycleBinAsync());
        }

        private async void ClearCrashDumps_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Clear crash dumps? This permanently deletes Windows minidumps, error reports and local crash dumps.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Clear crash dumps", () => _diag.ClearCrashDumpsAsync());
        }

        private async void ClearGameLogs_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Clear game/app logs? This permanently deletes only log files (*.log, *.dmp, *.txt) in game and app log folders. Your game profiles, settings and saves are not touched.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Clear game logs", () => _diag.ClearGameLogsAsync());
        }

        private async void RemoveWindowsOld_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Remove Windows.old? This permanently deletes the previous Windows installation and kills the 10-day rollback option.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Remove Windows.old", () => _diag.RemoveWindowsOldAsync());
        }

        private async void RemoveDriverLeftovers_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Remove driver installer leftovers (C:\\AMD, C:\\NVIDIA, C:\\Intel)? These are installer extracts, not live drivers.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Remove driver leftovers", () => _diag.RemoveDriverLeftoversAsync());
        }

        private async void DeleteRestorePoints_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Delete ALL system restore points? You will lose the ability to roll back to an earlier state.",
                "Sarah's Toolkit", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
            await RunToolAsync("Delete restore points", () => _diag.DeleteRestorePointsAsync());
        }

        private async void ResetStoreCache_Click(object sender, RoutedEventArgs e)
        {
            await RunToolAsync("Reset Store cache", () => _diag.ResetStoreCacheAsync());
        }

        private async void CrashHistory_Click(object sender, RoutedEventArgs e)
        {
            await RunToolAsync("Crash history", () => _diag.CrashHistoryAsync());
        }

        private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            SetStatus("Checking for updates...");
            UpdateLabel.Text = "Checking...";
            UpdateDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFA726"));
            UpdateInfo info = await _updates.CheckForUpdatesAsync();
            if (info.Available)
            {
                UpdateLabel.Text = "Update available: v" + info.Version;
                UpdateDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8B5CF6"));
                await PromptAndInstallUpdateAsync(info);
            }
            else
            {
                UpdateLabel.Text = info.Message;
                UpdateDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4CAF50"));
            }
            SetStatus("Ready.");
        }

        private async Task CheckForUpdatesOnLaunchAsync()
        {
            try
            {
                UpdateInfo info = await _updates.CheckForUpdatesAsync();
                if (info.Available)
                {
                    UpdateLabel.Text = "Update available: v" + info.Version;
                    UpdateDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8B5CF6"));
                    await PromptAndInstallUpdateAsync(info);
                }
            }
            catch
            {
                // Never break launch because the update check had a bad day.
            }
        }

        private async Task PromptAndInstallUpdateAsync(UpdateInfo info)
        {
            string msg = "Version " + info.Version + " is available" +
                (string.IsNullOrWhiteSpace(info.LocalVersion) ? "" : " (you're on v" + info.LocalVersion + ")") + "." +
                (string.IsNullOrWhiteSpace(info.Notes) ? "" : "\n\n" + info.Notes) +
                "\n\nDownload and install it now?";
            var go = MessageBox.Show(msg, "Sarah's Toolkit - Update available",
                MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (go != MessageBoxResult.Yes)
                return;

            SetStatus("Downloading update...");
            try
            {
                string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SarahsToolkitSetup_update.exe");
                using (var client = new HttpClient())
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("SarahsToolkit");
                    client.Timeout = TimeSpan.FromMinutes(10);
                    // Cache-buster: the installer URL sits behind a CDN that can
                    // otherwise keep serving the previous version's bytes.
                    string dlUrl = info.Url +
                        (info.Url.Contains("?") ? "&" : "?") +
                        "t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    // The installer comes from the GitHub release; the manifest's encoding field says how it is stored ("raw" = plain bytes, "base64" = base64 text).
                    byte[] bytes;
                    if (string.Equals(info.Encoding, "base64", StringComparison.OrdinalIgnoreCase))
                        bytes = Convert.FromBase64String(await client.GetStringAsync(dlUrl));
                    else
                        bytes = await client.GetByteArrayAsync(dlUrl);
                    // Integrity check, when the manifest publishes one: a
                    // compromised or wrong manifest/CDN response must never
                    // be executed. No hash in the manifest means no check
                    // (older manifests predate the field).
                    if (!string.IsNullOrWhiteSpace(info.Sha256))
                    {
                        string actual;
                        using (var sha = System.Security.Cryptography.SHA256.Create())
                            actual = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
                        if (!string.Equals(actual, info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                            MessageBox.Show("The downloaded update failed its integrity check (SHA-256 mismatch) and was not installed. Please try again later.",
                                "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
                            SetStatus("Ready.");
                            return;
                        }
                    }
                    File.WriteAllBytes(tmp, bytes);
                }
                SetStatus("Launching installer...");
                try
                {
                    Process.Start(new ProcessStartInfo(tmp) { UseShellExecute = true });
                }
                catch (Exception launchEx)
                {
                    // The download worked and the file is still on disk,
                    // so say so — a retry doesn't need to re-download
                    // (finding 10).
                    MessageBox.Show("The update downloaded, but the installer couldn't be launched:\n" + launchEx.Message,
                        "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
                    SetStatus("Ready.");
                    return;
                }
                _allowClose = true; // don't get parked in the tray; really exit
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not download the update:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
                SetStatus("Ready.");
            }
        }

        // ---------- Performance tracker ----------

        private async void PerfTimer_Tick(object sender, EventArgs e)
        {
            if (_perfSampling) return;
            if (PerfTrackEnabled == null || PerfTrackEnabled.IsChecked != true) return;
            _perfSampling = true;
            try
            {
                PerfSample s = await _perf.SampleAsync();
                if (string.IsNullOrEmpty(s.Game))
                {
                    PerfStatus.Text = "Watching for games… (Fortnite, Roblox, Minecraft, VRChat, DCS, GTA V)";
                    return;
                }
                try { _perf.AppendLog(s); } catch { }
                string tempPart = "";
                if (s.TempC >= 0)
                {
                    tempPart = " • " + _perf.FormatTemp(s.TempC);
                    int idle = _settings.Settings.IdleTempC;
                    if (idle >= 0)
                    {
                        int delta = s.TempC - idle;
                        tempPart += " (+" + delta + "° over your " +
                                    _perf.FormatTemp(idle) + " idle baseline)";
                    }
                }
                PerfStatus.Text = "Logging: " + s.Game + ". CPU " + s.CpuPct.ToString("0") +
                    "% • RAM " + s.RamUsedGb.ToString("0.0") + "/" + s.RamTotalGb.ToString("0.0") + " GB" +
                    tempPart;
            }
            catch { }
            finally { _perfSampling = false; }
        }

        private void PerfTrackEnabled_Changed(object sender, RoutedEventArgs e)
        {
            if (PerfTrackEnabled == null || PerfStatus == null) return;
            if (!_applyingSettings)
            {
                _settings.Settings.LogPerformance = PerfTrackEnabled.IsChecked == true;
                _settings.Save();
            }
            if (PerfTrackEnabled.IsChecked == true)
            {
                if (_perfTimer != null) _perfTimer.Start();
                PerfStatus.Text = "Watching for games… (Fortnite, Roblox, Minecraft, VRChat, DCS, GTA V)";
            }
            else
            {
                if (_perfTimer != null) _perfTimer.Stop();
                PerfStatus.Text = "Tracker paused.";
            }
        }

        private void PerfOpenLog_Click(object sender, RoutedEventArgs e)
        {
            string path = _perf.LogPath;
            try
            {
                if (File.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe",
                        "/select,\"" + path + "\"") { UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo("explorer.exe",
                        System.IO.Path.GetDirectoryName(path)) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open the log location:\n" + ex.Message,
                    "Sarah's Toolkit", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void PerfClearLog_Click(object sender, RoutedEventArgs e)
        {
            _perf.ClearLog();
            PerfStatus.Text = "Log cleared. Watching for games… (Fortnite, Roblox, Minecraft, VRChat, DCS, GTA V)";
            SetStatus("Performance log cleared.");
        }

        private async void PerfBaseline_Click(object sender, RoutedEventArgs e)
        {
            PerfBaselineBtn.IsEnabled = false;
            try
            {
                SetStatus("Sampling idle temperature…");
                var s = await _perf.SampleAsync();
                if (s.TempC >= 0)
                {
                    _settings.Settings.IdleTempC = s.TempC;
                    _settings.Save();
                    UpdatePerfBaselineLabel();
                    SetStatus("Idle temp baseline recorded: " + _perf.FormatTemp(s.TempC) + ".");
                }
                else
                {
                    SetStatus("No temperature sensor found. Baseline not recorded.");
                }
            }
            finally
            {
                PerfBaselineBtn.IsEnabled = true;
            }
        }

        private void UpdatePerfBaselineLabel()
        {
            if (PerfBaselineLabel == null) return;
            int idle = _settings.Settings.IdleTempC;
            PerfBaselineLabel.Text = idle >= 0
                ? "Idle baseline: " + _perf.FormatTemp(idle) + "."
                : "No idle baseline recorded.";
        }

        // ---------- Dev ----------

        private void DevLogLine(string text)
        {
            DevLog.Items.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
            DevLog.ScrollIntoView(DevLog.Items[DevLog.Items.Count - 1]);
        }

        private async void DevRunAll_Click(object sender, RoutedEventArgs e)
        {
            DevLog.Items.Clear();
            DevLogLine("Running all checks...");
            DevValidateData();
            DevPagesCheck();
            await DevUpdateCheckAsync();
            await DevPayloadCheckAsync();
            await DevVitalsCheckAsync();
            await DevHealthCheckAsync();
            await DevEnvCheckAsync();
            DevLogLine("All checks finished.");
        }

        private void DevValidateData_Click(object sender, RoutedEventArgs e)
        {
            DevValidateData();
        }

        private void DevValidateData()
        {
            DevLogLine("--- Data files ---");
            try
            {
                var tweaks = _tweaks.LoadTweaks();
                int bad = tweaks.Count(t => string.IsNullOrWhiteSpace(t.Id) ||
                    string.IsNullOrWhiteSpace(t.Name) ||
                    (t.Apply == null && string.IsNullOrWhiteSpace(t.ApplyScript)));
                int dupes = tweaks.GroupBy(t => t.Id).Count(g => g.Count() > 1);
                int scriptTweaks = tweaks.Count(t => !string.IsNullOrWhiteSpace(t.ApplyScript) ||
                    !string.IsNullOrWhiteSpace(t.CheckScript));
                // Script tweaks (powercfg / fsutil / per-adapter) must be fully
                // reversible and readable: an apply script needs a revert script
                // and a check (script or registry) so the toggle can show state.
                int scriptBad = tweaks.Count(t =>
                    (!string.IsNullOrWhiteSpace(t.ApplyScript) ||
                     !string.IsNullOrWhiteSpace(t.CheckScript)) &&
                    (string.IsNullOrWhiteSpace(t.RevertScript) ||
                     (t.Check == null && string.IsNullOrWhiteSpace(t.CheckScript))));
                DevLogLine(((bad == 0 && dupes == 0 && scriptBad == 0) ? "PASS" : "FAIL") + ": tweaks.json: " +
                    tweaks.Count + " tweaks, " + bad + " invalid, " + dupes + " duplicate ids, " +
                    scriptTweaks + " script tweaks (" + scriptBad + " missing revert/check)");
            }
            catch (Exception ex) { DevLogLine("FAIL: tweaks.json: " + ex.Message); }

            try
            {
                var cats = _cleanup.LoadCategories();
                int bad = cats.Count(c => string.IsNullOrWhiteSpace(c.Id) ||
                    string.IsNullOrWhiteSpace(c.Name) || c.Paths == null);
                DevLogLine(((bad == 0 && cats.Count > 0) ? "PASS" : "FAIL") + ": cleanup.json: " +
                    cats.Count + " categories, " + bad + " invalid");
            }
            catch (Exception ex) { DevLogLine("FAIL: cleanup.json: " + ex.Message); }

            try
            {
                var apps = _debloat.LoadApps();
                int bad = apps.Count(a => string.IsNullOrWhiteSpace(a.Id) ||
                    string.IsNullOrWhiteSpace(a.Name));
                DevLogLine((bad == 0 ? "PASS" : "FAIL") + ": debloat.json: " +
                    apps.Count + " apps, " + bad + " invalid");
            }
            catch (Exception ex) { DevLogLine("FAIL: debloat.json: " + ex.Message); }

            try
            {
                var svcs = _services.LoadDefinitions();
                int bad = svcs.Count(s => string.IsNullOrWhiteSpace(s.Name) ||
                    string.IsNullOrWhiteSpace(s.DisplayName));
                DevLogLine((bad == 0 ? "PASS" : "FAIL") + ": services.json: " +
                    svcs.Count + " services, " + bad + " invalid");
            }
            catch (Exception ex) { DevLogLine("FAIL: services.json: " + ex.Message); }

            try
            {
                var presets = _presets.LoadPresets();
                var tweakIds = new HashSet<string>(_tweakDefs.Select(t => t.Id));
                int bad = presets.Count(p => string.IsNullOrWhiteSpace(p.Id) ||
                    string.IsNullOrWhiteSpace(p.Name) ||
                    ((p.Tweaks == null || p.Tweaks.Count == 0) &&
                     (p.Revert == null || p.Revert.Count == 0) && !p.RevertAll));
                int dangling = presets
                    .SelectMany(p => (p.Tweaks ?? Enumerable.Empty<string>())
                        .Concat(p.Revert ?? Enumerable.Empty<string>()))
                    .Count(id => !tweakIds.Contains(id));
                DevLogLine(((bad == 0 && dangling == 0) ? "PASS" : "FAIL") +
                    ": presets.json: " + presets.Count + " presets, " +
                    bad + " invalid, " + dangling + " dangling tweak refs");
            }
            catch (Exception ex) { DevLogLine("FAIL: presets.json: " + ex.Message); }

            try
            {
                // A preset that switches power plans must do so before any
                // plan-scoped setting is written (finding 1): on apply the
                // switch goes first, on revert it goes last. For RevertAll
                // presets the order comes from tweaks.json, so that file
                // must list the plan switch before the plan-scoped tweaks.
                var presets = _presets.LoadPresets();
                string[] planScoped = { "power.coreParking", "power.pcieAspm", "power.usbSuspend", "power.wifiPerf" };
                int violations = 0;
                foreach (var p in presets)
                {
                    var tweaks = p.Tweaks ?? new List<string>();
                    int sw = tweaks.IndexOf("power.ultimatePerf");
                    if (sw >= 0)
                        foreach (var id in planScoped)
                        {
                            int i = tweaks.IndexOf(id);
                            if (i >= 0 && i < sw) violations++;
                        }
                    var reverts = p.Revert ?? new List<string>();
                    int rsw = reverts.IndexOf("power.ultimatePerf");
                    if (rsw >= 0)
                        foreach (var id in planScoped)
                        {
                            int i = reverts.IndexOf(id);
                            if (i >= 0 && i > rsw) violations++;
                        }
                    if (p.RevertAll)
                    {
                        var order = _tweakDefs.Select(t => t.Id).ToList();
                        int osw = order.IndexOf("power.ultimatePerf");
                        foreach (var id in planScoped)
                        {
                            int i = order.IndexOf(id);
                            if (i >= 0 && i < osw) violations++;
                        }
                    }
                }
                DevLogLine((violations == 0 ? "PASS" : "FAIL") + ": preset power order: plan switch first on apply, last on revert (" + violations + " violations)");
            }
            catch (Exception ex) { DevLogLine("FAIL: preset power order: " + ex.Message); }

            try
            {
                // Settings export/import round-trip: write the live settings
                // out through ExportTo, read them back through ImportFrom
                // into a throwaway instance on a temp folder, and confirm
                // nothing is lost. This exercises the real file paths.
                string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "stk_settings_test_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tmp);
                try
                {
                    string exported = System.IO.Path.Combine(tmp, "export.json");
                    _settings.ExportTo(exported);
                    var probe = new SettingsService(tmp);
                    probe.ImportFrom(exported);
                    string a = JsonSerializer.Serialize(_settings.Settings);
                    string b = JsonSerializer.Serialize(probe.Settings);
                    DevLogLine((a == b ? "PASS" : "FAIL") + ": settings round-trip: ExportTo/ImportFrom, all fields");
                }
                finally
                {
                    try { Directory.Delete(tmp, true); } catch { }
                }
            }
            catch (Exception ex) { DevLogLine("FAIL: settings round-trip: " + ex.Message); }

            try
            {
                var releases = _games.LoadUpcoming();
                int bad = releases.Count(r => string.IsNullOrWhiteSpace(r.Title) ||
                    r.Date == default(DateTime));
                DevLogLine((bad == 0 ? "PASS" : "FAIL") + ": game_releases.json: " +
                    releases.Count + " upcoming releases, " + bad + " invalid");
            }
            catch (Exception ex) { DevLogLine("FAIL: game_releases.json: " + ex.Message); }
        }

        private async void DevUpdateCheck_Click(object sender, RoutedEventArgs e)
        {
            await DevUpdateCheckAsync();
        }

        private async Task DevUpdateCheckAsync()
        {
            DevLogLine("--- Update check ---");
            try
            {
                var info = await _updates.CheckForUpdatesAsync();
                string local = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
                DevLogLine("PASS: local v" + local +
                    ", manifest v" + (string.IsNullOrEmpty(info.Version) ? "(none)" : info.Version) +
                    ", update available: " + info.Available);
                if (!info.Available && !string.IsNullOrEmpty(info.Message))
                    DevLogLine("INFO: " + info.Message);
            }
            catch (Exception ex) { DevLogLine("FAIL: update check: " + ex.Message); }
        }

        private async void DevPayloadCheck_Click(object sender, RoutedEventArgs e)
        {
            await DevPayloadCheckAsync();
        }

        private async Task DevPayloadCheckAsync()
        {
            DevLogLine("--- Update payload ---");
            try
            {
                var info = await _updates.CheckForUpdatesAsync();
                if (!info.Available || string.IsNullOrEmpty(info.Url))
                {
                    DevLogLine("SKIP: no update available, nothing to download");
                    return;
                }
                string dlUrl = info.Url +
                    (info.Url.Contains("?") ? "&" : "?") +
                    "t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                using (var client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromMinutes(10);
                    // Mirror the real updater: base64 for old manifests, raw bytes otherwise.
                    byte[] bytes;
                    if (string.Equals(info.Encoding, "base64", StringComparison.OrdinalIgnoreCase))
                        bytes = Convert.FromBase64String(await client.GetStringAsync(dlUrl));
                    else
                        bytes = await client.GetByteArrayAsync(dlUrl);
                    bool mz = bytes.Length > 2 && bytes[0] == 'M' && bytes[1] == 'Z';
                    bool footer = bytes.Length > 16 &&
                        System.Text.Encoding.ASCII.GetString(bytes, bytes.Length - 8, 8) == "STKINSTL";
                    DevLogLine((mz && footer ? "PASS" : "FAIL") + ": payload " +
                        (string.Equals(info.Encoding, "base64",
                            StringComparison.OrdinalIgnoreCase) ? "decoded" : "downloaded") +
                        ", " + bytes.Length + " bytes, exe header " + (mz ? "OK" : "BAD") +
                        ", installer footer " + (footer ? "OK" : "BAD"));
                }
            }
            catch (Exception ex) { DevLogLine("FAIL: payload: " + ex.Message); }
        }

        private async void DevEnvCheck_Click(object sender, RoutedEventArgs e)
        {
            await DevEnvCheckAsync();
        }

        private Task DevEnvCheckAsync()
        {
            return Task.Run(() =>
            {
                Dispatcher.Invoke(new Action(() => DevLogLine("--- Environment ---")));
                try
                {
                    var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                    var principal = new System.Security.Principal.WindowsPrincipal(identity);
                    bool admin = principal.IsInRole(
                        System.Security.Principal.WindowsBuiltInRole.Administrator);
                    Dispatcher.Invoke(new Action(() => DevLogLine(
                        (admin ? "PASS" : "FAIL") + ": running as administrator: " + admin)));
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(new Action(() => DevLogLine("FAIL: admin check: " + ex.Message)));
                }
                Dispatcher.Invoke(new Action(() => DevLogLine(
                    "INFO: OS " + Environment.OSVersion.Version +
                    ", 64-bit OS: " + Environment.Is64BitOperatingSystem +
                    ", CLR " + Environment.Version)));
                try
                {
                    var r = PowerShellRunner.RunScript("$PSVersionTable.PSVersion.ToString()", 1);
                    Dispatcher.Invoke(new Action(() => DevLogLine(
                        "INFO: Windows PowerShell " + r.Output.Trim())));
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(new Action(() => DevLogLine("FAIL: PowerShell: " + ex.Message)));
                }
            });
        }

        // ---------- Dev self-checks ----------

        private void DevPagesCheck()
        {
            DevLogLine("--- Pages ---");
            string[] pages = { "Dashboard", "Health", "Cleanup", "Debloat", "Services",
                "Optimize", "Presets", "Customize", "Network", "Security", "Tools",
                "Dev", "About", "Settings" };
            int bad = 0;
            foreach (var p in pages)
            {
                bool nav = FindName("Nav" + p) != null;
                bool page = FindName("Page" + p) != null;
                if (!nav || !page)
                {
                    bad++;
                    DevLogLine("FAIL: " + p + ": nav button found: " + nav + ", page found: " + page);
                }
            }
            if (bad == 0)
                DevLogLine("PASS: all " + pages.Length + " nav buttons map to a page");
        }

        private async Task DevVitalsCheckAsync()
        {
            DevLogLine("--- Live vitals ---");
            try
            {
                // Sparkline smoke test: construct + feed values, no render needed.
                var spark = new Controls.Sparkline
                {
                    Values = new double[] { 10, 20, double.NaN, 40 },
                    LineColor = System.Windows.Media.Colors.DodgerBlue,
                    AutoScale = true
                };
                DevLogLine(spark.Values.Length == 4 ? "PASS: sparkline control constructs"
                    : "FAIL: sparkline control");
            }
            catch (Exception ex) { DevLogLine("FAIL: sparkline: " + ex.Message); }

            try
            {
                await _vitals.SampleAsync();
                LogVitalRange("CPU", _vitals.Cpu, 0, 100, v => v.ToString("0") + "%");
                LogVitalRange("GPU", _vitals.Gpu, 0, 100, v => v.ToString("0") + "%");
                LogVitalRange("Memory", _vitals.Ram, 0, 100, v => v.ToString("0") + "%");
                LogVitalRange("Disk", _vitals.Disk, 0, 100, v => v.ToString("0") + "%");
                if (double.IsNaN(_vitals.NetMbps))
                    DevLogLine("INFO: network: no interface counters on this machine");
                else if (_vitals.NetMbps < 0)
                    DevLogLine("FAIL: network: negative throughput: " + _vitals.NetMbps);
                else
                    DevLogLine("PASS: network = " + FormatMbps(_vitals.NetMbps));
                if (double.IsNaN(_vitals.PingMs))
                    DevLogLine("INFO: ping: ICMP blocked or no network");
                else if (_vitals.PingMs < 0 || _vitals.PingMs > 10000)
                    DevLogLine("FAIL: ping out of range: " + _vitals.PingMs);
                else
                    DevLogLine("PASS: ping = " + _vitals.PingMs.ToString("0") + " ms");
                foreach (var h in new[] { _vitals.CpuHistory, _vitals.GpuHistory,
                    _vitals.RamHistory, _vitals.DiskHistory, _vitals.NetHistory, _vitals.PingHistory })
                {
                    if (h.Length > VitalsService.HistoryLength)
                        DevLogLine("FAIL: vital history exceeded capacity: " + h.Length);
                }
                DevLogLine("PASS: vital histories within capacity");
            }
            catch (Exception ex) { DevLogLine("FAIL: vitals sampling: " + ex.Message); }
        }

        private void LogVitalRange(string name, double v, double min, double max,
            Func<double, string> format)
        {
            if (double.IsNaN(v))
                DevLogLine("INFO: " + name + ": counter unavailable on this machine");
            else if (v < min || v > max)
                DevLogLine("FAIL: " + name + " out of range: " + v);
            else
                DevLogLine("PASS: " + name + " = " + format(v));
        }

        private async Task DevHealthCheckAsync()
        {
            DevLogLine("--- Health (read-only) ---");
            try
            {
                var b = await _health.GetBatteryInfoAsync();
                if (!b.HasBattery)
                {
                    DevLogLine("PASS: battery query: no battery detected, handled as desktop");
                }
                else if (!double.IsNaN(b.HealthPercent) &&
                    (b.HealthPercent < 0 || b.HealthPercent > 110))
                {
                    DevLogLine("FAIL: battery health out of range: " + b.HealthPercent);
                }
                else
                {
                    DevLogLine("PASS: battery query: health " +
                        (double.IsNaN(b.HealthPercent) ? "unknown"
                            : b.HealthPercent.ToString("0") + "%") +
                        ", cycles " + (b.CycleCount >= 0 ? b.CycleCount.ToString() : "unknown"));
                }
            }
            catch (Exception ex) { DevLogLine("FAIL: battery query: " + ex.Message); }

            try
            {
                var disks = await _health.GetDiskHealthAsync();
                if (disks.Count == 0)
                {
                    DevLogLine("FAIL: disk health: no disks returned");
                }
                else
                {
                    bool sane = disks.All(d => !string.IsNullOrWhiteSpace(d.Name) &&
                        (d.WearPercent == -1 || (d.WearPercent >= 0 && d.WearPercent <= 100)) &&
                        (d.TemperatureC == -1 || (d.TemperatureC >= 0 && d.TemperatureC < 120)));
                    DevLogLine((sane ? "PASS" : "FAIL") + ": disk health: " +
                        disks.Count + (disks.Count == 1 ? " disk, values " : " disks, values ") + (sane ? "sane" : "out of range"));
                }
            }
            catch (Exception ex) { DevLogLine("FAIL: disk health: " + ex.Message); }

            try
            {
                DevLogLine("INFO: Windows Update check can take a minute on first run…");
                var u = await _health.GetWindowsUpdateInfoAsync();
                DevLogLine(u.Checked
                    ? "PASS: Windows Update query: " + u.PendingCount + " pending"
                    : "FAIL: Windows Update query: no result");
            }
            catch (Exception ex) { DevLogLine("FAIL: Windows Update query: " + ex.Message); }

            // Maintenance buttons exist and are wired; the actions themselves are
            // never run here because this suite promises not to change the system.
            bool wired = MaintRetrimBtn != null && MaintDismBtn != null && MaintSfcBtn != null;
            DevLogLine(wired ? "PASS: maintenance buttons wired (actions not run here)"
                : "FAIL: maintenance buttons missing");
        }

        private async void DevVitalsHealth_Click(object sender, RoutedEventArgs e)
        {
            DevPagesCheck();
            await DevVitalsCheckAsync();
            await DevHealthCheckAsync();
        }

        // ---------- Helpers ----------

        private void SetStatus(string text)
        {
            StatusText.Text = text;
        }

        /// <summary>
        /// Replaces the current Windows user name in a path with *** so logs
        /// never leak it, e.g. C:\Users\conpl\AppData\... becomes
        /// C:\Users\***\AppData\...
        /// </summary>
        private static string CensorUserName(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            try
            {
                string profile = Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(profile))
                {
                    string parent = System.IO.Path.GetDirectoryName(profile.TrimEnd(
                        System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
                    if (!string.IsNullOrEmpty(parent))
                    {
                        return Regex.Replace(text, Regex.Escape(profile),
                            parent + System.IO.Path.DirectorySeparatorChar + "***",
                            RegexOptions.IgnoreCase);
                    }
                }
            }
            catch
            {
                // Cosmetic only; never break output over it.
            }
            return text;
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return v.ToString("0.0") + " " + units[u];
        }

        private static string FirstLineStartingWith(string output, string prefix)
        {
            if (string.IsNullOrEmpty(output)) return "";
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = line.Trim();
                if (t.StartsWith(prefix)) return t;
            }
            return "";
        }
    }
}

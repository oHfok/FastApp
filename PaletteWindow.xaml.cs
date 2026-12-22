using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Messaging;
using FastApp.Services;
using FastApp.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Web.WebView2.Core;

namespace FastApp
{
    /// <summary>Which view a summon should land on.</summary>
    public enum PaletteView
    {
        Search,
        Manage,
        Settings,
        Extend
    }

    /// <summary>
    /// The 2.0 desktop surface: a frameless window hosting the palette, which is
    /// the same HTML/CSS design system the web dashboard is built from.
    ///
    /// Two things make it feel native rather than like a browser in a box.
    /// First, the WebView2 is created once at application start and the window
    /// is hidden rather than closed, because a cold WebView2 takes a few hundred
    /// milliseconds to appear and a palette you wait for is a palette you stop
    /// summoning. Second, nothing that needs the OS goes over HTTP -- launching,
    /// focusing and closing travel the message bridge straight into the same
    /// services the WPF UI already calls.
    /// </summary>
    public partial class PaletteWindow : Window
    {
        // Set after construction now, by AttachViewModel -- see the
        // constructor for why. Nothing reads it before that call happens, in
        // practice: the earliest anything could is a real summon, and that
        // cannot occur before MainWindow's constructor -- which calls
        // AttachViewModel immediately after `new MainViewModel()` -- has
        // returned.
        private MainViewModel _viewModel = null!;

        /// <summary>Null when the palette works; otherwise why it does not.</summary>
        public string Unavailable { get; private set; }

        private static readonly JsonSerializerOptions JsonOptions =
            new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

        /// <summary>
        /// Which view the page is showing, as the page last reported it. Only
        /// used to decide whether a settings push is worth making.
        /// </summary>
        private string _pageView;

        private int _settingsPushQueued;

        // Auto-hide is off while a command is holding a dialog of its own open.
        // A modal takes the foreground, which deactivates this window, so the
        // rollback confirmation would have arrived on a bare desktop with the
        // palette gone from behind it -- and the progress it reports afterwards
        // would have had nowhere to appear.
        private bool _modalOpen;

        // Parameterless on purpose. This constructor -- and therefore the
        // WebView2 attach PrewarmAsync kicks off from Loaded -- used to
        // require a MainViewModel, which meant it could not start until
        // `new MainViewModel()` had already finished its own database work.
        // But InitialiseCoreAsync (the actual expensive step, ~250-300ms to
        // attach a browser process, measured with an isolated harness
        // outside this app) never touches the view model at all -- only
        // OnViewModelChanged does, and that cannot fire before something is
        // summoned. So the dependency was never real, only a side effect of
        // both living in one constructor signature. See MainWindow's
        // constructor for the two-phase construction this makes possible.
        public PaletteWindow()
        {
            InitializeComponent();
            Loaded += async (_, _) => await InitialiseAsync();
            IsVisibleChanged += (_, e) => TrimWebMemory((bool)e.NewValue);
            IsVisibleChanged += (_, e) => Services.PerfLog.PaletteVisible = (bool)e.NewValue;
        }

        /// <summary>
        /// While the palette is hidden it is a browser nobody is looking at, so
        /// ask WebView2 to give back what it can; back to normal the moment it is
        /// shown. The page is tiny, so there is nothing to wait for on the way back.
        /// </summary>
        private void TrimWebMemory(bool visible)
        {
            try
            {
                if (Web.CoreWebView2 == null) return;
                Web.CoreWebView2.MemoryUsageTargetLevel = visible
                    ? CoreWebView2MemoryUsageTargetLevel.Normal
                    : CoreWebView2MemoryUsageTargetLevel.Low;
            }
            catch { /* a memory hint is not worth an exception */ }
        }

        /// <summary>
        /// Wire up the view model once it exists. Split out of the
        /// constructor so palette warm-up can start before the view model's
        /// own (database-bound) construction has finished -- see MainWindow's
        /// constructor.
        /// </summary>
        public void AttachViewModel(MainViewModel viewModel)
        {
            _viewModel = viewModel;
            _viewModel.PropertyChanged += OnViewModelChanged;
        }

        /// <summary>
        /// Keep an open Settings view in step with the view model.
        ///
        /// It used to be pushed four times on a timer after a command was run,
        /// at 400ms, 800ms, 1.6s and 3.2s, on the reasoning that these things
        /// "run for a while". Anything that took longer than 3.2 seconds
        /// finished into a page that had stopped listening: the update check is
        /// the obvious one, since finding a release makes it download the whole
        /// package, and the button sat on "Checking" for the rest of the
        /// session however well the check had gone. Rollback and the startup
        /// repair had the same hole.
        ///
        /// Every property change is a candidate rather than a named list, so a
        /// property added to PushSettings later cannot quietly fall out of this.
        /// The cost is kept off the rest of the app by two things: the page has
        /// to actually be on Settings, and a burst of changes is coalesced into
        /// one push at background priority.
        /// </summary>
        private void OnViewModelChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (_pageView != "settings") return;

            // Raised from the tracker and download threads as well as this one.
            if (System.Threading.Interlocked.Exchange(ref _settingsPushQueued, 1) == 1) return;

            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    System.Threading.Interlocked.Exchange(ref _settingsPushQueued, 0);
                    PushSettings();
                }),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>
        /// Initialise once, however many callers ask.
        ///
        /// Two of them always do: PrewarmAsync calls this directly, and the
        /// Show() it performs raises Loaded, which calls it too. The old
        /// boolean guard was set only after the awaits, so both calls sailed
        /// past it and each built its own CoreWebView2Environment -- the second
        /// then threw "WebView2 was already initialized with a different
        /// CoreWebView2Environment". It won the race often enough to look fine.
        /// Memoising the task makes the second caller await the first.
        /// </summary>
        private Task _initialisation;

        private Task InitialiseAsync() => _initialisation ??= InitialiseCoreAsync();

        private async Task InitialiseCoreAsync()
        {
            try
            {
                // User data lives beside the database rather than next to the
                // executable: the install directory is replaced wholesale on
                // every Velopack update, which would discard it each time.
                string profile = Path.Combine(AppDbContext.GetDbFolder(), "WebView2");
                Directory.CreateDirectory(profile);
                // Runs inside Show(): before this mark is WPF's first window, after it is WebView2.
                Services.PerfLog.Milestone("palette.webview-begin");

                var environment = await CoreWebView2Environment.CreateAsync(null, profile);
                await Web.EnsureCoreWebView2Async(environment);

                var core = Web.CoreWebView2;

                // Served from disk under a virtual host rather than from the
                // dashboard's HTTP server: the palette must open even when that
                // server failed to start, and file:// would put every asset in
                // an opaque origin.
                core.SetVirtualHostNameToFolderMapping(
                    "fastapp.ui", UiFolder(), CoreWebView2HostResourceAccessKind.Allow);

                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                // On (F12 / right-click Inspect) only when actually running under a
                // debugger. This used to be unconditionally true "while 2.0 is being
                // built" -- long since shipped, and a released build has no business
                // handing every user a live inspector onto the palette's DOM and
                // whatever WebMessage traffic crosses it.
                core.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.IsSwipeNavigationEnabled = false;

                core.WebMessageReceived += OnWebMessage;

                // Anything that is not our own UI opens in the real browser
                // instead of navigating the palette away from itself.
                core.NewWindowRequested += (_, e) =>
                {
                    e.Handled = true;
                    OpenExternally(e.Uri);
                };

                // Log what actually happens rather than assuming it worked: a
                // blank palette and a failed navigation look identical.
                core.NavigationCompleted += (_, args) =>
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[palette] navigation success={args.IsSuccess} status={args.WebErrorStatus}");
                    File.AppendAllText(LogPath,
                        $"[{DateTime.Now:HH:mm:ss}] navigation success={args.IsSuccess} status={args.WebErrorStatus}{Environment.NewLine}");
                };
                core.ProcessFailed += (_, args) =>
                    File.AppendAllText(LogPath,
                        $"[{DateTime.Now:HH:mm:ss}] process failed: {args.ProcessFailedKind}{Environment.NewLine}");

                File.AppendAllText(LogPath,
                    $"[{DateTime.Now:HH:mm:ss}] mapping fastapp.ui -> {UiFolder()} (exists={Directory.Exists(UiFolder())}){Environment.NewLine}");

                core.Navigate("https://fastapp.ui/app/palette.html");
            }
            catch (Exception ex)
            {
                // A missing WebView2 runtime is the realistic case. There is no
                // longer a manager window to fall back to, so this cannot be
                // swallowed: the reason is kept and shown when someone tries to
                // open FastApp, or the app looks simply broken.
                Unavailable = ex.Message;
                System.Diagnostics.Debug.WriteLine($"Palette unavailable: {ex.Message}");
                try
                {
                    File.AppendAllText(LogPath,
                        $"[{DateTime.Now:HH:mm:ss}] palette unavailable: {ex}{Environment.NewLine}");
                }
                catch { }
            }
        }

        // ------------------------------------------------------------------
        // Native window shape
        // ------------------------------------------------------------------

        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;
        private const int DwmwaBorderColor = 34;
        private const int DwmwaColorNone = unchecked((int)0xFFFFFFFE);

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        // ------------------------------------------------------------------
        // Fading the whole window
        // ------------------------------------------------------------------

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

        private const int GwlExStyle = -20;
        private const int WsExLayered = 0x80000;
        private const uint LwaAlpha = 0x2;

        private const int FadeInMs = 160;
        private const int FadeOutMs = 120;

        private double _alpha = 1;
        private bool _closing;
        private bool _fadeUnsupported;
        private EventHandler _fadeTick;

        private bool CanFade => SystemParameters.ClientAreaAnimation && !_fadeUnsupported;

        /// <summary>
        /// The whole window's opacity, frame and shadow included, which nothing
        /// inside the page can reach.
        ///
        /// Constant alpha on a layered window (SetLayeredWindowAttributes), NOT
        /// WPF's Opacity or AllowsTransparency: those put the window on the
        /// per-pixel UpdateLayeredWindow path, where WebView2 draws nothing. The
        /// layered style is only on while a fade runs; at full opacity it is
        /// taken off again, so the window spends its life on the ordinary path.
        /// </summary>
        private void SetAlpha(double alpha)
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int ex = GetWindowLong(hwnd, GwlExStyle);
            if (alpha >= 1)
            {
                if ((ex & WsExLayered) != 0) SetWindowLong(hwnd, GwlExStyle, ex & ~WsExLayered);
                _alpha = 1;
                return;
            }

            if ((ex & WsExLayered) == 0) SetWindowLong(hwnd, GwlExStyle, ex | WsExLayered);
            if (!SetLayeredWindowAttributes(hwnd, 0, (byte)Math.Round(Math.Max(0, alpha) * 255), LwaAlpha))
            {
                // Refused: say so once and stop trying, so a fade-out can never
                // turn into a hide that is merely late.
                _fadeUnsupported = true;
                StopFade();
                SetWindowLong(hwnd, GwlExStyle, ex & ~WsExLayered);
                _alpha = 1;
                try
                {
                    File.AppendAllText(LogPath,
                        $"[{DateTime.Now:HH:mm:ss}] window fade unavailable (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}){Environment.NewLine}");
                }
                catch { }
                return;
            }
            _alpha = alpha;
        }

        private void Fade(double to, int ms, Func<double, double> ease, Action done)
        {
            StopFade();
            double from = _alpha;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _fadeTick = (_, _) =>
            {
                double t = Math.Min(1.0, clock.Elapsed.TotalMilliseconds / ms);
                SetAlpha(from + (to - from) * ease(t));
                if (t < 1.0 && !_fadeUnsupported) return;
                StopFade();
                done?.Invoke();
            };
            System.Windows.Media.CompositionTarget.Rendering += _fadeTick;
        }

        private void StopFade()
        {
            if (_fadeTick == null) return;
            System.Windows.Media.CompositionTarget.Rendering -= _fadeTick;
            _fadeTick = null;
        }

        private static double EaseOut(double t) => 1 - Math.Pow(1 - t, 3);
        private static double EaseIn(double t) => t * t * t;

        /// <summary>
        /// The window behind the page, and the colour the WebView2 paints
        /// before the page has drawn anything.
        ///
        /// Both were once a literal near-black, so on a light desktop the palette
        /// flashed a black rectangle on every summon and kept a black edge
        /// around a light page. The page itself follows the OS on its own,
        /// through prefers-color-scheme; this is the frame it sits in.
        /// </summary>
        private void ApplyWindowTheme()
        {
            var ground = System.Windows.Media.Color.FromRgb(0x14, 0x14, 0x14);  // --bg: Obsidian canvas

            Background = new System.Windows.Media.SolidColorBrush(ground);

            // Only once the control exists: setting it before initialisation
            // throws rather than being remembered.
            if (Web?.CoreWebView2 != null || Web != null)
            {
                try { Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(ground.R, ground.G, ground.B); }
                catch { /* not ready yet; the next call covers it */ }
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            ApplyWindowTheme();
            Services.SystemTheme.Changed += ApplyWindowTheme;
            Services.SystemTheme.Changed += PushTheme;

            // Rounded corners and the system drop shadow, from the compositor
            // rather than from WPF. Doing it this way is what lets the window
            // stay on the hardware path that WebView2 needs; asking WPF for the
            // same look via AllowsTransparency renders the palette black.
            try
            {
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                int preference = DwmwcpRound;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));

                // No system border. Windows 11 draws a grey 1px outline round every
                // window, which sat outside the page's own neon border as a second,
                // always-visible frame. The page draws the only edge now.
                int none = DwmwaColorNone;
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref none, sizeof(int));
            }
            catch
            {
                // Windows 10 has no such attribute; square corners are the only
                // cost, so this is not worth surfacing.
            }
        }

        private static string LogPath =>
            Path.Combine(Path.GetTempPath(), "fastapp_palette.log");

        /// <summary>
        /// Where the palette's own files are served from.
        ///
        /// NOT the application directory. That directory belongs to Velopack: it
        /// is replaced wholesale on every update and actively tidied afterwards,
        /// and a WebView2 virtual host mapped into it stops serving -- navigation
        /// fails with ConnectionAborted while every file is still sitting there,
        /// readable, with ordinary permissions. Proven by elimination: the same
        /// files copied anywhere else load immediately, including a sibling
        /// folder inside the same install directory (which Velopack then deleted
        /// on the next launch, which is the tell).
        ///
        /// So the UI is staged beside the database instead, where nothing but
        /// this app writes, and re-staged whenever the version changes.
        /// </summary>
        private static string UiFolder()
        {
            string staged = Path.Combine(AppDbContext.GetDbFolder(), "ui");
            try
            {
                StageUi(staged);
                return staged;
            }
            catch (Exception ex)
            {
                // Fall back to serving in place rather than losing the interface
                // outright; it works everywhere except an installed build.
                System.Diagnostics.Debug.WriteLine($"Could not stage the UI: {ex.Message}");
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
            }
        }

        /// <summary>
        /// Mirror the shipped wwwroot into <paramref name="staged"/>, but only
        /// when the version stamp differs, so an ordinary launch costs one file
        /// read rather than a recursive copy.
        /// </summary>
        private static void StageUi(string staged)
        {
            string source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);

            // Stamped with what the source actually is, rather than a version
            // number: the assembly version does not track the release version
            // here (it reported 1.2.0.0 on a 2.0.1 build), and a stamp that
            // never changes would serve the previous release's interface
            // forever after an update.
            var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
            long newest = 0;
            foreach (string f in files)
            {
                long t = File.GetLastWriteTimeUtc(f).Ticks;
                if (t > newest) newest = t;
            }
            string version = $"{files.Length}:{newest}";

            string stamp = Path.Combine(staged, ".staged-version");
            if (File.Exists(stamp) && File.ReadAllText(stamp).Trim() == version) return;

            if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
            Directory.CreateDirectory(staged);

            foreach (string dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(staged, Path.GetRelativePath(source, dir)));
            }
            foreach (string file in files)
            {
                File.Copy(file, Path.Combine(staged, Path.GetRelativePath(source, file)), overwrite: true);
            }

            File.WriteAllText(stamp, version);
        }

        // ------------------------------------------------------------------
        // Bridge
        // ------------------------------------------------------------------

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string raw;
            try { raw = e.TryGetWebMessageAsString(); }
            catch { return; }

            Message message;
            try { message = JsonSerializer.Deserialize<Message>(raw, JsonOptions); }
            catch { return; }
            if (message?.Type == null) return;


            switch (message.Type)
            {
                case "ready":
                    PushState();
                    break;

                case "painted":
                    _firstPaint.TrySetResult(true);
                    break;

                case "open-frames":
                    Services.PerfLog.Event("frames", "palette.open " + raw);
                    break;

                case "activate-app":
                    ActivateApp(message.Id, message.ViaSearch);
                    break;

                case "edit-app":
                    PushApp(message.Id);
                    break;

                case "save-app":
                    SaveApp(message.App);
                    break;

                case "delete-app":
                    DeleteApp(message.Id);
                    break;

                case "capture-hotkey":
                    BeginCapture();
                    break;

                case "cancel-capture":
                    _mainWindow?.CancelHotkeyCapture();
                    break;

                case "reorder-app":
                    ReorderApp(message.Id, message.Delta);
                    break;

                case "new-action":
                    CreateAction();
                    break;

                case "browse-files":
                    BrowseForApp();
                    break;

                case "open-scanner":
                    _ = RunScanAsync();
                    break;

                case "add-scanned":
                    AddScanned(message.Paths);
                    break;

                case "set-setting":
                    ApplySetting(message.Key, message.Value, message.Text);
                    break;

                case "settings-command":
                    RunSettingsCommand(message.Id);
                    break;

                case "resize":
                    _pageView = message.View;
                    ResizeTo(message.Width, message.Height);
                    break;

                case "set-pinned":
                    // Kept so an older cached page cannot wedge the window open;
                    // nothing sends this any more. Every view dismisses on
                    // click-away now, because every field saves as it changes.
                    break;

                case "open-dashboard-app":
                    // Id names the drawer tab to land on. Only the limits tab
                    // is ever asked for, by the PIN-locked note in the app
                    // panel, which otherwise sent people to the dashboard's
                    // front door to go and find the thing themselves.
                    OpenDashboard($"?app={Uri.EscapeDataString(message.Text ?? string.Empty)}"
                        + (message.Id == "limits" ? "&tab=limits" : string.Empty));
                    break;

                case "add-tracked":
                    AddTracked(message.Text);
                    break;

                // Pin carries the current PIN and Text the new one. Named that
                // way round because every other message that carries a PIN is
                // proving one, and this is the same proof.
                case "save-pin":
                    SavePin(message.Pin, message.Text);
                    break;

                case "remove-pin":
                    RemovePin(message.Pin);
                    break;

                case "save-palette-hotkey":
                    SavePaletteHotkey(message.Text);
                    break;

                case "save-limit":
                    SaveLimit(message.Id, message.Minutes, message.Value, message.Pin);
                    break;

                case "extend-grant":
                    GrantExtension(message.Id, message.Minutes, message.Pin);
                    break;

                case "run-command":
                    RunCommand(message.Id);
                    break;

                case "close":
                    HidePalette();
                    break;
            }
        }

        private void ActivateApp(string id, bool viaSearch)
        {
            var app = FindApp(id);
            if (app == null) return;

            Services.PaletteEventStore.RecordActivated(app.Name, viaSearch, DateTime.Now);

            HidePalette();
            Task.Run(() =>
            {
                var result = ActionHookEngine.Execute(app);
                if (!result.Success)
                {
                    NotificationService.Show($"{app.DisplayNamePrimary} did not run",
                        result.Message, NotificationSeverity.Warning);
                }
            });
        }

        private void RunCommand(string id)
        {
            switch (id)
            {
                case "dashboard":
                    OpenDashboard(null);
                    break;
                case "manage":
                    ShowManage();
                    break;

                case "settings":
                    ShowSettings();
                    break;
                case "extend":
                    ShowExtend();
                    break;
                case "pause":
                    _viewModel.PauseTracking(TimeSpan.FromMinutes(30));
                    PushState();
                    break;
                case "resume":
                    _viewModel.ResumeTracking();
                    PushState();
                    break;
                case "scan":
                    _ = RunScanAsync();
                    break;
            }
        }

        // Suppresses dismiss-on-click-away for the duration of a modal this
        // window opens itself. Not used for views: those all dismiss normally.
        private bool _pinned;
        private MainWindow _mainWindow;
        private bool _captureHooked;

        /// <summary>Send one app's full editable state to the palette.</summary>
        /// <summary>
        /// Whether a parental PIN exists, asked now rather than remembered.
        ///
        /// _viewModel.IsPinConfigured is refreshed by the tracker once a minute
        /// and starts false, so for the first minute of every launch the app
        /// believes there is no PIN. Two places read it, at two different
        /// moments, and that gap is a bug with a very confusing face: the panel
        /// opened unlocked and offered the limit with no PIN, then SaveApp --
        /// asked later, once the flag had caught up -- refused to write it. The
        /// switch moved, nothing was asked for, and nothing happened.
        ///
        /// Both now ask at the point of the decision. Extend and SaveLimit
        /// already did; this brings the other two in line.
        /// </summary>
        private static bool PinIsSet()
        {
            try
            {
                using var db = new AppDbContext();
                return PinService.GetPinInfo(db).HasPin;
            }
            catch
            {
                // Locked, on a read we could not make. Unlocking a parental
                // control because a query failed is the wrong way to be wrong.
                return true;
            }
        }

        private void PushApp(string id)
        {
            var app = FindApp(id);
            if (app == null || Web.CoreWebView2 == null) return;

            var (today, _) = TodayUsage.Read();
            today.TryGetValue(app.Name, out var todaySpan);

            var payload = new
            {
                type = "app",
                app = new
                {
                    id = app.Id.ToString(),
                    name = app.Name,
                    displayName = app.DisplayNamePrimary,
                    customName = app.CustomName,
                    category = CategoryMap.For(CategoryMap.Build(), app.Name),
                    executablePath = app.ExecutablePath,
                    packaged = !string.IsNullOrWhiteSpace(app.PackagedAppId),
                    isAction = app.IsAction,
                    actionType = app.ActionType,
                    actionPayload = app.ActionPayload,
                    hotkeySequence = app.HotkeySequence,
                    // Described from the sequence rather than read from the
                    // stored text, so a binding recorded before HotkeyText
                    // existed also reads as "Ctrl + Shift + K".
                    hotkeyDisplay = HotkeyText.Describe(app.HotkeySequence),
                    suppressHotkeyPassthrough = app.SuppressHotkeyPassthrough,
                    launchOnStartup = app.LaunchOnStartup,
                    launchArguments = app.LaunchArguments,
                    launchDelaySeconds = app.LaunchDelaySeconds,
                    dailyLimitMinutes = app.DailyLimitMinutes,
                    // Extra minutes granted for today only (the "Extend a
                    // limit" command), same field enforcement itself adds to
                    // DailyLimitMinutes -- see the effectiveLimit calculation
                    // in StartProcessTrackerAsync. Without this the card's
                    // progress bar and summary judged the field against the
                    // base limit alone, so anyone who had extended today saw
                    // themselves "over" a cap that was not actually in force.
                    bonusMinutesToday = app.BonusMinutesDate?.Date == DateTime.Today ? app.TodayBonusMinutes : 0,
                    strictFocusMode = app.StrictFocusMode,
                    limitsLocked = PinIsSet(),
                    canReorder = true,
                    triggerCount = app.HotkeyTriggerCount,
                    today = FormatSpan(todaySpan),
                    // Raw minutes, alongside the formatted string above -- the
                    // Daily Limit card uses this to show how much of whatever
                    // number is in the field has already been used today,
                    // live as it's typed, without parsing "2h 18m" back apart.
                    todayMinutes = (int)todaySpan.TotalMinutes,
                    running = !app.IsAction
                              && RunningApps.IsRunning(RunningApps.WindowOwners(), app.ExecutablePath),
                    // Null hides the card: only the desktop Spotify, which is the one Spicetify patches.
                    keepSpicetify = string.IsNullOrWhiteSpace(app.PackagedAppId)
                                    && string.Equals(System.IO.Path.GetFileName(app.ExecutablePath), "Spotify.exe", StringComparison.OrdinalIgnoreCase)
                        ? AppSettingsStore.GetBool(Services.SpicetifyGuard.SettingKey, false)
                        : (bool?)null
                }
            };

            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        private void SaveApp(AppEdit edit)
        {
            if (edit == null) return;
            var app = FindApp(edit.Id);
            if (app == null) return;

            app.CustomName = edit.CustomName ?? string.Empty;
            app.LaunchArguments = edit.LaunchArguments ?? string.Empty;
            app.LaunchDelaySeconds = Math.Max(0, edit.LaunchDelaySeconds);
            app.LaunchOnStartup = edit.LaunchOnStartup;
            app.SuppressHotkeyPassthrough = edit.SuppressHotkeyPassthrough;
            if (!string.IsNullOrWhiteSpace(edit.Category)) app.Category = edit.Category;

            // Limits stay behind the PIN wherever they are edited from. A new
            // surface must not become a way around parental control. Read now,
            // for the same reason PushApp does: this and the panel that sent the
            // edit have to agree about whether a PIN exists, and a flag that
            // updates once a minute cannot promise that.
            if (!PinIsSet())
            {
                app.DailyLimitMinutes = Math.Max(0, edit.DailyLimitMinutes);
                app.StrictFocusMode = edit.StrictFocusMode;
            }

            if (app.IsAction)
            {
                app.ActionType = Math.Clamp(edit.ActionType, 1, 3);
                app.ActionPayload = edit.ActionPayload ?? string.Empty;
            }

            if (edit.HotkeySequence != null)
            {
                app.HotkeySequence = edit.HotkeySequence;

                // Kept in step with the sequence rather than stored from
                // whatever the client happened to send, so the two can never
                // describe different combinations.
                app.HotkeyDisplayText = HotkeyText.Describe(edit.HotkeySequence);
                _viewModel.RecompileHotkeys();
            }

            _viewModel.SaveDatabase();
            PushState();
        }

        /// <summary>
        /// Remove an entry for good.
        ///
        /// This used to take the app out of ManagedApps and call SaveDatabase(),
        /// which looks like it deletes and does not: ManagedApps is an
        /// ObservableCollection, not the DbSet, so removing from it tells EF
        /// nothing -- the row stays tracked as Unchanged and SaveChanges writes
        /// no delete for it. The entry vanished from the window and came back on
        /// the next launch, which is the worst shape a bug can take: it looks
        /// like it worked, and only disagrees with you tomorrow.
        ///
        /// It read as correct because every *add* in this app pairs the
        /// collection with the DbSet at the call site, and the collection's
        /// CollectionChanged handler then calls SaveChanges -- so adding through
        /// the collection alone does persist, and removing through it does not.
        ///
        /// Routed through the view model's own command rather than repairing it
        /// here, for the same reason settings are: that method already pairs the
        /// two, and a second copy of the pairing is a second thing to get wrong.
        /// </summary>
        private void DeleteApp(string id)
        {
            var app = FindApp(id);
            if (app == null) return;

            _viewModel.RemoveApplicationCommand.Execute(app);
            _viewModel.RecompileHotkeys();
            PushState();
        }

        /// <summary>
        /// Move an entry up or down. OrderIndex is also the order startup apps
        /// are opened in, so this is not merely cosmetic; the whole list is
        /// renumbered afterwards because entries added over time can share an
        /// index or leave gaps, and swapping two equal values does nothing.
        /// </summary>
        private void ReorderApp(string id, int delta)
        {
            var app = FindApp(id);
            if (app == null || delta == 0) return;

            var ordered = _viewModel.ManagedApps.OrderBy(a => a.OrderIndex).ToList();
            int from = ordered.IndexOf(app);
            int to = from + delta;
            if (from < 0 || to < 0 || to >= ordered.Count) return;

            ordered.RemoveAt(from);
            ordered.Insert(to, app);
            for (int i = 0; i < ordered.Count; i++) ordered[i].OrderIndex = i;

            _viewModel.SaveDatabase();
            PushState();
        }

        /// <summary>
        /// Both of these defer to the view model's existing commands rather than
        /// building an entry here. A managed app has to be added to the
        /// DbContext and saved before it joins ManagedApps, or it never gets an
        /// Id and never reaches the database -- which is exactly what the first
        /// version of this did: the new action appeared in the list and was gone
        /// on restart. One persistence path, not two.
        /// </summary>
        private void CreateAction()
        {
            if (!_viewModel.AddCustomActionCommand.CanExecute(null)) return;
            _viewModel.AddCustomActionCommand.Execute(null);

            PushState();
            var created = _viewModel.ManagedApps.LastOrDefault();
            if (created != null) PushApp(created.Id.ToString());
        }

        private void BrowseForApp()
        {
            // The one place the flag is still needed: the file dialog takes the
            // foreground, and the palette would otherwise dismiss itself the
            // instant it opened. Released in a finally so a cancelled or failed
            // dialog cannot leave the window permanently undismissable, which is
            // what the first version of this did.
            _pinned = true;
            try
            {
                if (_viewModel.AddCustomFileCommand.CanExecute(null))
                    _viewModel.AddCustomFileCommand.Execute(null);
                PushState();
            }
            finally
            {
                _pinned = false;
            }
        }

        // ------------------------------------------------------------------
        // Scanner
        // ------------------------------------------------------------------

        // The last scan's results. The page sends back paths rather than
        // indices, so a re-scan between showing and choosing cannot silently
        // add the wrong application.
        private List<AppItemModel> _scanned = new();

        private async Task RunScanAsync()
        {
            if (Web.CoreWebView2 == null) return;

            Web.CoreWebView2.PostWebMessageAsJson("{\"type\":\"show-scanner\"}");
            PushScan(scanning: true);

            List<AppItemModel> found;
            try
            {
                found = await AppScannerService.GetInstalledAppsAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Scan failed: {ex.Message}");
                found = new List<AppItemModel>();
            }

            // Anything already managed is not a discovery; showing it only
            // invites adding a duplicate.
            var managed = _viewModel.ManagedApps
                .Where(a => !string.IsNullOrEmpty(a.ExecutablePath))
                .Select(a => a.ExecutablePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            _scanned = found
                .Where(a => !string.IsNullOrEmpty(a.ExecutablePath) && !managed.Contains(a.ExecutablePath))
                .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            PushScan(scanning: false);
        }

        private void PushScan(bool scanning)
        {
            if (Web.CoreWebView2 == null) return;

            var payload = new
            {
                type = "scan",
                scan = new
                {
                    scanning,
                    apps = _scanned.Select(a => new
                    {
                        name = a.Name,
                        path = a.ExecutablePath,
                        packaged = !string.IsNullOrWhiteSpace(a.PackagedAppId)
                    }).ToList()
                }
            };

            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        private void AddScanned(List<string> paths)
        {
            if (paths == null || paths.Count == 0) return;

            var wanted = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var app in _scanned.Where(a => wanted.Contains(a.ExecutablePath)).ToList())
            {
                // SaveDetectedApp is the one path that adds to the DbContext,
                // saves, and only then joins ManagedApps. An entry added
                // straight to the collection never gets an Id and never reaches
                // the database.
                if (_viewModel.SaveDetectedAppCommand.CanExecute(app))
                    _viewModel.SaveDetectedAppCommand.Execute(app);
            }

            _scanned = _scanned.Where(a => !wanted.Contains(a.ExecutablePath)).ToList();
            PushState();
            PushScan(scanning: false);
        }

        /// <summary>
        /// Add an application FastApp has been tracking but was never told
        /// about.
        ///
        /// The logs hold a process name and nothing else, so the executable has
        /// to be found: from the running process if it happens to be open, and
        /// otherwise from a scan of what is installed. When neither answers,
        /// say so and open the file picker rather than adding a broken entry --
        /// an app with no path cannot be launched, and would sit in the list
        /// looking configured.
        /// </summary>
        private async void AddTracked(string trackedName)
        {
            if (string.IsNullOrWhiteSpace(trackedName)) return;

            string path = TrackedApps.ResolvePath(trackedName);

            if (path == null)
            {
                // Scanning the Start menu and the Store takes a second or two,
                // and it happens after a click that otherwise shows nothing.
                Notify($"Looking for {trackedName}…");

                List<string> installed;
                try
                {
                    var found = await AppScannerService.GetInstalledAppsAsync();
                    installed = found.Select(a => a.ExecutablePath).ToList();
                }
                catch
                {
                    installed = new List<string>();
                }

                path = TrackedApps.ResolvePath(trackedName, installed);
            }

            if (path == null)
            {
                Notify($"FastApp could not find where {trackedName} is installed. Pick it yourself.");
                BrowseForApp();
                return;
            }

            if (_viewModel.ManagedApps.Any(a =>
                    string.Equals(a.ExecutablePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                Notify($"{trackedName} is already in your list.");
                return;
            }

            // Named after the tracked name rather than something friendlier:
            // the tracker keys its logs on the executable name, so calling it
            // anything else here would start a second history alongside the one
            // this app already has.
            var entry = new AppItemModel
            {
                Name = trackedName,
                ExecutablePath = path,
                Category = "Other",
                OrderIndex = _viewModel.ManagedApps.Count
            };

            // SaveDetectedApp is the one path that adds to the DbContext, saves,
            // and only then joins ManagedApps. An entry added straight to the
            // collection never gets an Id and never reaches the database.
            if (_viewModel.SaveDetectedAppCommand.CanExecute(entry))
                _viewModel.SaveDetectedAppCommand.Execute(entry);

            PushState();
            Notify($"{trackedName} added.");
        }

        private void Notify(string text)
        {
            var payload = new { type = "toast", text };
            Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        // ------------------------------------------------------------------
        // Extend time
        //
        // Replaces a WinForms dialog. The reason it exists at all is that the
        // web dashboard's version is useless in the case that matters most --
        // when the app being limited IS the browser, or a browser is off limits
        // entirely -- so it has to be reachable from FastApp's own window.
        // ------------------------------------------------------------------

        private void ShowExtend()
        {
            PushExtend();
            Web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"show-extend\"}");
        }

        private void PushExtend()
        {
            if (Web.CoreWebView2 == null) return;

            var (today, _) = TodayUsage.Read();
            bool hasPin;
            try
            {
                using var db = new AppDbContext();
                hasPin = PinService.GetPinInfo(db).HasPin;
            }
            catch
            {
                // Unreadable means unverifiable, and granting without a check is
                // the one outcome this feature must never produce.
                hasPin = false;
            }

            var apps = _viewModel.ManagedApps
                .Where(a => a.DailyLimitMinutes > 0)
                .OrderBy(a => a.DisplayNamePrimary)
                .Select(a => new
                {
                    id = a.Id.ToString(),
                    name = a.DisplayNamePrimary,
                    limitMinutes = a.DailyLimitMinutes,
                    usedToday = today.TryGetValue(a.Name, out var span) ? (int)span.TotalMinutes : 0,
                    bonusToday = a.BonusMinutesDate?.Date == DateTime.Today ? a.TodayBonusMinutes : 0
                })
                .ToList();

            var payload = new { type = "extend", extend = new { apps, hasPin } };
            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        private void GrantExtension(string id, int minutes, string pin)
        {
            var app = FindApp(id);
            if (app == null) { ExtendResult(false, "That app is no longer in the list."); return; }
            if (minutes <= 0) { ExtendResult(false, "Pick how much time to grant."); return; }

            bool verified;
            try
            {
                using var db = new AppDbContext();
                var (hasPin, salt, hash) = PinService.GetPinInfo(db);
                if (!hasPin) { ExtendResult(false, "No PIN is set. Set one in Settings first."); return; }
                verified = PinService.VerifyPin(pin, salt, hash);
            }
            catch (Exception ex)
            {
                ExtendResult(false, $"The PIN could not be checked: {ex.Message}");
                return;
            }

            if (!verified) { ExtendResult(false, "That PIN is not right."); return; }

            // The same message the dashboard's /api/extend-limit sends, so both
            // routes land in one handler and cannot drift apart.
            WeakReferenceMessenger.Default.Send(
                new ViewModels.GrantExtensionCommand(app.Name, minutes));

            ExtendResult(true, $"{app.DisplayNamePrimary} has {minutes} more minutes today.");

            // Re-read so the usage line reflects the grant that just happened.
            Dispatcher.BeginInvoke(new Action(PushExtend));
        }

        /// <summary>
        /// Change an app's daily limit from the app panel, against the PIN.
        ///
        /// The limit was editable only from the dashboard, which reaches the
        /// same database, in this same process, through an HTTP call to
        /// localhost that lands back here. That detour is a poor answer when
        /// the app being limited is the browser you would have to open to make
        /// it.
        ///
        /// Verified here rather than trusted from the page, for the same reason
        /// SaveApp refuses to write limits at all while a PIN exists: a new
        /// surface must not become a way around parental control. Minutes of
        /// zero is how "no limit" is spelled everywhere else, so the switch
        /// being off arrives as zero rather than as a flag of its own.
        /// </summary>
        private void SaveLimit(string id, int minutes, bool force, string pin)
        {
            var app = FindApp(id);
            if (app == null) { LimitResult(false, "That app is no longer in the list."); return; }

            minutes = Math.Max(0, minutes);

            try
            {
                using var db = new AppDbContext();
                var (hasPin, salt, hash) = PinService.GetPinInfo(db);

                // No PIN means nothing to check: the page saves these as you
                // type in that case and never asks, so arriving here at all is
                // unusual, but refusing would be the wrong answer.
                if (hasPin && !PinService.VerifyPin(pin, salt, hash))
                {
                    LimitResult(false, "That PIN is not right.");
                    return;
                }
            }
            catch (Exception ex)
            {
                LimitResult(false, $"The PIN could not be checked: {ex.Message}");
                return;
            }

            // The same message the dashboard's /api/update-limit sends, so both
            // routes land in one handler and cannot drift apart.
            WeakReferenceMessenger.Default.Send(
                new ViewModels.UpdateLimitCommand(app.Name, minutes, force));

            LimitResult(true, minutes > 0
                ? $"Limited to {minutes} minutes a day."
                : "Limit removed.");

            // The handler applies the change on the dispatcher, so the panel is
            // re-read after it rather than alongside it.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                PushState();
                PushApp(id);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>
        /// Set or change the parental PIN from the desktop app.
        ///
        /// This could only be done in the dashboard, and the dashboard's own
        /// rule is that changing a PIN does not require the old one, because
        /// "dashboard access is already the trust boundary here". That reasoning
        /// does not survive the move: this window opens to whoever presses the
        /// hotkey. Copying the rule would have meant anyone at the keyboard
        /// could set a fresh PIN and lift every limit with it, which is not a
        /// weaker control than the one that exists, it is no control at all.
        ///
        /// So here the current PIN is required. That is deliberately stricter
        /// than the other surface rather than merely different, and it is the
        /// reason this exists at all: extending time already lives in this
        /// window precisely because the browser may be the thing being limited,
        /// and the PIN it asks for could only be set somewhere unreachable.
        /// </summary>
        private void SavePin(string currentPin, string newPin)
        {
            if (string.IsNullOrEmpty(newPin) || newPin.Length < 4)
            {
                PinResult(false, "A PIN needs at least four characters.");
                return;
            }

            try
            {
                using var db = new AppDbContext();
                var (hasPin, salt, hash) = PinService.GetPinInfo(db);

                if (hasPin && !PinService.VerifyPin(currentPin, salt, hash))
                {
                    PinResult(false, "That is not the current PIN.");
                    return;
                }

                var (newSalt, newHash) = PinService.HashPin(newPin);
                AppSettingsStore.Set("ParentPinSalt", newSalt);
                AppSettingsStore.Set("ParentPinHash", newHash);

                PinResult(true, hasPin ? "PIN changed." : "PIN set. Limits now ask for it.");
            }
            catch (Exception ex)
            {
                PinResult(false, $"The PIN could not be saved: {ex.Message}");
                return;
            }

            AfterPinChange();
        }

        /// <summary>
        /// Take the PIN off, which the dashboard cannot do at all: it can set
        /// one and change one, and there is no way back short of editing the
        /// database. Requires the current PIN for the same reason as above.
        /// </summary>
        private void RemovePin(string currentPin)
        {
            try
            {
                using var db = new AppDbContext();
                var (hasPin, salt, hash) = PinService.GetPinInfo(db);

                if (!hasPin) { PinResult(false, "There is no PIN to remove."); return; }
                if (!PinService.VerifyPin(currentPin, salt, hash))
                {
                    PinResult(false, "That is not the current PIN.");
                    return;
                }

                // Emptied rather than deleted: GetPinInfo reads an empty value as
                // no PIN, and AppSettingsStore has no delete to add for this.
                AppSettingsStore.Set("ParentPinSalt", string.Empty);
                AppSettingsStore.Set("ParentPinHash", string.Empty);

                PinResult(true, "PIN removed. Limits can be changed without one.");
            }
            catch (Exception ex)
            {
                PinResult(false, $"The PIN could not be removed: {ex.Message}");
                return;
            }

            AfterPinChange();
        }

        /// <summary>
        /// Whether limits are locked has just changed, and two surfaces are
        /// showing the old answer: the settings page and any app panel behind
        /// it. Both are told.
        /// </summary>
        private void AfterPinChange()
        {
            PushSettings();
            PushState();
        }

        private void PinResult(bool ok, string text)
        {
            var payload = new { type = "pin-result", value = ok, text };
            Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        /// <summary>
        /// Record a new combination for summoning the palette.
        ///
        /// Refused if an app already answers to it. Both this and the per-app
        /// hotkeys are matched against the same key press, so a collision would
        /// fire the app and open the palette at once, and the person who set it
        /// would have no way of knowing which they had asked for.
        /// </summary>
        private void SavePaletteHotkey(string sequence)
        {
            if (string.IsNullOrWhiteSpace(sequence))
            {
                MainWindow.SetPaletteHotkey(MainWindow.DefaultPaletteHotkey);
                HotkeyResult(true, $"Back to {MainWindow.PaletteHotkeyDisplay}.");
                PushSettings();

                // Same as the branch below: the tray quotes the combination.
                _mainWindow ??= System.Windows.Application.Current.MainWindow as MainWindow;
                _mainWindow?.RefreshTrayHotkey();
                return;
            }

            var taken = _viewModel.ManagedApps.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.HotkeySequence)
                && SameCombination(a.HotkeySequence, sequence));

            if (taken != null)
            {
                HotkeyResult(false, $"{taken.DisplayNamePrimary} already uses that combination.");
                return;
            }

            MainWindow.SetPaletteHotkey(sequence);
            HotkeyResult(true, $"Press {MainWindow.PaletteHotkeyDisplay} to open FastApp.");
            PushSettings();

            // The tray tooltip and its first menu line both quote the
            // combination, and both were built at login.
            _mainWindow ??= System.Windows.Application.Current.MainWindow as MainWindow;
            _mainWindow?.RefreshTrayHotkey();
        }

        /// <summary>
        /// Whether two stored sequences mean the same key press. Compared as
        /// sets of names, because "LeftCtrl,Space" and "Space,LeftCtrl" are one
        /// combination recorded in two orders.
        /// </summary>
        private static bool SameCombination(string left, string right)
        {
            static HashSet<string> Split(string sequence) =>
                new((sequence ?? string.Empty)
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(part => part.Trim()),
                    StringComparer.OrdinalIgnoreCase);

            return Split(left).SetEquals(Split(right));
        }

        private void HotkeyResult(bool ok, string text)
        {
            var payload = new { type = "palette-hotkey-result", value = ok, text };
            Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        private void LimitResult(bool ok, string text)
        {
            var payload = new { type = "limit-result", value = ok, text };
            Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        private void ExtendResult(bool ok, string text)
        {
            var payload = new { type = "extend-result", value = ok, text };
            Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        // ------------------------------------------------------------------
        // Settings
        // ------------------------------------------------------------------

        private void ShowManage() =>
            Web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"show-manage\"}");

        private void ShowSettings()
        {
            // Both of these are fetched lazily by the view model, and both used
            // to be triggered by switching to the old Settings tab. That tab is
            // gone, so opening Settings is what has to ask for them now --
            // without this the release notes were simply never loaded and the
            // card sat empty forever.
            _ = _viewModel.LoadWhatsNewAsync().ContinueWith(_ =>
                Dispatcher.BeginInvoke(new Action(PushSettings)));

            _ = _viewModel.LoadRollbackVersionsAsync().ContinueWith(_ =>
                Dispatcher.BeginInvoke(new Action(PushSettings)));

            PushSettings();
            Web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"show-settings\"}");
        }

        private void PushSettings()
        {
            if (Web.CoreWebView2 == null) return;

            var payload = new
            {
                type = "settings",
                settings = new
                {
                    launchOnStartup = _viewModel.LaunchOnSystemStartup,
                    startupBusy = _viewModel.IsStartupToggleBusy,
                    hasStartupConflict = _viewModel.HasStartupConflict,
                    startupConflictText = _viewModel.StartupConflictText,

                    enableOsd = _viewModel.EnableOsd,
                    showAutoLaunchProgress = _viewModel.ShowAutoLaunchProgress,
                    showAfkBar = _viewModel.ShowAfkBar,

                    // The choice, not the outcome: the picker has to be able to
                    // show Follow Windows as selected while the app is dark.
                    themePreference = Services.SystemTheme.Preference,
                    systemIsLight = Services.SystemTheme.IsLight,

                    hasPin = PinIsSet(),

                    // Read straight from the store rather than a view-model
                    // property: the tracker re-reads this from the database on
                    // every flush, so there is nothing in memory to keep in step.
                    captureWindowTitles = AppSettingsStore.GetBool("CaptureWindowTitles", false),
                    performanceLogging = Services.PerfLog.Enabled,
                    keepSpicetify = AppSettingsStore.GetBool(Services.SpicetifyGuard.SettingKey, false),

                    paletteHotkey = MainWindow.PaletteHotkeyDisplay,
                    paletteHotkeyIsDefault =
                        MainWindow.PaletteHotkeySequence == MainWindow.DefaultPaletteHotkey,

                    notificationsEnabled = _viewModel.NotificationsEnabled,
                    quietHoursEnabled = _viewModel.QuietHoursEnabled,
                    quietHoursFrom = _viewModel.QuietHoursFrom,
                    quietHoursTo = _viewModel.QuietHoursTo,

                    afkThresholdMinutes = _viewModel.AfkThresholdMinutes,
                    passiveMediaGraceMinutes = _viewModel.PassiveMediaGraceMinutes,

                    dashboardStatus = _viewModel.DashboardStatusText,
                    dashboardRunning = DashboardServerService.IsRunning,

                    version = _viewModel.UpdateVersionText,
                    updateStatus = _viewModel.UpdateStatusText,
                    checkingForUpdates = _viewModel.IsCheckingForUpdates,
                    updateReady = _viewModel.IsUpdateReadyToApply,

                    whatsNew = _viewModel.WhatsNewText,
                    hasWhatsNew = _viewModel.HasWhatsNew,

                    rollbackVersions = _viewModel.RollbackVersions.ToList(),
                    selectedRollback = _viewModel.SelectedRollbackVersion,
                    rollbackWarning = _viewModel.RollbackWarningText,
                    rollbackStatus = _viewModel.RollbackStatusText,
                    hasRollbackVersions = _viewModel.HasRollbackVersions,
                    rollbackBusy = _viewModel.IsRollbackBusy
                }
            };

            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        /// <summary>
        /// Setting changes go through the view model's own properties, never
        /// around them: each one carries the persistence and side effects
        /// (writing the AppSettings row, re-applying quiet hours, prompting for
        /// elevation) that the WPF settings tab already relies on.
        /// </summary>
        private void ApplySetting(string key, bool value, string text)
        {
            switch (key)
            {
                case "launchOnStartup": _viewModel.LaunchOnSystemStartup = value; break;
                case "enableOsd": _viewModel.EnableOsd = value; break;
                case "showAutoLaunchProgress": _viewModel.ShowAutoLaunchProgress = value; break;
                case "showAfkBar": _viewModel.ShowAfkBar = value; break;
                case "notificationsEnabled": _viewModel.NotificationsEnabled = value; break;
                case "quietHoursEnabled": _viewModel.QuietHoursEnabled = value; break;
                case "quietHoursFrom": _viewModel.QuietHoursFrom = text ?? string.Empty; break;
                case "quietHoursTo": _viewModel.QuietHoursTo = text ?? string.Empty; break;

                // Sent as text like the quiet-hours times. The view model clamps
                // to its allowed range and keeps the grace period >= threshold;
                // an unparseable value is left as it was.
                case "afkThresholdMinutes":
                    if (int.TryParse(text, System.Globalization.NumberStyles.Integer,
                                     System.Globalization.CultureInfo.InvariantCulture, out int afkMin))
                        _viewModel.AfkThresholdMinutes = afkMin;
                    break;
                case "passiveMediaGraceMinutes":
                    if (int.TryParse(text, System.Globalization.NumberStyles.Integer,
                                     System.Globalization.CultureInfo.InvariantCulture, out int graceMin))
                        _viewModel.PassiveMediaGraceMinutes = graceMin;
                    break;
                case "selectedRollback": _viewModel.SelectedRollbackVersion = text; break;

                // Not a view-model property for the reason given in PushSettings.
                // Written through AppSettingsStore, which inserts or replaces --
                // the dashboard's own endpoint only updates, so it does nothing
                // at all on an installation whose row was never created.
                case "captureWindowTitles":
                    AppSettingsStore.SetBool("CaptureWindowTitles", value);
                    break;
                case "performanceLogging":
                    Services.PerfLog.SetEnabled(value);
                    break;
                case "keepSpicetify":
                    AppSettingsStore.SetBool(Services.SpicetifyGuard.SettingKey, value);
                    break;

                // Not a view-model property: this one is drawn by four surfaces
                // that have no view model between them -- the window, the tray
                // menu and the two overlays -- so SystemTheme is where it lives
                // and where the change is announced from.
                case "theme":
                    Services.SystemTheme.SetPreference(text);
                    PushTheme();
                    break;
                default: return;
            }

            // Some of these are answered asynchronously (the startup toggle
            // waits on a UAC prompt), so reflect the truth shortly after rather
            // than trusting what was just sent.
            Dispatcher.BeginInvoke(new Action(PushSettings),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private void RunSettingsCommand(string id)
        {
            switch (id)
            {
                case "fix-startup":
                    Execute(_viewModel.FixStartupRegistrationCommand);
                    break;
                case "check-updates":
                    Execute(_viewModel.CheckForUpdatesCommand);
                    break;
                case "apply-update":
                    Execute(_viewModel.ApplyPendingUpdateCommand);
                    break;
                case "rollback":
                    Execute(_viewModel.RollBackCommand);
                    break;
                case "save-diagnostics":
                    Services.PerfLog.SaveReportAndReveal();
                    break;
                case "open-release-notes":
                    OpenDashboard("?settings=whatsnew");
                    break;

                // Asked for by the page when it needs the stored values back,
                // such as after abandoning a hotkey recording.
                case "refresh":
                    PushSettings();
                    return;

                case "open-dashboard":
                    HidePalette();
                    OpenExternally(DashboardAccess.LaunchUrl());
                    return;
                default:
                    return;
            }

            // Nothing to poll: OnViewModelChanged pushes whenever the view model
            // moves, for as long as these take.
        }

        /// <summary>
        /// Run a view-model command, with auto-hide suspended for as long as it
        /// might be holding a dialog up.
        ///
        /// An async command runs synchronously as far as its first await, and
        /// every dialog these raise -- the rollback confirmation, the elevation
        /// prompt -- comes before that, so the flag covers the modal exactly.
        /// </summary>
        private void Execute(System.Windows.Input.ICommand command)
        {
            if (command == null || !command.CanExecute(null)) return;

            _modalOpen = true;
            try { command.Execute(null); }
            finally { _modalOpen = false; }
        }

        private void OnHotkeyCaptureProgress(string text)
        {
            var payload = new { type = "hotkey-progress", text };
            Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        private void BeginCapture()
        {
            _mainWindow ??= System.Windows.Application.Current.MainWindow as MainWindow;
            if (_mainWindow == null) return;

            if (!_captureHooked)
            {
                _mainWindow.HotkeyCaptured += OnHotkeyCaptured;
                _mainWindow.HotkeyCaptureProgress += OnHotkeyCaptureProgress;
                _captureHooked = true;
            }
            _mainWindow.BeginHotkeyCapture();
        }

        private void OnHotkeyCaptured(string sequence, string display)
        {
            if (Web.CoreWebView2 == null) return;
            var payload = new { type = "hotkey-captured", sequence, display };
            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        /// <summary>
        /// Take the size the page asked for, but only while this window is on
        /// screen.
        ///
        /// A WebView2 whose host window is resized while hidden does not lay
        /// its page out again, and showing the window afterwards does not fix
        /// it either. Measured, rather than guessed at:
        ///
        ///   window 820x560, shown        page = 820x560
        ///   resized to 760 while hidden  page = 820x560
        ///   shown again (window is 760)  page = 820x560
        ///   resized to 640 while visible page = 820x640
        ///
        /// So a state push arriving while the palette was down left the window
        /// tall and the page still drawn for the old height: a clipped list
        /// with empty space under it. And it stuck, because fitWindow remembers
        /// what it last asked for and will not ask twice.
        ///
        /// Dropped rather than queued. The page re-fits on every summon, so the
        /// correct size arrives a moment after the window is up, and applying a
        /// stale one on the way in would only put the same mismatch back.
        /// </summary>
        private void ResizeTo(int width, int height)
        {
            if (width <= 0 || height <= 0 || !IsVisible) return;

            // Kept centred on whichever screen it is on, so a taller view grows
            // in both directions rather than pushing off the bottom.
            double centreX = Left + Width / 2, centreY = Top + Height / 2;
            Width = width;
            Height = height;
            Left = centreX - width / 2.0;
            Top = centreY - height / 2.0;
        }

        private AppItemModel FindApp(string id) =>
            int.TryParse(id, out int parsed)
                ? _viewModel.ManagedApps.FirstOrDefault(a => a.Id == parsed)
                : null;

        /// <summary>
        /// When each app was last in the foreground, newest session per app.
        ///
        /// Bounded to the last 60 days rather than grouping the whole table:
        /// anything older is not "recent" by any reading, and the palette is
        /// summoned constantly enough that this query should stay small.
        /// IX_SessionLogs_AppName_StartTime covers it.
        /// </summary>
        private static Dictionary<string, DateTime> ReadLastUsed()
        {
            var last = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            try
            {
                DateTime cutoff = DateTime.Now.AddDays(-60);
                using var db = new AppDbContext();
                var rows = db.SessionLogs.AsNoTracking()
                    .Where(s => s.StartTime >= cutoff)
                    .GroupBy(s => s.AppName)
                    .Select(g => new { Name = g.Key, Last = g.Max(x => x.StartTime) })
                    .ToList();

                foreach (var row in rows)
                {
                    if (!string.IsNullOrEmpty(row.Name)) last[row.Name] = row.Last;
                }
            }
            catch
            {
                // No history simply means no ordering preference; the list falls
                // back to the order shown in Manage.
            }
            return last;
        }

        // Bumped on every push, so a result that finishes after a newer push has
        // started is dropped instead of overwriting fresher data.
        private int _pushVersion;

        /// <summary>
        /// Send the palette its whole state.
        ///
        /// The reads (today's usage, last-used times, the process table, the
        /// category map, the apps you use but have not added) all hit the
        /// database or the OS, and none of them need the UI thread. They used to
        /// run right here, on it: a 60-100 ms freeze on every summon, and since
        /// the global keyboard hook shares this thread, a hitch in typing
        /// everywhere else for the same 60-100 ms. They now run on the pool and
        /// only the finished payload is built and posted back on this thread.
        /// </summary>
        private void PushState() => _ = PushStateAsync();

        private async Task PushStateAsync()
        {
            if (Web.CoreWebView2 == null) return;

            int version = ++_pushVersion;
            var managedNames = _viewModel.ManagedApps.Select(a => a.Name).ToList();

            try
            {
            long perfPush = Services.PerfLog.Stamp();
            var data = await Task.Run(() => new
            {
                Usage = TodayUsage.Read(),
                LastUsed = ReadLastUsed(),
                // One pass over the process table for the whole list, rather than
                // one per row. This used to be hardcoded false, which meant the
                // palette never once offered to focus an app it could see was
                // already open -- it only ever offered to launch it again.
                WindowOwners = RunningApps.WindowOwners(),
                Categories = CategoryMap.Build(),
                Trackable = TrackedApps.Unmanaged(managedNames)
                    .Select(c => new { name = c.Name, minutes = c.Minutes })
                    .ToList()
            });

            Services.PerfLog.Done("palette.pushstate", perfPush, 300);

            // A newer push has started (or the window is gone); its answer wins.
            if (version != _pushVersion || Web.CoreWebView2 == null) return;

            var (today, focusTotal) = data.Usage;
            var lastUsed = data.LastUsed;
            var windowOwners = data.WindowOwners;
            var categories = data.Categories;

            // Where each auto-launching app falls in the launch sequence. Its
            // position, not its OrderIndex: OrderIndex spans every managed app,
            // so an app that starts fourth in a list of eight is "1st" if the
            // three above it do not launch at login. The number people care
            // about is when it starts, not where it sits.
            var startupOrder = _viewModel.ManagedApps
                .Where(a => a.LaunchOnStartup)
                .OrderBy(a => a.OrderIndex)
                .Select((a, index) => new { a.Id, Position = index + 1 })
                .ToDictionary(x => x.Id, x => x.Position);

            var apps = _viewModel.ManagedApps
                .OrderBy(a => a.OrderIndex)
                .Select(a =>
                {
                    int usedToday = today.TryGetValue(a.Name, out var span)
                        ? (int)span.TotalMinutes
                        : 0;
                    int bonus = a.BonusMinutesDate?.Date == DateTime.Today ? a.TodayBonusMinutes : 0;

                    return new
                    {
                        id = a.Id.ToString(),
                        name = a.DisplayNamePrimary,
                        category = CategoryMap.For(categories, a.Name),
                        hotkey = string.IsNullOrWhiteSpace(a.HotkeySequence)
                            ? null
                            : HotkeyText.Describe(a.HotkeySequence),
                        // Never shown before, and only this app can know it: a
                        // binding used twice in two months is not earning its keys.
                        hotkeyUses = a.HotkeyTriggerCount,
                        autoStart = a.LaunchOnStartup,
                        startupPosition = startupOrder.TryGetValue(a.Id, out var position) ? position : 0,
                        limitMinutes = a.DailyLimitMinutes,
                        limitRemaining = a.DailyLimitMinutes > 0
                            ? a.DailyLimitMinutes + bonus - usedToday
                            : 0,
                        isAction = a.IsAction,
                        lastUsed = lastUsed.TryGetValue(a.Name, out var seen) ? seen.Ticks : 0L,
                        today = span > TimeSpan.Zero ? FormatSpan(span) : "",
                        running = !a.IsAction && RunningApps.IsRunning(windowOwners, a.ExecutablePath)
                    };
                })
                .ToList();

            var commands = new List<object>
            {
                new { id = "manage",    title = "Manage applications", hint = "add, reorder, remove" },
                new { id = "scan",      title = "Scan for new applications", hint = "Start menu + Store" },
                new { id = "settings",  title = "Settings", hint = (string)null },
                new { id = "extend",    title = "Extend app time", hint = "needs your PIN" },
                _viewModel.IsTrackingPaused
                    ? new { id = "resume", title = "Resume tracking", hint = (string)_viewModel.PauseDescription }
                    : new { id = "pause",  title = "Pause tracking", hint = (string)"for 30 minutes" },
                new { id = "dashboard", title = "Open statistics dashboard", hint = "opens in browser ↗" }
            };

            // Sent whole rather than queried per keystroke: it is a few hundred
            // names, it changes about as often as you use a new program, and a
            // round trip per character would make the search feel worse than
            // not having it.
            var trackable = data.Trackable;

            var payload = new
            {
                type = "state",
                state = new
                {
                    apps,
                    trackable,
                    commands,
                    focusToday = FormatSpan(focusTotal),
                    tracking = !_viewModel.IsTrackingPaused,
                    trackingText = _viewModel.PauseDescription,

                    // Things the first screen should raise rather than bury in
                    // Settings. Both are already detected; neither was shown
                    // anywhere you would look.
                    attention = new
                    {
                        startupConflict = _viewModel.HasStartupConflict,
                        startupConflictText = _viewModel.StartupConflictText,
                        updateReady = _viewModel.IsUpdateReadyToApply
                    }
                }
            };

            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));

            // With the state, so a page that has only just finished loading is
            // stamped by the first push it ever receives rather than staying on
            // the CSS default until something else changes.
            PushTheme();
            }
            catch (Exception ex)
            {
                // A failed refresh leaves the palette showing the last state it
                // had, which is far better than an exception on a fire-and-forget task.
                System.Diagnostics.Debug.WriteLine($"PushState failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Stamp the resolved theme onto the page.
        ///
        /// The page used to read prefers-color-scheme, which answers for
        /// Windows and nothing else. Now that the theme can be overridden in
        /// Settings, the OS is no longer the authority on it -- so the host,
        /// which is, says which of the two to draw and the page stops guessing.
        /// Sent as its own message rather than folded into the state payload
        /// because it also has to arrive when nothing else changed: someone
        /// switching Windows to light with the palette already open.
        /// </summary>
        private void PushTheme()
        {
            if (Web.CoreWebView2 == null) return;

            var payload = new { type = "theme", theme = Services.SystemTheme.IsLight ? "light" : "dark" };
            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOptions));
        }

        private static string FormatSpan(TimeSpan span) =>
            span.TotalHours >= 1
                ? $"{(int)span.TotalHours}h {span.Minutes:00}m"
                : $"{span.Minutes}m";

        // ------------------------------------------------------------------
        // Window behaviour
        // ------------------------------------------------------------------

        /// <summary>
        /// Build the WebView2 and render the palette once, invisibly, so the
        /// first real summon is a Show() rather than a browser start-up.
        /// </summary>
        private readonly TaskCompletionSource<bool> _firstPaint = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task PrewarmAsync()
        {
            // Shown unactivated and transparent purely to give the WebView2 a
            // visual tree to initialise in; the user never sees this.
            // Parked off-screen rather than hidden behind Opacity = 0: a WPF
            // window with fractional opacity is drawn through UpdateLayeredWindow,
            // the same software path AllowsTransparency puts it on, and a
            // WebView2 renders nothing there. Moving it off the desktop keeps
            // the window on the hardware path while still being unseen.
            _allowAutoHide = false;
            ShowActivated = false;
            Left = -32000;
            Top = -32000;
            Show();
            Services.PerfLog.Milestone("palette.shown");
            long perfPrewarm = Services.PerfLog.Stamp();
            await InitialiseAsync();

            // InitialiseAsync returns once navigation has been STARTED, not
            // finished. Hiding here meant the page loaded while hidden and was
            // never painted, so the first open was also its first paint: about
            // 150ms of an empty window and a stuttering animation, measured,
            // against 1-5ms for every open after it. Wait for the page to report
            // a drawn frame. Bounded, so a page that never says so cannot leave
            // the prewarm hanging.
            bool painted = await Task.WhenAny(_firstPaint.Task, Task.Delay(3000)) == _firstPaint.Task;
            Services.PerfLog.Done("palette.prewarm", perfPrewarm, 1500, painted ? "painted" : "timeout");

            Hide();
            ShowActivated = true;
        }

        /// <summary>
        /// Put the window in the middle of the primary screen's work area.
        ///
        /// This used to be WindowStartupLocation="CenterScreen", which meant
        /// the palette was centred as a side effect of the prewarm being
        /// visible: WPF placed it on that first Show, and every later summon
        /// inherited whatever position was left behind. With the prewarm now
        /// genuinely off the desktop there is nothing to inherit, so the
        /// position is set on each summon instead. ResizeTo keeps it centred
        /// from there as the view changes.
        ///
        /// The work area rather than the full screen, which is what
        /// CenterScreen used: measured at (550, 236) for an 820x560 window on a
        /// 1920x1080 display, and the full screen height would have put it 24px
        /// low by ignoring the taskbar.
        /// </summary>
        private void CentreOnScreen()
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;
        }

        // Auto-hide-on-deactivate is what makes this a palette rather than a
        // window, but it must not fire during the show itself.
        //
        // Arming on OnActivated was not enough, and in fact defeated the delay
        // below: activation lands within a millisecond or two of Show(), so the
        // window was armed almost immediately and then dismissed itself on the
        // very next deactivation -- which routinely arrives while the summon is
        // still settling. Taking the foreground from another process, and the
        // hotkey's own keys coming back up, both produce one. The window
        // appeared and vanished, and looked like a hotkey that had not worked.
        //
        // So arming is not the whole guard: there is also a floor. Nothing
        // dismisses the window within SettleWindow of a summon, however armed
        // it is. After that the first genuine deactivation closes it.
        private bool _allowAutoHide;
        private DateTime _shownAtUtc = DateTime.MinValue;

        private static readonly TimeSpan SettleWindow = TimeSpan.FromMilliseconds(450);

        /// <summary>
        /// Summon it. Hidden rather than closed, so this is instant.
        ///
        /// The view is posted after the reset, and the bridge delivers messages
        /// in order, so asking for Manage lands on Manage rather than flashing
        /// the search list on the way there.
        /// </summary>
        public void ShowPalette(PaletteView view = PaletteView.Search)
        {
            // Guarded on "was actually hidden" rather than logged on every
            // call -- ShowPalette also runs when an already-open window
            // navigates straight to a sub-view (Manage/Settings/Extend), and
            // that isn't a fresh summon.
            bool turningRound = _closing;
            bool wasHidden = !IsVisible || turningRound;
            if (turningRound) { _closing = false; StopFade(); }
            bool fadeIn = wasHidden && CanFade;
            long perfShow = Services.PerfLog.Stamp();

            _allowAutoHide = false;
            _pinned = false;
            _shownAtUtc = DateTime.UtcNow;

            if (wasHidden) Services.PaletteEventStore.RecordOpened(DateTime.Now);

            // Before Show, so it never appears at the prewarm's parking spot
            // and slides into place afterwards.
            CentreOnScreen();

            // Transparent before Show, so the first frame on screen is not a
            // full-opacity one. Left alone when turning round mid fade-out:
            // it fades back up from wherever it had got to.
            if (fadeIn && !IsVisible) SetAlpha(0);

            Show();
            if (fadeIn) Fade(1, FadeInMs, EaseOut, null);

            // After Show, deliberately. The page answers a reset by measuring
            // itself and asking for a height, and ResizeTo ignores that while
            // this window is hidden -- so the ask has to happen once the window
            // is up. The bridge delivers in order, so requesting a view after
            // the reset still lands on that view rather than flashing the list.
            // Only a real summon plays the opening animation, not a hop to a sub-view
            // of a window that is already up. The page runs it; see .vortex.
            if (wasHidden) Web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"summon\"}");
            Web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"reset\"}");
            if (view == PaletteView.Manage) ShowManage();
            else if (view == PaletteView.Settings) ShowSettings();
            else if (view == PaletteView.Extend) ShowExtend();

            Activate();

            // Activate() alone loses to the foreground lock: whatever you were
            // using owns the foreground and Windows refuses to hand it to a
            // background process, so the palette appeared without the keyboard
            // and had to be clicked before it could be typed into.
            WindowFocus.Bring(new System.Windows.Interop.WindowInteropHelper(this).Handle);

            Web.Focus();

            // And the caret. Window focus does not put it in the search box:
            // that is inside the page, which has to be told once the control
            // actually holds focus -- hence after the two calls above rather
            // than as part of the reset that preceded them.
            Web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"focus-input\"}");

            // Some foregrounds refuse to yield activation. Rather than sit
            // there un-dismissable, arm the auto-hide shortly after showing
            // even if Activated never arrives. The floor in OnDeactivated is
            // what actually protects the summon; this only guarantees the
            // window can always be dismissed.
            Services.PerfLog.Done(wasHidden ? "palette.summon" : "palette.navigate", perfShow, 150);
            Dispatcher.BeginInvoke(new Action(PushState));
            _ = Task.Delay(SettleWindow).ContinueWith(_ =>
                Dispatcher.BeginInvoke(new Action(() => _allowAutoHide = true)));
        }

        public void HidePalette()
        {
            if (!IsVisible || _closing) return;
            if (!CanFade) { Hide(); return; }

            _closing = true;
            Fade(0, FadeOutMs, EaseIn, () =>
            {
                _closing = false;
                Hide();
                SetAlpha(1);
            });
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            _allowAutoHide = true;
        }

        protected override void OnDeactivated(EventArgs e)
        {
            base.OnDeactivated(e);

            // A palette that stays up after you click away is a window, not a
            // palette -- but one that closes before you have seen it is worse.
            if (!_allowAutoHide || _pinned || _modalOpen || !IsVisible) return;
            if (DateTime.UtcNow - _shownAtUtc < SettleWindow) return;

            HidePalette();
        }

        // Escape is deliberately NOT handled here. WebView2 forwards it to the
        // host as an accelerator key, so this used to fire on every view and
        // hide the whole window -- which meant Escape in Settings or Manage
        // closed FastApp instead of going back, even though the page had
        // already handled it and moved to the previous view. The page knows
        // which view it is on; it sends "close" itself when there is nowhere
        // left to go back to.

        /// <summary>
        /// Open the dashboard, optionally at somewhere in particular.
        ///
        /// The window goes away first: it is about to lose the foreground to a
        /// browser anyway, and leaving it up behind the tab it just opened
        /// looks like the click did nothing.
        /// </summary>
        private void OpenDashboard(string query)
        {
            HidePalette();

            if (!DashboardServerService.IsRunning)
            {
                System.Windows.MessageBox.Show(
                    DashboardServerService.StatusMessage,
                    "Dashboard unavailable",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            OpenExternally(DashboardAccess.LaunchUrl(query));
        }

        private static void OpenExternally(string url)
        {
            try
            {
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch { /* nothing useful to do if the shell refuses */ }
        }

        private sealed class Message
        {
            public string Type { get; set; }
            public string Id { get; set; }
            public AppEdit App { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public bool Value { get; set; }
            public int Delta { get; set; }
            public string Key { get; set; }
            public string Text { get; set; }
            public string View { get; set; }
            public List<string> Paths { get; set; }
            public int Minutes { get; set; }
            public string Pin { get; set; }
            public bool ViaSearch { get; set; }
        }

        /// <summary>
        /// The editable half of a managed app. Deliberately not the entity: the
        /// palette may only change these fields, so anything it sends for
        /// something else is ignored rather than trusted.
        /// </summary>
        private sealed class AppEdit
        {
            public string Id { get; set; }
            public string CustomName { get; set; }
            public string HotkeySequence { get; set; }
            public string HotkeyDisplay { get; set; }
            public bool SuppressHotkeyPassthrough { get; set; }
            public bool LaunchOnStartup { get; set; }
            public string LaunchArguments { get; set; }
            public int LaunchDelaySeconds { get; set; }
            public int DailyLimitMinutes { get; set; }
            public bool StrictFocusMode { get; set; }
            public string Category { get; set; }
            public int ActionType { get; set; }
            public string ActionPayload { get; set; }
        }
    }
}

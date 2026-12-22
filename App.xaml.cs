using System;
using System.Configuration;
using System.Data;
using System.Windows;
using System.Linq;
using Wpf.Ui.Appearance;

namespace FastApp
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : System.Windows.Application
    {
        private static readonly Uri LightBrandUri =
            new("pack://application:,,,/Themes/Brand.Light.xaml", UriKind.Absolute);

        /// <summary>
        /// Merge the light dictionary over the brand palette, or take it away.
        ///
        /// Merged rather than swapped wholesale: Brand.Light.xaml carries only
        /// the keys whose meaning changes, so everything it does not mention
        /// keeps the value Brand.xaml gave it and the two files cannot drift
        /// apart on the values they share.
        /// </summary>
        private static void ApplySystemTheme()
        {
            var merged = Current?.Resources?.MergedDictionaries;
            if (merged == null) return;

            for (int i = merged.Count - 1; i >= 0; i--)
            {
                if (merged[i].Source == LightBrandUri) merged.RemoveAt(i);
            }

            if (Services.SystemTheme.IsLight)
            {
                merged.Add(new ResourceDictionary { Source = LightBrandUri });
            }
        }

        // Kept in step with --accent-fill in wwwroot/css/tokens.css. WPF-UI's
        // accent has to be applied in code, so this one value cannot live in the
        // dictionary with the others.
        private const string BrandAccentHex = "#0A84FF";

        private static System.Windows.Media.Color Brand(string hex) =>
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);

        protected override void OnStartup(StartupEventArgs e)
        {
            Services.PerfLog.EarlyMark("startup.entry");

            // Before anything renders, so the first window is already the right
            // colour rather than repainting on its first frame.
            Services.SystemTheme.Start();
            ApplySystemTheme();
            Services.SystemTheme.Changed += ApplySystemTheme;

            Services.PerfLog.EarlyMark("startup.theme-applied");
            _ = Services.DbEncryption.State;   // opens (and the first time, encrypts) the database
            Services.PerfLog.EarlyMark("startup.database-unlocked");

            // The data here may be locked with another PC's key (a moved folder, a reset
            // Windows account). Only the user can settle that, and nothing may read the
            // database until they have -- so it is asked here, first.
            if (Services.DbEncryption.State == Services.DbEncryption.DbState.NeedsRecoveryKey)
            {
                var answer = RecoveryKeyWindow.AskForKey(Services.SystemTheme.IsLight);
                if (answer == RecoveryKeyWindow.Answer.StartFresh) Services.DbEncryption.StartFresh();
                else if (answer != RecoveryKeyWindow.Answer.Unlocked)
                {
                    Shutdown();
                    Environment.Exit(0);
                    return;
                }
            }

            Services.PerfLog.Start();
            Services.PerfLog.Milestone("startup.begin");

            // 1. Global Error Traps: catch silent crashes before the app closes,
            // and say something a person can actually use. This used to be
            // ex.ToString() straight into a MessageBox -- a wall of a .NET stack
            // trace with no way to copy it anywhere useful, and nothing kept
            // once the dialog closed. The full exception is still captured, in
            // CrashLog.LogPath, right where DatabaseHealth's own error log lives;
            // the dialog just isn't the first (and only) place it appears.
            AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
            {
                var exception = ex.ExceptionObject as Exception
                    ?? new Exception(ex.ExceptionObject?.ToString() ?? "Unknown error");
                Services.CrashLog.Log("Fatal app crash", exception);

                System.Windows.MessageBox.Show(
                    "FastApp hit an unexpected error and has to close.\n\n" +
                    "At most the last 30 seconds of tracking wasn't saved — everything " +
                    "before that is on disk. Restarting FastApp will pick back up where " +
                    "it left off.\n\n" +
                    $"Details were saved to {Services.CrashLog.LogPath}.",
                    "FastApp needs to close",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            };

            // This one IS recovered (ex.Handled = true below) — "Fatal UI Crash"
            // was overstating it. FastApp keeps running in the tray; only the one
            // binding/handler that threw is skipped.
            DispatcherUnhandledException += (s, ex) =>
            {
                Services.CrashLog.Log("Handled UI exception", ex.Exception);

                System.Windows.MessageBox.Show(
                    "Something went wrong, but FastApp is still running in the " +
                    "background — tracking hasn't stopped.\n\n" +
                    $"Details were saved to {Services.CrashLog.LogPath}.",
                    "FastApp hit a problem",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                ex.Handled = true;
            };

            base.OnStartup(e);

            // Accent the Fluent controls with the product's blue rather than
            // whatever blue Windows happens to be set to. Everything with
            // Appearance="Primary" picks this up -- most visibly the "Open Web
            // Dashboard" button, which is the one place a user crosses from the
            // desktop app into the dashboard and would otherwise click a blue
            // button and land in a differently coloured interface.
            //
            // Driven through WPF-UI rather than by overriding its resource keys
            // by hand: this overload derives the light/dark variants the control
            // templates expect, so hover, pressed and disabled states stay
            // consistent instead of only the resting colour changing.
            // The four-colour overload, not the theme one: the theme overload
            // derives a pale tint for the button fill, and the point is for a
            // Primary button to be the same blue as the dashboard's own.
            // Verified against WPF-UI 4.3.0 with sentinel colours --
            // AccentFillColorDefaultBrush, the resting fill, comes from the
            // second argument.
            ApplicationAccentColorManager.Apply(
                Brand(BrandAccentHex),   // systemAccent  -> SystemAccentBrush
                Brand(BrandAccentHex),   // primaryAccent -> accent fill, matches .btn-brass
                Brand("#0A84FF"),   // secondary     -> accent-coloured text on dark
                Brand("#409CFF"));  // tertiary      -> quieter accent text

            Services.PerfLog.Milestone("startup.accent-applied");

            // 2. Create the host. It owns the tray icon, the keyboard hook, the
            //    view model and the palette; it is never shown itself.
            var mainWindow = new MainWindow();
            Services.PerfLog.Milestone("startup.main-window-created");
            Services.AutoBackup.Start();
            Services.SpicetifyGuard.Start();

            // Hand over the recovery key, once. Asked again on the next launch if the
            // window is closed without confirming it was saved.
            if (Services.DbEncryption.State == Services.DbEncryption.DbState.Encrypted && !Services.DbEncryption.RecoveryKeyShown)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (RecoveryKeyWindow.ShowKey(Services.DbEncryption.RecoveryKey, Services.SystemTheme.IsLight))
                        Services.DbEncryption.MarkRecoveryKeyShown();
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            // 3. The host window is never shown -- it has no interface any more.
            //    Opening FastApp by hand means opening the palette; launching at
            //    boot means staying silent in the tray.
            if (!e.Args.Contains("--minimized"))
            {
                mainWindow.ShowPaletteWhenReady();
            }
        }
    }
}
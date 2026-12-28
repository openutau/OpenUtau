using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Interactivity;
using OpenUtau.App.Views;
using OpenUtau.Colors;
using OpenUtau.Core;
using Serilog;
#if MACOS
using MonoMac.Foundation;
#endif

namespace OpenUtau.App {
    public class App : Application {
        public override void Initialize() {
            Log.Information("Initializing application.");
            AvaloniaXamlLoader.Load(this);
#if DEBUG
            this.AttachDeveloperTools();
#endif
            InitializeCulture();
            InitializeTheme();
            InitializeUiScale();
            Log.Information("Initialized application.");
        }

        public override void OnFrameworkInitializationCompleted() {
            Log.Information("Framework initialization completed.");
            RegisterUnhandledExceptionHandlers();
            RegisterFileActivation();
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
                desktop.MainWindow = new SplashWindow();
            }

            base.OnFrameworkInitializationCompleted();
            UiFontManager.Apply();
        }

        private readonly TaskCompletionSource<MainWindow> mainWindowReady = new();

        /// <summary>
        /// Lets files the OS asked to open during startup be opened in the main window.
        /// </summary>
        public void SetMainWindowReady(MainWindow mainWindow) => mainWindowReady.TrySetResult(mainWindow);

        // macOS passes the files of "Open With" and double clicks as events, not as command line
        // arguments. On a cold launch the event can come before or after the main window is created.
        // Other desktop platforms do not have this feature and only use the arguments.
        void RegisterFileActivation() {
            if (this.TryGetFeature<IActivatableLifetime>() is not { } lifetime) {
                return;
            }
#if MACOS
            // InitProject handles the command line arguments. This stops AppKit from also reporting
            // each of them as an opened file.
            NSUserDefaults.StandardUserDefaults.RegisterDefaults(NSDictionary.FromObjectAndKey(
                new NSString("NO"), new NSString("NSTreatUnknownArgumentsAsOpen")));
#endif
            lifetime.Activated += async (sender, args) => {
                if (args is not FileActivatedEventArgs fileArgs) {
                    return;
                }
                var files = fileArgs.Files
                    .Select(file => file.TryGetLocalPath())
                    .OfType<string>()
                    .ToArray();
                Log.Information($"Asked by the OS to open {files.Length} file(s).");
                if (files.Length > 0) {
                    var mainWindow = await mainWindowReady.Task;
                    mainWindow.OpenRequestedFiles(files);
                }
            };
        }

        // Program.InitLogging() only hooks AppDomain.UnhandledException, which can log but can not
        // keep the process alive. The two hooks below cover the cases a user actually hits: an
        // exception escaping an async void UI handler, and a faulted Task nobody awaited.
        // Both are logged and surfaced instead of taking the whole application down.
        void RegisterUnhandledExceptionHandlers() {
            TaskScheduler.UnobservedTaskException += (sender, args) => {
                // Cancellation is normal control flow here: renders and phonemization are
                // cancelled all the time, and those exceptions are not failures.
                var cancelled = args.Exception.InnerExceptions.All(e => e is OperationCanceledException);
                if (cancelled) {
                    Log.Debug("Unobserved task exception (cancellation).");
                } else {
                    Log.Error(args.Exception, "Unobserved task exception");
                    try {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(args.Exception));
                    } catch (Exception e) {
                        Log.Error(e, "Failed to report an unobserved task exception");
                    }
                }
                args.SetObserved();
            };

            Dispatcher.UIThread.UnhandledException += (sender, args) => {
                Log.Error(args.Exception, "Unhandled UI exception");
                args.Handled = true;
                try {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(args.Exception));
                } catch (Exception e) {
                    Log.Error(e, "Failed to report an unhandled UI exception");
                }
            };
        }

        public void InitializeCulture() {
            Log.Information("Initializing culture.");
            string sysLang = CultureInfo.InstalledUICulture.Name;
            string prefLang = Core.Util.Preferences.Default.Language;
            var languages = GetLanguages();
            if (languages.ContainsKey(prefLang)) {
                SetLanguage(prefLang);
            } else if (languages.ContainsKey(sysLang)) {
                SetLanguage(sysLang);
                Core.Util.Preferences.Default.Language = sysLang;
                Core.Util.Preferences.Save();
            } else {
                SetLanguage("en-US");
            }

            // Force using InvariantCulture to prevent issues caused by culture dependent string conversion, especially for floating point numbers.
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;
            UiFontManager.Apply();
            Log.Information("Initialized culture.");
        }

        public static Dictionary<string, IResourceProvider> GetLanguages() {
            if (Current == null) {
                return new();
            }
            var result = new Dictionary<string, IResourceProvider>();
            foreach (string key in Current.Resources.Keys.OfType<string>()) {
                if (key.StartsWith("strings-") &&
                    Current.Resources.TryGetResource(key, ThemeVariant.Default, out var res) &&
                    res is IResourceProvider rp) {
                    result.Add(key.Replace("strings-", ""), rp);
                }
            }
            return result;
        }

        public static void SetLanguage(string language) {
            if (Current == null) {
                return;
            }
            var languages = GetLanguages();
            foreach (var res in languages.Values) {
                Current.Resources.MergedDictionaries.Remove(res);
            }
            if (language != "en-US") {
                Current.Resources.MergedDictionaries.Add(languages["en-US"]);
            }
            if (languages.TryGetValue(language, out var res1)) {
                Current.Resources.MergedDictionaries.Add(res1);
            }
            Controls.TextLayoutCache.SetLanguage(res1);
            UiFontManager.Apply();
        }

        static async void InitializeTheme() {
            Log.Information("Initializing theme.");
            try {
                CustomTheme.ListThemes();
                await OudepLoaderRegistry.LoadAllAsync();
            } catch (Exception e) {
                Log.Error(e, "Failed to load themes from packages.");
            }
            SetTheme();
            Log.Information("Initialized theme.");
        }

        /// <summary>
        /// Runs the package loaders again and re-applies the theme, after packages were installed, removed or edited.
        /// </summary>
        public static async void ReloadPackages() {
            try {
                await OudepLoaderRegistry.LoadAllAsync();
            } catch (Exception e) {
                Log.Error(e, "Failed to load themes from packages.");
            }
            SetTheme();
        }

        public static void SetTheme() {
            if (Current == null) {
                return;
            }
            var light = (IResourceDictionary) Current.Resources["themes-light"]!;
            var dark = (IResourceDictionary) Current.Resources["themes-dark"]!;
            switch (Core.Util.Preferences.Default.ThemeName) { 
                case "Light":
                    ApplyTheme(light);
                    Current.RequestedThemeVariant = ThemeVariant.Light;
                    Current.Resources["ThemeTransparencyLevelHint"] = CustomTheme.ParseTransparency("Transparent");
                    break;
                case "Dark":
                    ApplyTheme(dark);
                    Current.RequestedThemeVariant = ThemeVariant.Dark;
                    Current.Resources["ThemeTransparencyLevelHint"] = CustomTheme.ParseTransparency("Transparent");
                    break;
                default:
                    CustomTheme.ApplyTheme(Core.Util.Preferences.Default.ThemeName);
                    if (CustomTheme.Default.IsDarkMode == true) {
                        Current.RequestedThemeVariant = ThemeVariant.Dark;
                    } else {
                        Current.RequestedThemeVariant = ThemeVariant.Light;
                    }
                    break;
            }
            ThemeManager.LoadTheme();
        }

        private static void ApplyTheme(IResourceDictionary resDict) { 
            var res = Current?.Resources;
            foreach (var item in resDict) {
                res![item.Key] = item.Value;
            }
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> scaledWindows = new();

        public static void InitializeUiScale() {
            SetUiScale(Core.Util.Preferences.Default.UiScale);

            Window.WindowOpenedEvent.AddClassHandler<Window>((window, args) => {
                // MainWindow et PianoRollDetachedWindow gèrent déjà leurs propres dimensions sauvegardées
                if (window is Views.MainWindow || window is Views.PianoRollDetachedWindow) {
                    return;
                }
                if (scaledWindows.TryGetValue(window, out _)) {
                    return;
                }
                scaledWindows.Add(window, new object());

                double scale = Core.Util.Preferences.Default.UiScale;
                if (Math.Abs(scale - 1.0) < 0.001) {
                    return;
                }

                var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
                double maxWidth = screen != null ? (screen.WorkingArea.Width / screen.Scaling) * 0.95 : double.PositiveInfinity;
                double maxHeight = screen != null ? (screen.WorkingArea.Height / screen.Scaling) * 0.95 : double.PositiveInfinity;

                double targetWidth = !double.IsNaN(window.Width) ? window.Width : window.MinWidth;
                if ((window.SizeToContent == SizeToContent.Manual || window.SizeToContent == SizeToContent.Height)
                    && targetWidth > 0 && !double.IsInfinity(targetWidth)) {
                    if (window.MinWidth > 0 && !double.IsInfinity(window.MinWidth)) {
                        window.MinWidth = Math.Min(window.MinWidth * scale, maxWidth);
                    }
                    window.Width = Math.Min(targetWidth * scale, maxWidth);
                }

                double targetHeight = !double.IsNaN(window.Height) ? window.Height : window.MinHeight;
                if ((window.SizeToContent == SizeToContent.Manual || window.SizeToContent == SizeToContent.Width)
                    && targetHeight > 0 && !double.IsInfinity(targetHeight)) {
                    if (window.MinHeight > 0 && !double.IsInfinity(window.MinHeight)) {
                        window.MinHeight = Math.Min(window.MinHeight * scale, maxHeight);
                    }
                    window.Height = Math.Min(targetHeight * scale, maxHeight);
                }
            });
        }

        public static void SetUiScale(double scale) {
            scale = Math.Clamp(scale, 0.75, 2.0);
            if (Current != null) {
                Current.Resources["UiScale"] = scale;
            }
        }
    }
}

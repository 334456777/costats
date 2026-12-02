using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Markup;
using costats.Application;
using costats.App.Services;
using costats.App.ViewModels;
using costats.Application.Pulse;
using costats.Application.Settings;
using costats.Infrastructure;
using costats.Infrastructure.Claude;
using costats.Infrastructure.Security;
using costats.Infrastructure.Settings;
using costats.Infrastructure.Windows;
using Serilog;

namespace costats.App
{
    public partial class App : System.Windows.Application
    {
        private SingleInstanceCoordinator? _singleInstance;
        private PulseOrchestrator? _orchestrator;
        private HotkeyService? _hotkey;
        private TrayHost? _tray;
        private ThemeService? _theme;

        protected override void OnStartup(StartupEventArgs e)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            base.OnStartup(e);

            ConfigureLogging();
            RegisterExceptionHandlers();
            HideFocusRectangles();
            UseChineseText();
            Log.Information("costats starting (v{Version}, PID {Pid})", Assembly.GetExecutingAssembly().GetName().Version, Environment.ProcessId);

            _singleInstance = new SingleInstanceCoordinator("costats");
            if (!_singleInstance.IsPrimary)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await SingleInstanceCoordinator.SignalPrimaryAsync(
                            _singleInstance.PipeName,
                            ActivationMessage.ShowWidget,
                            TimeSpan.FromSeconds(2));
                    }
                    catch
                    {
                        // The primary may be shutting down; this instance exits either way.
                    }
                    finally
                    {
                        Dispatcher.Invoke(() => Shutdown(0));
                    }
                });
                return;
            }

            _ = InitializeAsync();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            Log.Information("Application exiting (ExitCode={ExitCode})", e.ApplicationExitCode);
            _hotkey?.Dispose();
            _orchestrator?.Dispose();
            _tray?.Dispose();
            _theme?.Dispose();
            _singleInstance?.Dispose();
            Log.CloseAndFlush();
            base.OnExit(e);
        }

        private async Task InitializeAsync()
        {
            try
            {
                LegacyData.Remove(LegacyData.DefaultRoot, ClaudeSource.CacheFiles);
                var settingsStore = new JsonSettingsStore();
                var settings = await settingsStore.LoadAsync(CancellationToken.None).ConfigureAwait(false);

                await Dispatcher.InvokeAsync(() =>
                {
                    var tray = Compose(settingsStore, settings);
                    LogFireAndForget(StartListenerAsync(tray), "SingleInstanceListener");
                    tray.ShowWidget();
                });
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Startup failed");
                MessageBox.Show(
                    $"costats 启动失败：{ErrorText.Describe(ex)}\n\n日志位于 %LOCALAPPDATA%\\costats\\logs",
                    "costats 出错",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        /// <summary>
        /// Creates the app's objects. ThemeService comes before any window: it sets
        /// <c>Application.ThemeMode</c>, which the windows' Fluent styles resolve against.
        /// </summary>
        private TrayHost Compose(JsonSettingsStore settingsStore, AppSettings settings)
        {
            var vault = new CredentialVault();
            var source = new ClaudeSource(settings, vault, new ClaudeStatusPageClient());
            _orchestrator = new PulseOrchestrator(source, TimeSpan.FromMinutes(Math.Max(1, settings.RefreshMinutes)));

            _theme = new ThemeService(settings, new GlassBackdropService());
            var pulse = new PulseViewModel(_orchestrator);
            var settingsWindow = new SettingsWindow(new SettingsViewModel(settingsStore, settings, _orchestrator, vault, _theme), _theme);
            var widget = new GlassWidgetWindow(pulse, settingsWindow, _theme);

            _tray = new TrayHost(pulse, widget, settingsWindow, _orchestrator, new TaskbarPositionService());
            _hotkey = new HotkeyService(settings.Hotkey, _tray.ToggleWidget);
            _orchestrator.Start();
            return _tray;
        }

        /// <summary>
        /// costats is used with the mouse only. Clearing <c>FocusVisualStyle</c> just before any element
        /// takes keyboard focus stops WPF from drawing focus rectangles anywhere, including inside the
        /// Fluent control styles and the ComboBox drop-downs, which set their own focus visuals.
        /// </summary>
        private static void HideFocusRectangles()
        {
            EventManager.RegisterClassHandler(typeof(FrameworkElement), Keyboard.PreviewGotKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler((sender, _) => ((FrameworkElement)sender).FocusVisualStyle = null));
            EventManager.RegisterClassHandler(typeof(FrameworkContentElement), Keyboard.PreviewGotKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler((sender, _) => ((FrameworkContentElement)sender).FocusVisualStyle = null));
        }

        /// <summary>
        /// Marks all text as Simplified Chinese, so WPF picks Chinese glyphs (not Japanese ones) for the
        /// characters Segoe UI lacks, and formats numbers and dates for zh-CN.
        /// </summary>
        private static void UseChineseText()
        {
            FrameworkElement.LanguageProperty.OverrideMetadata(
                typeof(FrameworkElement),
                new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("zh-CN")));
        }

        private static void ConfigureLogging()
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "costats", "logs");
            Directory.CreateDirectory(logDir);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(
                    Path.Combine(logDir, "costats-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }

        private void RegisterExceptionHandlers()
        {
            DispatcherUnhandledException += (_, args) =>
            {
                Log.Error(args.Exception, "Unhandled UI exception");
                args.Handled = true;
            };

            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                Log.Error(args.Exception, "Unobserved task exception");
                args.SetObserved();
            };

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                if (args.ExceptionObject is Exception ex)
                {
                    Log.Fatal(ex, "Unhandled domain exception (IsTerminating={IsTerminating})", args.IsTerminating);
                    Log.CloseAndFlush();
                }
            };

            AppDomain.CurrentDomain.ProcessExit += (_, _) => Log.CloseAndFlush();
        }

        /// <summary>Logs a fire-and-forget task's exception instead of leaving it unobserved.</summary>
        private static void LogFireAndForget(Task task, string operationName)
        {
            task.ContinueWith(
                t => Log.Error(t.Exception!.GetBaseException(), "Background task {Operation} faulted", operationName),
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }

        private async Task StartListenerAsync(TrayHost tray)
        {
            if (_singleInstance is null)
            {
                return;
            }

            await _singleInstance.StartListenerAsync(async message =>
            {
                if (message == ActivationMessage.ShowWidget)
                {
                    await Dispatcher.InvokeAsync(() => tray.ShowWidget());
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }
}

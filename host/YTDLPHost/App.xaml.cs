using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using YTDLPHost.Models;
using YTDLPHost.Native;
using YTDLPHost.Services;
using YTDLPHost.Wpf;
using YTDLPHost.ViewModels;

namespace YTDLPHost
{
    public partial class App : System.Windows.Application
    {
        private SingleInstance? _singleInstance;
        private MainViewModel? _mainViewModel;
        private MainWindow? _mainWindow;
        private FileSystemWatcher? _payloadWatcher;
        private NativePipeServer? _nativeServer;

        protected override void OnStartup(StartupEventArgs e)
        {
            AppLogger.Log("=====================================");
            AppLogger.Log("=== YTDLP HOST APPLICATION START ===");
            AppLogger.Log($"OS Version: {Environment.OSVersion}");

            // Hardware rendering is much faster for gradients, glows and animations. Software rendering stays as the fallback for
            // machines with no usable GPU (render tier 0), or when forced with the --software-render argument.
            bool forceSoftware = e.Args.Contains("--software-render") || Environment.GetEnvironmentVariable("YTDLP_SOFTWARE_RENDER") == "1";
            if (forceSoftware || (RenderCapability.Tier >> 16) == 0)
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            }

            this.DispatcherUnhandledException += (s, args) =>
            {
                AppLogger.Log($"[CRITICAL UI CRASH] {args.Exception.Message}\n{args.Exception.StackTrace}");
                System.Windows.MessageBox.Show($"UI Thread Crash Prevented:\n\n{args.Exception.Message}", "Fatal Error Caught", MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true; 
            };

            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                if (args.ExceptionObject is Exception ex)
                {
                    AppLogger.Log($"[CRITICAL BACKGROUND CRASH] {ex.Message}\n{ex.StackTrace}");
                    System.Windows.MessageBox.Show($"Background Thread Crash:\n\n{ex.Message}", "Fatal Error Caught", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };

            // Options such as --software-render are not links; only the first real argument is.
            string? urlArg = e.Args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
            if (!string.IsNullOrEmpty(urlArg)) AppLogger.Log($"[BOOT] Launch Arguments Received: {urlArg}");
            else AppLogger.Log("[BOOT] Launched normally (no protocol arguments).");

            var hostCommand = HostCommandLine.Parse(e.Args);
            if (hostCommand != HostCommand.None)
            {
                Environment.Exit(RunHostCommand(hostCommand));
                return;
            }

            base.OnStartup(e);

            ThemeService.Initialize(AppSettings.Load().Theme);

            if (!ProtocolHandler.IsRegistered())
            {
                AppLogger.Log("[BOOT] Registering URL Protocol.");
                ProtocolHandler.Register();
            }

            string payloadsDir = AppPaths.Current.PayloadsDir;
            if (!Directory.Exists(payloadsDir)) Directory.CreateDirectory(payloadsDir);

            _singleInstance = SingleInstance.ForCurrentUser(AppPaths.Current);
            var isFirstInstance = _singleInstance.TryBecomePrimary();

            if (!isFirstInstance)
            {
                AppLogger.Log("[BOOT] Secondary instance detected. Routing payload...");
                var url = urlArg ?? "ytdlp://show";
                
                if (url != "ytdlp://show")
                {
                    string payloadFile = Path.Combine(payloadsDir, Guid.NewGuid().ToString() + ".url");
                    File.WriteAllText(payloadFile, url);
                    AppLogger.Log("[BOOT] Payload saved to disk queue.");
                }
                
                _ = Task.Run(async () => 
                {
                    try 
                    { 
                        await SingleInstance.SendToRunningInstanceAsync("ytdlp://show"); 
                        await Task.Delay(500); 
                    } 
                    catch { }
                    finally { Environment.Exit(0); }
                });
                return;
            }

            AppLogger.Log("[BOOT] Primary instance established. Initializing UI components.");
            RegisterNativeHost();
            _singleInstance.MessageReceived += OnUrlReceived;
            _mainViewModel = new MainViewModel(WpfPlatform.Create());
            
            _mainViewModel.RequestShowWindow += OnRequestShowWindow;

            // Native Messaging (Phase 2.3): the shim of the browser extension connects here. The ytdlp:// path above keeps working.
            _nativeServer = new NativePipeServer(
                NativePipe.NameForCurrentUser(),
                _mainViewModel.NativeSink,
                () => new MapperSettings(AppSettings.Load().DownloadFolder),
                System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0",
                subtitles: YTDLPHost.Subtitles.YtDlpSubtitleLister.ForThisComputer());
            _nativeServer.Start();

            _mainWindow = new MainWindow { DataContext = _mainViewModel };
            _mainWindow.Closing += OnMainWindowClosing;
            
            _mainWindow.Show();
            _mainWindow.Activate();

            _payloadWatcher = new FileSystemWatcher(payloadsDir, "*.url") { EnableRaisingEvents = true };
            _payloadWatcher.Created += (s, args) => ProcessPayloadFile(args.FullPath);

            foreach (var file in Directory.GetFiles(payloadsDir, "*.url")) ProcessPayloadFile(file);

            if (!string.IsNullOrEmpty(urlArg) && urlArg.StartsWith("ytdlp://"))
            {
                _mainViewModel.ProcessUrl(urlArg);
            }
        }

        /// <summary>Step 3.4: <c>--register-native-host</c> / <c>--unregister-native-host</c>. The result is in host_debug.log and in the exit code (0 = done).</summary>
        private static int RunHostCommand(HostCommand command)
        {
            try
            {
                string appDir = Path.GetDirectoryName(Environment.ProcessPath) ?? "";
                var registry = new WindowsNativeHostRegistry();
                var log = command == HostCommand.RegisterNativeHost
                    ? NativeHostRegistration.EnsureRegistered(appDir, registry, File.Exists)
                    : NativeHostRegistration.Unregister(appDir, registry);
                foreach (var line in log) AppLogger.Log("[NATIVE HOST] " + line);
                return NativeHostRegistration.Failed(log) ? 1 : 0;
            }
            catch (Exception ex)
            {
                AppLogger.Log("[NATIVE HOST] Command failed: " + ex.Message);
                return 1;
            }
        }

        /// <summary>Step 2.6: keeps the browsers' Native Messaging registration pointing at this install. Cheap, idempotent, never fatal.</summary>
        private static void RegisterNativeHost()
        {
            try
            {
                string appDir = Path.GetDirectoryName(Environment.ProcessPath) ?? "";
                foreach (var line in NativeHostRegistration.EnsureRegistered(appDir, new WindowsNativeHostRegistry(), File.Exists))
                    AppLogger.Log("[NATIVE HOST] " + line);
            }
            catch (Exception ex)
            {
                AppLogger.Log("[NATIVE HOST] Registration check failed: " + ex.Message);
            }
        }

        private void ProcessPayloadFile(string filePath)
        {
            _ = Task.Run(async () => 
            {
                try 
                {
                    await Task.Delay(100); 
                    string url = File.ReadAllText(filePath);
                    File.Delete(filePath);
                    
                    AppLogger.Log($"[FILE IPC] Primary instance successfully extracted payload from disk.");
                    
                    // WARNING FIX: Discard unawaited Dispatcher operation
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (url != "ytdlp://show" && url.StartsWith("ytdlp://")) _mainViewModel?.ProcessUrl(url);
                        ShowMainWindow();
                    });
                }
                catch (Exception ex) { AppLogger.Log($"[FILE IPC ERROR] {ex.Message}"); }
            });
        }

        private void OnUrlReceived(object? sender, string url)
        {
            AppLogger.Log($"[NAMED PIPE] Primary instance woke up via pipe.");
            
            // WARNING FIX: Discard unawaited Dispatcher operation
            _ = Dispatcher.BeginInvoke(() =>
            {
                ShowMainWindow();
            });
        }

        // WARNING FIX: Discard unawaited Dispatcher operation
        private void OnRequestShowWindow(object? sender, EventArgs e) 
        {
            _ = Dispatcher.BeginInvoke(ShowMainWindow);
        }

        private void ShowMainWindow()
        {
            if (_mainWindow == null) return;
            if (_mainViewModel != null) _mainViewModel.IsWindowVisible = true;
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
            _mainWindow.Topmost = true;
            _mainWindow.Topmost = false;
        }

        private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            e.Cancel = true;
            _mainWindow?.Hide();
            if (_mainViewModel != null)
            {
                _mainViewModel.IsWindowVisible = false;
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _payloadWatcher?.Dispose();
            _nativeServer?.Dispose();
            _mainViewModel?.Dispose();
            _singleInstance?.Dispose();
            base.OnExit(e);
        }
    }
}
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Flowpull.App.Services;
using Flowpull.App.ViewModels;
using Flowpull.App.Views;
using Flowpull.Core;
using Flowpull.Core.Ipc;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Core.Updates;

namespace Flowpull.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\Flowpull.SingleInstance.v1";

    private Mutex? _singleInstanceMutex;
    private FlowpullDbStore? _store;
    private DownloadManager? _manager;
    private FlowpullIpcServer? _ipcServer;
    private MainViewModel? _mainVm;
    private MainWindow? _mainWindow;
    private TrayIconManager? _trayIcon;
    private bool _shutdownStarted;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.Error("Dispatcher", args.Exception.Message, args.Exception);
            MessageBox.Show(
                $"An unexpected error occurred:\n{args.Exception.Message}",
                "Flowpull Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                AppLogger.Error("AppDomain", ex.Message, ex);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.Warn("TaskScheduler", args.Exception.Message, args.Exception);
            args.SetObserved();
        };

        bool startMinimized = false;
        bool smokeTest = false;
        bool demoLive = false;
        AppThemeKind? themeOverride = null;
        string? customDataDir = null;
        string? urlArg = null;
        string? demoScreenshotPath = null;

        for (int i = 0; i < e.Args.Length; i++)
        {
            string arg = e.Args[i];
            if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
            {
                startMinimized = true;
            }
            else if (arg.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase))
            {
                smokeTest = true;
            }
            else if (arg.Equals("--demo-live", StringComparison.OrdinalIgnoreCase))
            {
                demoLive = true;
            }
            else if (arg.Equals("--theme", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                themeOverride = ThemeManager.ParseThemeArg(e.Args[++i]);
            }
            else if (arg.Equals("--demo-screenshot", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                demoScreenshotPath = e.Args[++i];
                smokeTest = true;
            }
            else if (arg.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                customDataDir = e.Args[++i];
            }
            else if (Uri.TryCreate(arg, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https")
            {
                urlArg = arg;
            }
        }

        if (themeOverride.HasValue)
        {
            ThemeManager.ApplyTheme(themeOverride.Value);
        }

        if (!smokeTest)
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool isFirstInstance);
            if (!isFirstInstance)
            {
                try
                {
                    var ipcClient = new FlowpullIpcClient();
                    if (!string.IsNullOrEmpty(urlArg))
                    {
                        var payload = new IpcAddDownloadPayload(urlArg, StartImmediately: true);
                        await ipcClient.SendAsync(new IpcRequest(IpcCommands.AddDownload, IpcFraming.ToJsonElement(payload)))
                            .ConfigureAwait(true);
                    }
                    else
                    {
                        await ipcClient.SendAsync(new IpcRequest(IpcCommands.ShowMainWindow))
                            .ConfigureAwait(true);
                    }
                }
                catch
                {
                }

                Shutdown(0);
                return;
            }
        }

        string dataDir = string.IsNullOrWhiteSpace(customDataDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flowpull")
            : Path.GetFullPath(customDataDir);
        Directory.CreateDirectory(dataDir);
        AppLogger.Initialize(dataDir);
        string dbPath = Path.Combine(dataDir, "flowpull.db");

        try
        {
            _store = new FlowpullDbStore(dbPath);
            _manager = new DownloadManager(_store);
            await _manager.InitializeAsync(autoResumeInterrupted: null, startScheduler: !smokeTest).ConfigureAwait(true);

            _mainVm = new MainViewModel(_manager, Dispatcher);
            _mainVm.RequestRestartForUpdateCallback = () => Dispatcher.BeginInvoke(ExitApplicationExplicitly);
            await _mainVm.LoadAsync().ConfigureAwait(true);

            _mainWindow = new MainWindow(_mainVm);
            _mainWindow.RequestCleanExitCallback = () => Dispatcher.BeginInvoke(ExitApplicationExplicitly);
            MainWindow = _mainWindow;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Startup", "Failed to initialize Flowpull.", ex);
            if (!smokeTest)
            {
                MessageBox.Show(
                    $"Flowpull failed to start:\n{ex.Message}",
                    "Flowpull Startup Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            await CleanShutdownAsync().ConfigureAwait(true);
            Shutdown(1);
            return;
        }

        if (!smokeTest)
        {
            _manager.LinkRefreshHandler = (req, ct) => _mainWindow.PromptLinkRefreshAsync(req, ct);
            _manager.SiteCredentialsHandler = (ctx, ct) => _mainWindow.PromptSiteCredentialsAsync(ctx, ct);

            _ipcServer = new FlowpullIpcServer(HandleIpcRequestAsync);
            _ipcServer.Start();

            _trayIcon = new TrayIconManager(
                onShow: () => Dispatcher.BeginInvoke(() => _mainWindow.RestoreFromTray()),
                onAddDownload: () => Dispatcher.BeginInvoke(() => _mainWindow.ShowAddDownloadDialog()),
                onPauseAll: () => Dispatcher.BeginInvoke(async () => await _manager.PauseAllAsync()),
                onResumeAll: () => Dispatcher.BeginInvoke(async () => await _manager.ResumeAllAsync()),
                onExit: () => Dispatcher.BeginInvoke(ExitApplicationExplicitly));
            _mainVm.TooltipUpdated = text => _trayIcon?.UpdateTooltip(text);
        }

        if (smokeTest)
        {
            if (!string.IsNullOrWhiteSpace(demoScreenshotPath))
            {
                _mainVm.LoadDemoPreviewItems();
            }

            _mainWindow.Show();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            if (!string.IsNullOrWhiteSpace(demoScreenshotPath))
            {
                _mainWindow.UpdateLayout();
                await Task.Delay(250).ConfigureAwait(true);
                await Dispatcher.InvokeAsync(() =>
                {
                    var rootElement = (FrameworkElement)_mainWindow.Content;
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        (int)Math.Max(1, rootElement.ActualWidth),
                        (int)Math.Max(1, rootElement.ActualHeight),
                        96,
                        96,
                        System.Windows.Media.PixelFormats.Pbgra32);
                    rtb.Render(rootElement);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    string? dir = Path.GetDirectoryName(demoScreenshotPath);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    using var fs = File.Create(demoScreenshotPath);
                    encoder.Save(fs);
                }, DispatcherPriority.Render);
            }

            _mainWindow.PrepareForExplicitExit();
            await CleanShutdownAsync().ConfigureAwait(true);
            Shutdown(0);
            return;
        }

        if (demoLive)
        {
            _mainVm.LoadDemoPreviewItems();
        }

        if (!startMinimized && !_mainVm.Settings.StartMinimizedToTray)
        {
            _mainWindow.Show();
        }

        if (!string.IsNullOrEmpty(urlArg) && Uri.TryCreate(urlArg, UriKind.Absolute, out var initialUri))
        {
            _mainWindow.ShowAddDownloadDialog(initialUri);
        }

        if (!smokeTest && _mainVm.Settings.CheckUpdatesOnStartup)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                    if (!_shutdownStarted && _mainVm is not null)
                    {
                        await _mainVm.CheckForUpdatesAsync(silent: true).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Silent background check never interrupts startup.
                }
            });
        }
    }

    private async Task<IpcResponse> HandleIpcRequestAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        switch (request.Command)
        {
            case IpcCommands.Ping:
                return new IpcResponse(true, Data: IpcFraming.ToJsonElement(new { app = "Flowpull", version = GitHubReleaseUpdater.ResolveAssemblyVersion() }));

            case IpcCommands.ShowMainWindow:
                await Dispatcher.InvokeAsync(() => _mainWindow?.RestoreFromTray());
                return new IpcResponse(true);

            case IpcCommands.AddDownload:
                var add = IpcFraming.FromJsonElement<IpcAddDownloadPayload>(request.Payload);
                if (add is null || !Uri.TryCreate(add.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                {
                    return new IpcResponse(false, "Invalid download URL.");
                }

                var headers = add.Headers is not null
                    ? new Dictionary<string, string>(add.Headers, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrWhiteSpace(add.Referrer) && !headers.ContainsKey("Referer"))
                {
                    headers["Referer"] = add.Referrer;
                }

                if (_mainVm!.Settings.ShowAddDialogOnBrowserCapture)
                {
                    var prefill = new AddDownloadPrefill(
                        uri,
                        add.FileName,
                        headers.Count > 0 ? headers : null,
                        add.QueueId,
                        add.ProxyOverride);

                    _ = Dispatcher.BeginInvoke(() => _mainWindow?.ShowAddDownloadDialog(prefill, modeless: true));
                    return new IpcResponse(true, Data: IpcFraming.ToJsonElement(new { prompted = true }));
                }

                var job = await _manager!.AddDownloadAsync(new AddDownloadOptions
                {
                    Url = uri,
                    FileName = add.FileName,
                    Headers = headers.Count > 0 ? headers : null,
                    QueueId = add.QueueId,
                    ProxyOverride = add.ProxyOverride,
                    StartImmediately = add.StartImmediately
                }, cancellationToken).ConfigureAwait(false);

                if (_mainVm!.Settings.ShowProgressDialogOnStart && add.StartImmediately)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        var vm = _mainVm.Downloads.FirstOrDefault(d => d.Id == job.Id);
                        if (vm is not null)
                        {
                            _mainWindow?.ShowProgressWindow(vm);
                        }
                    });
                }

                return new IpcResponse(true, Data: IpcFraming.ToJsonElement(new { id = job.Id }));

            case IpcCommands.AddBatch:
                var batch = IpcFraming.FromJsonElement<IpcAddBatchPayload>(request.Payload);
                if (batch is null || batch.Urls.Count == 0)
                {
                    return new IpcResponse(false, "Empty batch.");
                }

                int added = 0;
                foreach (string raw in batch.Urls)
                {
                    if (Uri.TryCreate(raw, UriKind.Absolute, out var bUri) && bUri.Scheme is "http" or "https")
                    {
                        await _manager!.AddDownloadAsync(new AddDownloadOptions
                        {
                            Url = bUri,
                            QueueId = batch.QueueId,
                            StartImmediately = batch.StartImmediately
                        }, cancellationToken).ConfigureAwait(false);
                        added++;
                    }
                }

                return new IpcResponse(true, Data: IpcFraming.ToJsonElement(new { added }));

            case IpcCommands.GetStatus:
                return new IpcResponse(true, Data: IpcFraming.ToJsonElement(new
                {
                    active = _mainVm?.ActiveCount ?? 0,
                    queued = _mainVm?.QueuedCount ?? 0,
                    speedBps = _mainVm?.AggregateSpeedBps ?? 0
                }));

            default:
                return new IpcResponse(false, $"Unknown command: {request.Command}");
        }
    }

    private async void ExitApplicationExplicitly()
    {
        try
        {
            _mainWindow?.PrepareForExplicitExit();
            await CleanShutdownAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Shutdown", "Error during clean shutdown.", ex);
        }
        finally
        {
            Shutdown(0);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_shutdownStarted)
        {
            try
            {
                Task.Run(CleanShutdownAsync).Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                AppLogger.Error("OnExit", "Error during fallback shutdown.", ex);
            }
        }

        base.OnExit(e);
    }

    private async Task CleanShutdownAsync()
    {
        if (_shutdownStarted)
        {
            return;
        }

        _shutdownStarted = true;

        _trayIcon?.Dispose();
        _trayIcon = null;

        if (_ipcServer is not null)
        {
            await _ipcServer.DisposeAsync().ConfigureAwait(false);
            _ipcServer = null;
        }

        _mainVm?.Dispose();
        _mainVm = null;

        if (_manager is not null)
        {
            await _manager.DisposeAsync().ConfigureAwait(false);
            _manager = null;
        }

        if (_store is not null)
        {
            await _store.DisposeAsync().ConfigureAwait(false);
            _store = null;
        }

        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch
        {
        }

        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }
}

using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RemoteDesk.App.ViewModels;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Data;
using RemoteDesk.Host;
using RemoteDesk.Installer;
using RemoteDesk.Network;
using RemoteDesk.Viewer;
using Serilog;

namespace RemoteDesk.App;

public partial class App : Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var exeName = Path.GetFileName(Environment.ProcessPath);
        var isElevated = InstallOptions.IsProcessElevated();
        var installOptions = InstallOptions.Parse(e.Args, isElevated, exeName);
        if (installOptions.ShouldEnterInstallerFlow)
        {
            if (installOptions.IsSilent)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var engine = new InstallEngine();
                var result = installOptions.IsUninstall
                    ? await engine.UninstallAsync(installOptions)
                    : await engine.InstallAsync(installOptions);
                Shutdown(result.Success ? 0 : 1);
                return;
            }

            ShutdownMode = ShutdownMode.OnMainWindowClose;
            var installerWindow = new InstallerWindow(installOptions, isElevated);
            MainWindow = installerWindow;
            installerWindow.Show();
            return;
        }

        var options = new RemoteDeskOptions();
        var dataDirArg = e.Args.FirstOrDefault(a => a.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(dataDirArg))
        {
            options.DataDirectory = dataDirArg["--data-dir=".Length..].Trim('"');
        }

        Directory.CreateDirectory(options.DataDirectory);
        Directory.CreateDirectory(options.LogDirectory);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.Debug()
            .WriteTo.File(
                path: Path.Combine(options.LogDirectory, "ldr-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                shared: true)
            .CreateLogger();

        RegisterGlobalExceptionHandlers();

        try
        {
            var appVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
            Log.Information("Starting LDR (Local Device Remote) v{Version} (Machine={MachineName})", appVersion, Environment.MachineName);

            _host = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder(e.Args)
                .UseSerilog()
                .ConfigureServices((_, services) =>
                {
                    services.AddSingleton(options);
                    services.AddRemoteDeskData(options);
                    services.AddRemoteDeskHost();
                    services.AddRemoteDeskNetwork();
                    services.AddRemoteDeskViewer();

                    // Services
                    services.AddSingleton<Services.IRemoteSessionWindowService, Services.RemoteSessionWindowService>();
                    services.AddSingleton<RemoteDesk.Core.Abstractions.IHostApprovalService, Services.WpfHostApprovalService>();
                    services.AddSingleton<RemoteDesk.Core.Abstractions.IFileTransferApprovalService, Services.WpfFileTransferApprovalService>();

                    // ViewModels
                    services.AddSingleton<DashboardViewModel>();
                    services.AddSingleton<DevicesViewModel>();
                    services.AddSingleton<RemoteSessionsViewModel>();
                    services.AddSingleton<FileTransferViewModel>();
                    services.AddSingleton<ConnectionHistoryViewModel>();
                    services.AddSingleton<SettingsViewModel>();
                    services.AddSingleton<MainViewModel>();

                    // Shell Window
                    services.AddSingleton<MainWindow>();
                })
                .Build();

            var initializer = _host.Services.GetRequiredService<IDatabaseInitializer>();
            await initializer.InitializeAsync();

            var settingsViewModel = _host.Services.GetRequiredService<SettingsViewModel>();
            await settingsViewModel.LoadAsync();

            await _host.StartAsync();

            var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
            await mainViewModel.InitializeAsync();

            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;
            mainWindow.Show();

            // Support automated smoke-test verification without blocking CI/headless runs
            if (e.Args.Any(arg => string.Equals(arg, "--smoke-test", StringComparison.OrdinalIgnoreCase)))
            {
                Log.Information("Smoke test mode detected: window initialized cleanly, shutting down.");
                await Task.Delay(750);
                Shutdown(0);
            }
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "LDR (Local Device Remote) failed during startup");
            MessageBox.Show(
                $"LDR (Local Device Remote) gagal dijalankan:\n{ex.Message}",
                "LDR (Local Device Remote) - Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            try
            {
                var viewer = _host.Services.GetService<RemoteDesk.Core.Abstractions.IViewerSessionManager>();
                if (viewer is not null)
                {
                    await viewer.DisconnectAllAsync();
                }

                await _host.StopAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                _host.Dispose();
            }
        }

        Log.Information("LDR (Local Device Remote) exited with code {ExitCode}", e.ApplicationExitCode);
        await Log.CloseAndFlushAsync();
        base.OnExit(e);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled WPF Dispatcher exception caught (prevented force-close).");
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                Log.Fatal(ex, "Unhandled AppDomain exception (IsTerminating={IsTerminating}).", args.IsTerminating);
            }
            else
            {
                Log.Fatal("Unhandled non-CLR AppDomain exception: {Object} (IsTerminating={IsTerminating}).", args.ExceptionObject, args.IsTerminating);
            }

            Log.CloseAndFlush();
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved Task exception caught.");
            args.SetObserved();
        };
    }
}

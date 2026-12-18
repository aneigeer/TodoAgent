using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using TodoAgent.Agent.Observability;
using TodoAgent.Desktop.Services;
using TodoAgent.Desktop.ViewModels;
using TodoAgent.Desktop.Views;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Search;
using TodoAgent.Domain.Speech;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Audio;
using TodoAgent.Infrastructure.Logging;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Desktop;

public sealed partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private Logger? _logger;
    private MainWindowViewModel? _mainViewModel;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var dataDir = AppLaunchContext.ResolveDataDirectory();
            var paths = new AppDataPaths(dataDir);
            paths.EnsureDirectoriesExist();

            _logger = AppLoggerFactory.CreateLogger(paths.LogsDirectory);
            Log.Logger = _logger;
            _logger.Information(
                "TodoAgent Desktop starting up. Profile={Profile} DataDirectory={Dir}",
                AppLaunchContext.ProfileName ?? "default",
                paths.BaseDirectory);

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                if (args.ExceptionObject is Exception ex)
                {
                    _logger?.Fatal(ex, "Unhandled AppDomain exception (IsTerminating={IsTerminating})", args.IsTerminating);
                }
            };

            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                _logger?.Error(args.Exception, "Unobserved task exception");
                args.SetObserved();
            };

            var services = new ServiceCollection();
            ConfigureServices(services, paths, _logger);
            _serviceProvider = services.BuildServiceProvider();
            // Activate OpenTelemetry ActivityListener + MeterListener immediately so StartActivity() is never a no-op.
            _ = _serviceProvider.GetRequiredService<AgentTelemetryExporter>();

            _mainViewModel = _serviceProvider.GetRequiredService<MainWindowViewModel>();
            if (!string.IsNullOrWhiteSpace(AppLaunchContext.ProfileName))
            {
                _mainViewModel.Title = $"TodoAgent ({AppLaunchContext.ProfileName})";
            }

            _mainViewModel.ThemeChanged += (_, preference) => ApplyTheme(preference);
            ActualThemeVariantChanged += (_, _) => SyncThemeToggle();

            var window = _serviceProvider.GetRequiredService<MainWindow>();
            window.BeforeCloseAsync = DisposeServicesAsync;
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => DisposeServices();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices(IServiceCollection services, AppDataPaths paths, Logger logger)
    {
        services.AddSingleton(_ => new AgentTelemetryExporter(paths.LogsDirectory,
            diagnostic: message => logger.Warning("{TelemetryDiagnostic}", message)));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Serilog.ILogger>(logger);
        services.AddSingleton<IMessenger>(new WeakReferenceMessenger());

        services.AddSingleton(_ => SqliteTodoRepository.FromDatabasePath(paths.DatabasePath, logger));
        services.AddSingleton<ITodoRepository>(sp => sp.GetRequiredService<SqliteTodoRepository>());
        services.AddSingleton<ITodoReadRepository>(sp => sp.GetRequiredService<SqliteTodoRepository>());
        services.AddSingleton<ITeamSyncSessionStore>(sp => sp.GetRequiredService<SqliteTodoRepository>());
        services.AddSingleton<IUndoHistoryStore>(sp => sp.GetRequiredService<SqliteTodoRepository>());
        services.AddSingleton<IAgentRunStore>(sp => sp.GetRequiredService<SqliteTodoRepository>());

        services.AddSingleton(_ => new AppSettingsStore(paths.SettingsPath, logger: logger));
        services.AddSingleton<IEmbeddingProvider>(sp =>
        {
            var settingsStore = sp.GetRequiredService<AppSettingsStore>();
            return new ConfigurableEmbeddingProvider(() => settingsStore.CurrentSnapshot);
        });
        services.AddSingleton<IHybridSearchService>(sp => new SqliteHybridSearchService(
            sp.GetRequiredService<SqliteTodoRepository>(),
            sp.GetRequiredService<IEmbeddingProvider>(),
            sp.GetRequiredService<TimeProvider>(),
            logger));

        services.AddSingleton<UndoService>(sp => new UndoService(
            sp.GetRequiredService<ITodoRepository>(),
            historyStore: sp.GetRequiredService<IUndoHistoryStore>()));
        services.AddSingleton<IUndoService>(sp => sp.GetRequiredService<UndoService>());

        services.AddSingleton<IAgentRunnerFactory>(sp => new AgentRunnerFactory(
            sp.GetRequiredService<ITodoReadRepository>(),
            sp.GetRequiredService<AppSettingsStore>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IHybridSearchService>()));

        services.AddSingleton<IMeetingAudioRecorder>(_ => new WindowsMeetingAudioRecorder(paths.RecordingsDirectory, logger));
        services.AddSingleton(_ => new WhisperModelManager(paths.ModelsDirectory));
        services.AddSingleton<ISpeechServiceFactory>(sp => new SpeechServiceFactory(
            sp.GetRequiredService<AppSettingsStore>(),
            sp.GetRequiredService<WhisperModelManager>(),
            logger));

        services.AddSingleton(sp => new LanTeamSyncHost(
            sp.GetRequiredService<ITodoRepository>(),
            sp.GetRequiredService<TimeProvider>(),
            logger,
            sp.GetRequiredService<ITeamSyncSessionStore>(),
            certificatePath: Path.Combine(paths.BaseDirectory, "lan-sync-cert.pfx")));

        services.AddSingleton(sp => new LanTeamSyncClient(
            sp.GetRequiredService<ITodoRepository>(),
            logger: logger));

        services.AddSingleton(sp => new MainWindowViewModel(
            sp.GetRequiredService<ITodoRepository>(),
            sp.GetRequiredService<IUndoService>(),
            sp.GetRequiredService<AppSettingsStore>(),
            sp.GetRequiredService<IAgentRunnerFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            logger,
            undoToastDuration: null,
            meetingRecorder: sp.GetRequiredService<IMeetingAudioRecorder>(),
            speechServiceFactory: sp.GetRequiredService<ISpeechServiceFactory>(),
            syncHost: sp.GetRequiredService<LanTeamSyncHost>(),
            syncClient: sp.GetRequiredService<LanTeamSyncClient>(),
            uiDispatcher: action => Dispatcher.UIThread.Post(action),
            messenger: sp.GetRequiredService<IMessenger>(),
            agentRunStore: sp.GetRequiredService<IAgentRunStore>()));

        services.AddSingleton<MainWindow>();
    }

    private void ApplyTheme(AppThemePreference preference)
    {
        RequestedThemeVariant = preference switch
        {
            AppThemePreference.Light => ThemeVariant.Light,
            AppThemePreference.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        SyncThemeToggle();
    }

    private void SyncThemeToggle()
    {
        if (_mainViewModel is not null)
        {
            _mainViewModel.IsDarkTheme = ActualThemeVariant == ThemeVariant.Dark;
        }
    }

    private async Task DisposeServicesAsync()
    {
        var services = _serviceProvider;
        _serviceProvider = null;
        try
        {
            if (services is not null)
            {
                await services.DisposeAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            DisposeServices();
        }
    }

    private void DisposeServices()
    {
        _serviceProvider?.Dispose();
        _serviceProvider = null;
        _logger?.Information("TodoAgent Desktop shutting down cleanly.");
        _logger?.Dispose();
        _logger = null;
    }
}

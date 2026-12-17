using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Serilog;
using Serilog.Core;
using TodoAgent.Desktop.Services;
using TodoAgent.Desktop.ViewModels;
using TodoAgent.Desktop.Views;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Audio;
using TodoAgent.Infrastructure.Logging;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Desktop;

public sealed partial class App : Application
{
    private Logger? _logger;
    private SqliteTodoRepository? _repository;
    private UndoService? _undoService;
    private AgentRunnerFactory? _agentRunnerFactory;
    private WindowsMeetingAudioRecorder? _meetingRecorder;
    private SpeechServiceFactory? _speechServiceFactory;
    private LanTeamSyncHost? _syncHost;
    private LanTeamSyncClient? _syncClient;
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

            _repository = SqliteTodoRepository.FromDatabasePath(paths.DatabasePath, _logger);
            _undoService = new UndoService(_repository);
            var settingsStore = new AppSettingsStore(paths.SettingsPath, logger: _logger);
            _agentRunnerFactory = new AgentRunnerFactory(_repository, settingsStore, TimeProvider.System);
            _meetingRecorder = new WindowsMeetingAudioRecorder(paths.RecordingsDirectory, _logger);
            var whisperModelManager = new WhisperModelManager(paths.ModelsDirectory);
            _speechServiceFactory = new SpeechServiceFactory(settingsStore, whisperModelManager, _logger);
            _syncHost = new LanTeamSyncHost(_repository, TimeProvider.System, _logger);
            _syncClient = new LanTeamSyncClient(_repository, logger: _logger);

            _mainViewModel = new MainWindowViewModel(
                _repository,
                _undoService,
                settingsStore,
                _agentRunnerFactory,
                TimeProvider.System,
                _logger,
                undoToastDuration: null,
                meetingRecorder: _meetingRecorder,
                speechServiceFactory: _speechServiceFactory,
                syncHost: _syncHost,
                syncClient: _syncClient,
                uiDispatcher: action => Dispatcher.UIThread.Post(action));

            if (!string.IsNullOrWhiteSpace(AppLaunchContext.ProfileName))
            {
                _mainViewModel.Title = $"TodoAgent ({AppLaunchContext.ProfileName})";
            }

            _mainViewModel.ThemeChanged += (_, preference) => ApplyTheme(preference);
            ActualThemeVariantChanged += (_, _) => SyncThemeToggle();

            desktop.MainWindow = new MainWindow(_mainViewModel);
            desktop.Exit += (_, _) => DisposeServices();
        }

        base.OnFrameworkInitializationCompleted();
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

    private void DisposeServices()
    {
        _logger?.Information("TodoAgent Desktop shutting down.");
        _mainViewModel?.Dispose();
        _syncClient?.Dispose();
        _syncHost?.Dispose();
        _speechServiceFactory?.Dispose();
        _meetingRecorder?.Dispose();
        _agentRunnerFactory?.Dispose();
        _undoService?.Dispose();
        _repository?.Dispose();
        _logger?.Dispose();
    }
}

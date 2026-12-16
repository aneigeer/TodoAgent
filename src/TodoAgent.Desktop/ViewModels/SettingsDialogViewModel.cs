using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TodoAgent.Infrastructure.Audio;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class SettingsDialogViewModel : ObservableObject, IDisposable
{
    private static readonly string[] WhisperModelKeys = ["tiny", "base", "small"];
    private static readonly string[] LanguageKeys = ["auto", "zh", "ja", "en"];

    private readonly AppSettings _original;
    private readonly WhisperModelManager? _modelManager;
    private CancellationTokenSource? _downloadCts;

    [ObservableProperty]
    private bool _useDemoMode;

    [ObservableProperty]
    private string _baseUrl;

    [ObservableProperty]
    private string _model;

    [ObservableProperty]
    private string _apiKey;

    [ObservableProperty]
    private int _timeoutSeconds;

    [ObservableProperty]
    private int _selectedThemeIndex;

    // Speech / ASR settings
    [ObservableProperty]
    private int _selectedSpeechEngineIndex;

    [ObservableProperty]
    private int _selectedWhisperModelIndex;

    [ObservableProperty]
    private int _selectedLanguageIndex;

    [ObservableProperty]
    private string _apiTranscriptionModel;

    [ObservableProperty]
    private bool _isDownloadingModel;

    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private string _modelStatusText = string.Empty;

    public SettingsDialogViewModel(
        AppSettings currentSettings,
        ApiKeySource resolvedKeySource,
        WhisperModelManager? modelManager = null)
    {
        ArgumentNullException.ThrowIfNull(currentSettings);
        _original = currentSettings;
        _modelManager = modelManager;

        _useDemoMode = currentSettings.Llm.UseDemoMode;
        _baseUrl = currentSettings.Llm.BaseUrl;
        _model = currentSettings.Llm.Model;
        _apiKey = currentSettings.Llm.ApiKey;
        _timeoutSeconds = currentSettings.Llm.TimeoutSeconds;
        _selectedThemeIndex = (int)currentSettings.Theme;

        _selectedSpeechEngineIndex = (int)currentSettings.Speech.EngineMode;
        _selectedWhisperModelIndex = Array.IndexOf(WhisperModelKeys, currentSettings.Speech.WhisperModel);
        if (_selectedWhisperModelIndex < 0)
        {
            _selectedWhisperModelIndex = 1;
        }

        _selectedLanguageIndex = Array.IndexOf(LanguageKeys, currentSettings.Speech.LanguageHint);
        if (_selectedLanguageIndex < 0)
        {
            _selectedLanguageIndex = 0;
        }

        _apiTranscriptionModel = currentSettings.Speech.ApiTranscriptionModel;

        ApiKeySourceHint = resolvedKeySource switch
        {
            ApiKeySource.Environment => "当前已检测到环境变量 TODOAGENT_API_KEY / OPENAI_API_KEY（将优先于下方配置生效）。",
            ApiKeySource.SavedSettings => "当前使用本地配置中保存的 API Key（推荐改用环境变量 TODOAGENT_API_KEY 注入）。",
            _ => "未设置 API Key。可直接使用 Demo 本地引擎，或通过环境变量 TODOAGENT_API_KEY / 下方表单配置。",
        };

        RefreshModelStatus();
    }

    public string ApiKeySourceHint { get; }

    public bool IsApiConfigEnabled => !UseDemoMode;

    public bool CanDownloadSelectedModel => _modelManager is not null && !IsDownloadingModel;

    partial void OnUseDemoModeChanged(bool value) => OnPropertyChanged(nameof(IsApiConfigEnabled));

    partial void OnSelectedWhisperModelIndexChanged(int value) => RefreshModelStatus();

    partial void OnIsDownloadingModelChanged(bool value) => OnPropertyChanged(nameof(CanDownloadSelectedModel));

    [RelayCommand]
    private async Task DownloadSelectedModelAsync()
    {
        if (_modelManager is null || IsDownloadingModel)
        {
            return;
        }

        var key = GetSelectedWhisperModelKey();
        if (_modelManager.IsModelDownloaded(key))
        {
            RefreshModelStatus();
            return;
        }

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();

        IsDownloadingModel = true;
        DownloadProgressPercent = 0;
        ModelStatusText = $"正在从 HuggingFace 下载 Whisper {key} 模型到本地目录…";

        try
        {
            var progress = new Progress<double>(ratio =>
            {
                DownloadProgressPercent = Math.Round(ratio * 100.0, 1);
                ModelStatusText = string.Format(
                    CultureInfo.InvariantCulture,
                    "正在下载 Whisper {0} 模型：{1:0.0}%",
                    key,
                    DownloadProgressPercent);
            });

            await _modelManager.DownloadModelAsync(key, progress, _downloadCts.Token).ConfigureAwait(true);
            DownloadProgressPercent = 100;
            RefreshModelStatus();
        }
        catch (OperationCanceledException)
        {
            ModelStatusText = "已取消模型下载。";
        }
        catch (Exception ex)
        {
            ModelStatusText = $"下载失败（请检查网络/代理）：{ex.Message}";
        }
        finally
        {
            IsDownloadingModel = false;
        }
    }

    [RelayCommand]
    private void CancelModelDownload()
    {
        _downloadCts?.Cancel();
    }

    public AppSettings BuildUpdatedSettings()
    {
        var theme = Enum.IsDefined(typeof(AppThemePreference), SelectedThemeIndex)
            ? (AppThemePreference)SelectedThemeIndex
            : AppThemePreference.System;

        var speechMode = Enum.IsDefined(typeof(SpeechEngineMode), SelectedSpeechEngineIndex)
            ? (SpeechEngineMode)SelectedSpeechEngineIndex
            : SpeechEngineMode.Auto;

        return _original with
        {
            Theme = theme,
            Llm = _original.Llm with
            {
                UseDemoMode = UseDemoMode,
                BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? "https://api.openai.com/v1" : BaseUrl.Trim(),
                Model = string.IsNullOrWhiteSpace(Model) ? "gpt-4o-mini" : Model.Trim(),
                ApiKey = ApiKey?.Trim() ?? string.Empty,
                TimeoutSeconds = Math.Clamp(TimeoutSeconds, 5, 180),
            },
            Speech = _original.Speech with
            {
                EngineMode = speechMode,
                WhisperModel = GetSelectedWhisperModelKey(),
                LanguageHint = GetSelectedLanguageKey(),
                ApiTranscriptionModel = string.IsNullOrWhiteSpace(ApiTranscriptionModel)
                    ? "whisper-1"
                    : ApiTranscriptionModel.Trim(),
            },
        };
    }

    public void Dispose()
    {
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
    }

    private string GetSelectedWhisperModelKey() =>
        SelectedWhisperModelIndex >= 0 && SelectedWhisperModelIndex < WhisperModelKeys.Length
            ? WhisperModelKeys[SelectedWhisperModelIndex]
            : "base";

    private string GetSelectedLanguageKey() =>
        SelectedLanguageIndex >= 0 && SelectedLanguageIndex < LanguageKeys.Length
            ? LanguageKeys[SelectedLanguageIndex]
            : "auto";

    private void RefreshModelStatus()
    {
        var key = GetSelectedWhisperModelKey();
        if (_modelManager is null)
        {
            ModelStatusText = "当前未启用本地 Whisper 模型管理器。";
            return;
        }

        ModelStatusText = _modelManager.IsModelDownloaded(key)
            ? $"✓ 已就绪：Whisper {key} 模型已下载到本机，可完全离线转写会议录音。"
            : $"未下载：点击下方按钮按需下载 Whisper {key} 到本地（模型不进 Git 仓库）。";
    }
}

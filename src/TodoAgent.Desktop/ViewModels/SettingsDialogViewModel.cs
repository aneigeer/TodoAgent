using CommunityToolkit.Mvvm.ComponentModel;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class SettingsDialogViewModel : ObservableObject
{
    private readonly AppSettings _original;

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

    public SettingsDialogViewModel(AppSettings currentSettings, ApiKeySource resolvedKeySource)
    {
        ArgumentNullException.ThrowIfNull(currentSettings);
        _original = currentSettings;

        _useDemoMode = currentSettings.Llm.UseDemoMode;
        _baseUrl = currentSettings.Llm.BaseUrl;
        _model = currentSettings.Llm.Model;
        _apiKey = currentSettings.Llm.ApiKey;
        _timeoutSeconds = currentSettings.Llm.TimeoutSeconds;
        _selectedThemeIndex = (int)currentSettings.Theme;

        ApiKeySourceHint = resolvedKeySource switch
        {
            ApiKeySource.Environment => "当前已检测到环境变量 TODOAGENT_API_KEY / OPENAI_API_KEY（将优先于下方配置生效）。",
            ApiKeySource.SavedSettings => "当前使用本地配置中保存的 API Key（推荐改用环境变量 TODOAGENT_API_KEY 注入）。",
            _ => "未设置 API Key。可直接使用 Demo 本地引擎，或通过环境变量 TODOAGENT_API_KEY / 下方表单配置。",
        };
    }

    public string ApiKeySourceHint { get; }

    public bool IsApiConfigEnabled => !UseDemoMode;

    partial void OnUseDemoModeChanged(bool value) => OnPropertyChanged(nameof(IsApiConfigEnabled));

    public AppSettings BuildUpdatedSettings()
    {
        var theme = Enum.IsDefined(typeof(AppThemePreference), SelectedThemeIndex)
            ? (AppThemePreference)SelectedThemeIndex
            : AppThemePreference.System;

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
        };
    }
}

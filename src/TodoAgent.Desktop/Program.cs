using Avalonia;

namespace TodoAgent.Desktop;

internal static class AppLaunchContext
{
    public static string? ProfileName { get; set; }

    public static string ResolveDataDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(ProfileName))
        {
            return Path.Combine(root, "TodoAgent");
        }

        var safe = new string(ProfileName.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        return string.IsNullOrWhiteSpace(safe)
            ? Path.Combine(root, "TodoAgent")
            : Path.Combine(root, $"TodoAgent-{safe}");
    }
}

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            {
                AppLaunchContext.ProfileName = arg["--profile=".Length..].Trim();
            }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();
}

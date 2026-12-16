using System.Globalization;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace TodoAgent.Infrastructure.Logging;

/// <summary>
/// Configures structured rolling file logging via Serilog for diagnostics and unhandled crash capture.
/// </summary>
public static class AppLoggerFactory
{
    public static Logger CreateLogger(string logsDirectory, LogEventLevel minimumLevel = LogEventLevel.Information)
    {
        if (string.IsNullOrWhiteSpace(logsDirectory))
        {
            throw new ArgumentException("Logs directory cannot be empty.", nameof(logsDirectory));
        }

        Directory.CreateDirectory(logsDirectory);
        var logFilePath = Path.Combine(logsDirectory, "todoagent-.log");

        return new LoggerConfiguration()
            .MinimumLevel.Is(minimumLevel)
            .Enrich.FromLogContext()
            .WriteTo.Debug(formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.File(
                path: logFilePath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                formatProvider: CultureInfo.InvariantCulture)
            .CreateLogger();
    }
}

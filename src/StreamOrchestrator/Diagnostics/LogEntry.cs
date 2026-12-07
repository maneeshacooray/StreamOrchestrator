namespace StreamOrchestrator.Diagnostics;

/// <summary>Severity of a log line, normalized across app events and libmpv messages.</summary>
public enum LogLevel { Trace, Debug, Info, Warn, Error }

/// <summary>One line in the diagnostics log (app event or libmpv message).</summary>
public sealed class LogEntry
{
    public DateTime Time { get; init; } = DateTime.Now;
    public LogLevel Level { get; init; }
    public string Source { get; init; } = "app";
    public string Message { get; init; } = "";

    public string TimeText => Time.ToString("HH:mm:ss.fff");
    public string LevelText => Level.ToString().ToUpperInvariant();

    /// <summary>Full, copy/save-ready single line.</summary>
    public string Line => $"{TimeText}  {LevelText,-5}  {Source,-6}  {Message}";

    /// <summary>Maps an mpv log level string (fatal/error/warn/info/v/debug/trace) to <see cref="LogLevel"/>.</summary>
    public static LogLevel FromMpvLevel(string? level) => level switch
    {
        "fatal" or "error" => LogLevel.Error,
        "warn" => LogLevel.Warn,
        "info" => LogLevel.Info,
        "v" or "debug" => LogLevel.Debug,
        _ => LogLevel.Trace,
    };
}

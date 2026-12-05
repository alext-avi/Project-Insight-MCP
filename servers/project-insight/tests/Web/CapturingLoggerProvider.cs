using Microsoft.Extensions.Logging;

namespace ProjectInsightMCP.Tests.Web;

/// <summary>Keeps every formatted log message and exception the app writes.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly List<string> _lines = new();

    /// <summary>A copy: the app can still be logging (the MCP request log writes after the response is sent).</summary>
    public List<string> Lines
    {
        get
        {
            lock (_lines)
                return _lines.ToList();
        }
    }

    public ILogger CreateLogger(string category) => new Logger(this, category);
    public void Dispose() { }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        {
            lock (owner._lines)
                owner._lines.Add($"{category} {level}: {format(state, ex)} {ex}");
        }
    }
}

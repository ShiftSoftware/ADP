using Microsoft.Extensions.Logging;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>Writes the app's own text of an exception into the message, and never the exception itself.</summary>
internal sealed class DescribingLogger(ILogger inner, Func<Exception, string> describe) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (exception is null)
            inner.Log(logLevel, eventId, state, null, formatter);
        else
            inner.Log(logLevel, eventId, state, null, (values, _) => $"{formatter(values, null)} {describe(exception)}");
    }
}

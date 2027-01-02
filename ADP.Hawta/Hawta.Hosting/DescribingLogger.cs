using Microsoft.Extensions.Logging;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>Writes the app's own text of an exception into the message, and never the exception itself.</summary>
internal sealed class DescribingLogger(ILogger inner, Func<Exception, string> describe) : ILogger
{
    /// <summary>The log for an error of the settings or of the estate's <see cref="IHawtaEstate.Build"/>: nothing is read yet, and a person needs its text.</summary>
    public static ILogger BeforeAnythingIsRead(ILogger logger) => logger is DescribingLogger describing ? describing.Inner : logger;

    private ILogger Inner => inner;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (exception is null)
        {
            inner.Log(logLevel, eventId, state, null, formatter);
            return;
        }

        var text = Describe(exception);
        inner.Log(logLevel, eventId, state, null, (values, _) => $"{formatter(values, null)} {text}");
    }

    // The app's function can fail on an exception that it does not expect. That must not lose the log line or stop the app.
    private string Describe(Exception exception)
    {
        try
        {
            return describe(exception);
        }
        catch (Exception failure)
        {
            return $"{exception.GetType().Name} (its text could not be made: {failure.GetType().Name})";
        }
    }
}

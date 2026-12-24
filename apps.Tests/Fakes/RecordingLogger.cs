using Microsoft.Extensions.Logging;

namespace apps.Tests.Fakes;

/// <summary>In-memory <see cref="ILogger{T}"/> for tests. Records every formatted message.</summary>
public sealed class RecordingLogger<T> : ILogger<T>
{
    /// <summary>Every logged message, in call order.</summary>
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
}

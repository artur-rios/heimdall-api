using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>Records what a class logs, formatted, for a test registered in its host in place of its logger.</summary>
public sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();
    private readonly ConcurrentQueue<Exception> _exceptions = new();

    public IReadOnlyCollection<(LogLevel Level, string Message)> Entries => _entries;

    /// <summary>The exceptions logged beside a message, in the order they were logged.</summary>
    public IReadOnlyCollection<Exception> Exceptions => _exceptions;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        _entries.Enqueue((logLevel, formatter(state, exception)));

        if (exception is not null)
        {
            _exceptions.Enqueue(exception);
        }
    }
}

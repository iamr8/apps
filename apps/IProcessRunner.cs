namespace apps;

/// <summary>
/// Abstraction over subprocess execution — mockable in tests.
/// </summary>
public interface IProcessRunner
{
    /// <summary>
    /// Runs <paramref name="exe"/> with <paramref name="args"/>, captures stdout/stderr,
    /// and returns the result. Concurrent invocations are throttled to a global cap of 6.
    /// </summary>
    Task<ProcessResult> RunAsync(string exe, string args, CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="RunAsync(string, string, CancellationToken)"/>, with <paramref name="environment"/> added to
    /// the variables the subprocess inherits.
    /// </summary>
    Task<ProcessResult> RunAsync(
        string exe,
        string args,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="RunAsync(string, string, CancellationToken)"/>, for a program that may wait for the user:
    /// it gets no keyboard input and is stopped after <paramref name="timeout"/>.
    /// </summary>
    Task<ProcessResult> RunAsync(
        string exe,
        string args,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Convenience overload — returns stdout on success, or throws on non-zero exit.
    /// </summary>
    Task<string> ReadOutputAsync(string exe, string args, CancellationToken cancellationToken = default);
}
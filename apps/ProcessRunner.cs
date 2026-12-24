using System.Collections.ObjectModel;
using System.Diagnostics;

using Microsoft.Extensions.Logging;

namespace apps;

/// <summary>
/// Runs subprocesses with a global concurrency cap (one per logical core, floor of 6) to avoid overloading the system.
/// stdout and stderr are read concurrently with WaitForExitAsync to prevent deadlocks
/// when a child fills its pipe buffer.
/// Each subprocess is killed after <see cref="DefaultTimeout"/>, or the timeout the caller gives, if it has not exited.
/// </summary>
public sealed class ProcessRunner(ILogger<ProcessRunner> logger) : IProcessRunner
{
    // Global cap on concurrent subprocesses. Child work (brew, npm, go, …) is I/O-bound —
    // mostly waiting on disk and network — so allow one per logical core (floor of 6) rather
    // than a fixed 6, which under-utilises modern multi-core Macs.
    private static readonly SemaphoreSlim Cap =
        new(Math.Max(6, Environment.ProcessorCount), Math.Max(6, Environment.ProcessorCount));

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public Task<ProcessResult> RunAsync(string exe, string args, CancellationToken cancellationToken = default)
        => RunAsync(exe, args, ReadOnlyDictionary<string, string>.Empty, cancellationToken);

    public Task<ProcessResult> RunAsync(
        string exe,
        string args,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken = default)
        => RunAsync(exe, args, environment, DefaultTimeout, closeInput: false, cancellationToken);

    /// <inheritdoc/>
    public Task<ProcessResult> RunAsync(
        string exe,
        string args,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => RunAsync(exe, args, ReadOnlyDictionary<string, string>.Empty, timeout, closeInput: true, cancellationToken);

    private async Task<ProcessResult> RunAsync(
        string exe,
        string args,
        IReadOnlyDictionary<string, string> environment,
        TimeSpan timeout,
        bool closeInput,
        CancellationToken cancellationToken)
    {
        logger.LogDebug("Running: {Exe} {Args}", exe, args);

        await Cap.WaitAsync(cancellationToken);
        try
        {
            using var proc = new Process();
            proc.StartInfo = BuildStartInfo(exe, args);
            foreach (var (name, value) in environment)
            {
                proc.StartInfo.Environment[name] = value;
            }

            proc.StartInfo.RedirectStandardInput = closeInput;
            proc.Start();
            if (closeInput)
            {
                proc.StandardInput.Close();
            }

            // Link the caller's token with a timeout so hung subprocesses are killed.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            var linked = timeoutCts.Token;

            // Read stdout + stderr concurrently with WaitForExitAsync.
            // WITHOUT concurrency the child can fill its pipe buffer and deadlock.
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(linked);
            var stderrTask = proc.StandardError.ReadToEndAsync(linked);

            try
            {
                await proc.WaitForExitAsync(linked);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Timeout fired, not caller cancellation — kill the hung process.
                TryKill(proc);
                logger.LogWarning("{Exe} {Args} killed after {Timeout}s timeout",
                    exe, args, timeout.TotalSeconds);
                return new ProcessResult(-1, string.Empty, $"Process timed out after {timeout.TotalSeconds}s");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            logger.LogDebug(
                "{Exe} exited {Code}; stdout={StdoutLen} chars stderr={StderrLen} chars",
                exe, proc.ExitCode, stdout.Length, stderr.Length);

            return new ProcessResult(proc.ExitCode, stdout, stderr);
        }
        finally
        {
            Cap.Release();
        }
    }

    public async Task<string> ReadOutputAsync(string exe, string args, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(exe, args, cancellationToken);
        if (!result.Success)
        {
            throw new InvalidOperationException($"`{exe} {args}` exited {result.ExitCode}: {result.StandardError.Trim()}");
        }

        return result.StandardOutput;
    }

    private static readonly string SafeWorkingDirectory =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static ProcessStartInfo BuildStartInfo(string exe, string args)
    {
        return new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = SafeWorkingDirectory
        };
    }

    private static void TryKill(Process proc)
    {
        try
        {
            proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort: process may have already exited between the timeout and kill.
        }
    }
}
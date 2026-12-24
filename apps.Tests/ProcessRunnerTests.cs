using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests;

/// <summary>Covers how <see cref="ProcessRunner"/> starts a subprocess.</summary>
public sealed class ProcessRunnerTests
{
    [Test]
    public async Task RunAsync_AddsVariablesToTheInheritedEnvironment()
    {
        // Breaks if the variables do not reach the subprocess, or if they replace the inherited ones such as PATH.
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);

        var result = await runner.RunAsync("/bin/sh", "-c \"echo $APPS_TEST_VALUE; echo ${PATH:+path}\"", new Dictionary<string, string> { ["APPS_TEST_VALUE"] = "set" });

        await Assert.That(result.StandardOutput).IsEqualTo("set\npath\n");
    }

    [Test]
    public async Task RunAsync_WithTimeout_GivesTheProgramNoInput()
    {
        // Breaks if the program can wait for the keyboard: cat then reads until the time limit and fails.
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);

        var result = await runner.RunAsync("/bin/cat", "", TimeSpan.FromSeconds(20));

        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.StandardOutput).IsEmpty();
    }

    [Test]
    [Timeout(20_000)]
    public async Task RunAsync_WithTimeout_StopsAProgramThatDoesNotEnd(CancellationToken cancellationToken)
    {
        // Breaks if the given limit is ignored: the default one is longer than this test may take.
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);

        var result = await runner.RunAsync("/bin/sleep", "50", TimeSpan.FromMilliseconds(100), cancellationToken);

        await Assert.That(result.Success).IsFalse();
    }
}

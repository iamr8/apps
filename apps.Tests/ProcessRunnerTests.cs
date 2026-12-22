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
}

namespace apps.Tests.Fakes;

/// <summary><see cref="TimeProvider"/> whose current time is set by the test.</summary>
public sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
{
    /// <summary>The time returned by <see cref="GetUtcNow"/>.</summary>
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

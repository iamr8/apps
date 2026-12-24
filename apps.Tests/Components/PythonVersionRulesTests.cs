using apps.Components.Python;

namespace apps.Tests.Components;

/// <summary>Covers <see cref="PythonVersionRules"/>: which PyPI release a Python minor version can install.</summary>
public sealed class PythonVersionRulesTests
{
    [Test]
    [Arguments("3.12.5", true)]
    [Arguments("2.8.19.20240106", true)]
    [Arguments("2.9.0.post0", false)]
    [Arguments("1.0rc1", false)]
    [Arguments("20240106", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task IsPlainNumeric_AcceptsOnlyDottedNumbers(string? version, bool expected)
    {
        await Assert.That(PythonVersionRules.IsPlainNumeric(version)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null, 9, true)]
    [Arguments("", 9, true)]
    [Arguments(">=3.10", 9, false)]
    [Arguments(">=3.10", 10, true)]
    [Arguments(">=3", 9, true)]
    [Arguments(">=2.7, !=3.0.*, !=3.1.*", 9, true)]
    [Arguments(">=2.7, !=3.0.*, !=3.9.*", 9, false)]
    [Arguments(">=3.8,<4", 12, true)]
    [Arguments(">=3.8,<3.12", 12, false)]
    [Arguments(">=3.8,<3.13", 12, true)]
    [Arguments("<=3.9", 9, false)]
    [Arguments(">3.8", 9, true)]
    [Arguments("==3.9.*", 9, true)]
    [Arguments("==3.9.*", 12, false)]
    [Arguments("~=3.8", 12, true)]
    [Arguments("~=3.8.1", 12, false)]
    [Arguments(">=3.9.2", 9, true)]
    [Arguments("not a specifier", 9, false)]
    public async Task Accepts_EvaluatesRequiresPython(string? specifier, int minor, bool expected)
    {
        await Assert.That(PythonVersionRules.Accepts(specifier, minor)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(9, "26.0.1")]
    [Arguments(12, "26.3.1")]
    public async Task FindNewest_PicksTheNewestReleaseForTheMinor(int minor, string expected)
    {
        var project = Project(
            ("9.0.3", ">=3.6", false),
            ("26.0.1", ">=3.9", false),
            ("26.3.1", ">=3.10", false));

        await Assert.That(PythonVersionRules.FindNewest(project, minor)).IsEqualTo(expected);
    }

    [Test]
    public async Task FindNewest_SkipsYankedPreReleaseAndEmptyReleases()
    {
        var project = Project(("1.9.0", null, false), ("1.10.0", null, false), ("1.11.0", null, true), ("2.0.0rc1", null, false));
        project.Releases["3.0.0"] = [];

        await Assert.That(PythonVersionRules.FindNewest(project, 12)).IsEqualTo("1.10.0");
    }

    [Test]
    public async Task FindNewest_NoInstallableRelease_ReturnsNull()
    {
        await Assert.That(PythonVersionRules.FindNewest(Project(("1.0.0", ">=3.13", false)), 9)).IsNull();
    }

    private static PypiProject Project(params (string Version, string? RequiresPython, bool Yanked)[] releases) =>
        new()
        {
            Releases = releases.ToDictionary(
                r => r.Version,
                r => new[] { new PypiFile { RequiresPython = r.RequiresPython, Yanked = r.Yanked } })
        };
}

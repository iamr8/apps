using System.Globalization;
using System.Text.RegularExpressions;

namespace apps.Components.Python;

/// <summary>Picks the newest PyPI release that a Python 3 minor version can install.</summary>
/// <remarks>
/// Only plain dotted numbers (<c>1.2.3</c>) are ordered. Pre-, post- and dev-releases follow PEP 440 rules
/// that <see cref="VersionComparer"/> does not know, so they are never offered as the latest version.
/// </remarks>
internal static partial class PythonVersionRules
{
    /// <summary>Returns <see langword="true"/> for two to four dotted numbers, such as <c>3.12.5</c>.</summary>
    internal static bool IsPlainNumeric(string? version) => version is not null && PlainNumeric().IsMatch(version);

    /// <summary>
    /// Evaluates a <c>Requires-Python</c> value such as <c>&gt;=3.8,!=3.9.*</c> for Python 3.<paramref name="minor"/>.
    /// A value that cannot be read rejects the release.
    /// </summary>
    /// <remarks>The minor version is assumed to be on its newest patch, because the check does not know the patch.</remarks>
    internal static bool Accepts(string? requiresPython, int minor)
    {
        var python = new Version(3, minor, int.MaxValue);
        var clauses = (requiresPython ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return clauses.All(clause => AcceptsClause(clause, python));
    }

    /// <summary>Returns the newest stable release with a file that Python 3.<paramref name="minor"/> can install, or <see langword="null"/>.</summary>
    internal static string? FindNewest(PypiProject project, int minor)
    {
        return project.Releases
            .Where(release => IsPlainNumeric(release.Key) && release.Value.Any(file => !file.Yanked && Accepts(file.RequiresPython, minor)))
            .Select(release => release.Key)
            .MaxBy(Version.Parse);
    }

    private static bool AcceptsClause(string clause, Version python)
    {
        var match = SpecifierClause().Match(clause);
        if (!match.Success)
        {
            return false;
        }

        var numbers = match.Groups["version"].Value.Split('.').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToArray();
        var bound = new Version(numbers[0], numbers.ElementAtOrDefault(1), numbers.ElementAtOrDefault(2));
        var isWildcard = match.Groups["wildcard"].Success;

        return match.Groups["operator"].Value switch
        {
            ">=" => python >= bound,
            ">" => python > bound,
            "<=" => python <= bound,
            "<" => python < bound,
            "==" => isWildcard ? HasPrefix(python, numbers) : python == bound,
            "!=" => isWildcard ? !HasPrefix(python, numbers) : python != bound,
            "~=" => python >= bound && HasPrefix(python, numbers[..^1]),
            _ => false
        };
    }

    private static bool HasPrefix(Version python, int[] prefix)
    {
        int[] parts = [python.Major, python.Minor, python.Build];
        return parts.AsSpan().StartsWith(prefix);
    }

    [GeneratedRegex(@"^\d{1,9}(\.\d{1,9}){1,3}$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex PlainNumeric();

    [GeneratedRegex(@"^(?<operator>>=|<=|==|!=|~=|>|<)\s*(?<version>\d{1,9}(\.\d{1,9}){0,2})(?<wildcard>\.\*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex SpecifierClause();
}

using System.Reflection;
using System.Text.RegularExpressions;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The API reports one version, and the CHANGELOG's newest release says what it is: the version in
///     <c>Directory.Build.shared.props</c> is bumped with the release entry, so the two cannot drift
///     apart unnoticed.
/// </summary>
public partial class ApiVersionTests
{
    /// <summary>The newest <c>## [x.y.z]</c> heading of the CHANGELOG that is not <c>Unreleased</c>.</summary>
    internal static string NewestChangelogRelease()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CHANGELOG.md")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        var heading = File.ReadLines(Path.Combine(directory.FullName, "CHANGELOG.md"))
            .Select(line => ReleaseHeading().Match(line))
            .First(match => match.Success);

        return heading.Groups[1].Value;
    }

    internal static string AssemblyVersion()
    {
        var informational = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

        var plus = informational.IndexOf('+');

        return plus < 0 ? informational : informational[..plus];
    }

    [UnitFact]
    public void GivenTheAssembly_WhenItsVersionIsRead_ThenItEqualsTheNewestChangelogRelease()
    {
        // Given
        var newest = NewestChangelogRelease();

        // When
        var version = AssemblyVersion();

        // Then
        Assert.Equal(newest, version);
    }

    [GeneratedRegex(@"^## \[(\d+\.\d+\.\d+)\]")]
    private static partial Regex ReleaseHeading();
}

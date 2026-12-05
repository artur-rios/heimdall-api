using System.Xml.Linq;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

// The owner's requirement (2026-12-05): the payment provider is replaceable. Only the Paddle project names Paddle, and
// only the WebApi project, which composes the host, references it.
public class BillingProviderIsolationTests
{
    private const string PaddleProject = "ArturRios.Heimdall.Billing.Paddle";
    private const string WebApiProject = "ArturRios.Heimdall.WebApi";

    private static string Src => Repository.PathTo("src");

    private static bool InBuildOutput(string path) =>
        path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj");

    private static IEnumerable<string> Projects() =>
        Directory.EnumerateFiles(Src, "*.csproj", SearchOption.AllDirectories).Where(path => !InBuildOutput(path));

    private static IEnumerable<string> References(string project) =>
        XDocument.Load(project).Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension(
                ((string)reference.Attribute("Include")!).Replace('\\', '/')));

    [UnitFact]
    public void GivenTheSources_WhenScanned_ThenOnlyThePaddleProjectNamesPaddle()
    {
        // Given
        var paddleDirectory = Path.Combine(Src, "Infrastructure", PaddleProject) + Path.DirectorySeparatorChar;
        var registration = Path.Combine(
            Src, "Presentation", WebApiProject, "Registration", "BillingRegistrationExtensions.cs");
        var offenders = new List<string>();

        // When
        foreach (var file in Directory.EnumerateFiles(Src, "*.cs", SearchOption.AllDirectories)
                     .Where(path => !InBuildOutput(path) && !path.StartsWith(paddleDirectory, StringComparison.Ordinal)))
        {
            var lines = File.ReadAllLines(file);

            for (var index = 0; index < lines.Length; index++)
            {
                if (!lines[index].Contains("paddle", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var allowed = file == registration
                              && (lines[index].Contains("using ArturRios.Heimdall.Billing.Paddle;", StringComparison.Ordinal)
                                  || lines[index].Contains(".AddPaddleBilling(", StringComparison.Ordinal)
                                  || lines[index].Contains("PaddleBillingRegistration.ProviderName", StringComparison.Ordinal));

                if (!allowed)
                {
                    offenders.Add($"{Path.GetRelativePath(Src, file)}:{index + 1}");
                }
            }
        }

        // Then
        Assert.True(offenders.Count == 0, $"Paddle is named outside its project: {string.Join(", ", offenders)}");
    }

    [UnitFact]
    public void GivenTheProjects_WhenReferencesAreRead_ThenOnlyWebApiReferencesThePaddleProject()
    {
        // When
        var referencing = Projects()
            .Where(project => References(project).Contains(PaddleProject))
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();

        // Then
        Assert.Equal([WebApiProject], referencing);
    }

    [UnitFact]
    public void GivenThePaddleProject_WhenReferencesAreRead_ThenItReferencesOnlySharedAndDomain()
    {
        // Given
        var project = Path.Combine(Src, "Infrastructure", PaddleProject, $"{PaddleProject}.csproj");

        // When
        var references = References(project).Order().ToList();

        // Then
        Assert.Equal(["ArturRios.Heimdall.Domain", "ArturRios.Heimdall.Shared"], references);
    }
}

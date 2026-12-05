using System.Xml.Linq;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

// The owner's requirement (2026-12-05): the payment provider is replaceable. Every provider lives in a project of its
// own, src/Infrastructure/ArturRios.Heimdall.Billing.<Provider>, and only that project names it; only the WebApi
// project, which composes the host, references a provider's project; and a provider's project references only Shared
// and Domain. The provider's name is the project name's suffix, so a second provider is held to the same rules the
// day its project is added. The one allowance is the provider's registration in BillingRegistrationExtensions.cs: its
// using, its Add<Provider>Billing call and its ProviderName constant.
public class BillingProviderIsolationTests
{
    private const string ProviderProjectPrefix = "ArturRios.Heimdall.Billing.";
    private const string WebApiProject = "ArturRios.Heimdall.WebApi";

    private static string Src => Repository.PathTo("src");

    private static bool InBuildOutput(string path) =>
        path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj");

    private static IEnumerable<string> Projects(string src) =>
        Directory.EnumerateFiles(src, "*.csproj", SearchOption.AllDirectories).Where(path => !InBuildOutput(path));

    private static IEnumerable<string> References(string project) =>
        XDocument.Load(project).Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension(
                ((string)reference.Attribute("Include")!).Replace('\\', '/')));

    /// <summary>Every provider's project under <c>Infrastructure</c>, with the provider's name.</summary>
    private static List<(string Name, string Project)> Providers(string src) =>
        [.. Projects(src)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(project => project.StartsWith(ProviderProjectPrefix, StringComparison.Ordinal)
                              && project.Length > ProviderProjectPrefix.Length)
            .Select(project => (project[ProviderProjectPrefix.Length..], project))
            .Order()];

    /// <summary>Every line of a <c>.cs</c> file outside a provider's project that names that provider.</summary>
    private static List<string> NamingOffenders(string src)
    {
        var registration = Path.Combine(
            src, "Presentation", WebApiProject, "Registration", "BillingRegistrationExtensions.cs");
        var offenders = new List<string>();

        foreach (var (name, project) in Providers(src))
        {
            var own = Path.Combine(src, "Infrastructure", project) + Path.DirectorySeparatorChar;

            foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
                         .Where(path => !InBuildOutput(path) && !path.StartsWith(own, StringComparison.Ordinal)))
            {
                var lines = File.ReadAllLines(file);

                for (var index = 0; index < lines.Length; index++)
                {
                    if (!lines[index].Contains(name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var allowed = file == registration
                                  && (lines[index].Contains($"using {project};", StringComparison.Ordinal)
                                      || lines[index].Contains($".Add{name}Billing(", StringComparison.Ordinal)
                                      || lines[index].Contains($"{name}BillingRegistration.ProviderName", StringComparison.Ordinal));

                    if (!allowed)
                    {
                        offenders.Add($"{name}: {Path.GetRelativePath(src, file)}:{index + 1}");
                    }
                }
            }
        }

        return offenders;
    }

    /// <summary>Every project other than WebApi that references a provider's project.</summary>
    private static List<string> ReferenceOffenders(string src)
    {
        var providers = Providers(src).Select(provider => provider.Project).ToHashSet();

        return
        [
            .. Projects(src)
                .Select(path => (Name: Path.GetFileNameWithoutExtension(path), References: References(path).ToList()))
                .Where(project => project.Name != WebApiProject && project.References.Any(providers.Contains))
                .Select(project => project.Name)
                .Order()
        ];
    }

    /// <summary>Every provider's project that references anything but Shared and Domain.</summary>
    private static List<string> ProviderReferenceOffenders(string src)
    {
        string[] allowed = ["ArturRios.Heimdall.Domain", "ArturRios.Heimdall.Shared"];

        return
        [
            .. Providers(src)
                .Select(provider => (provider.Project,
                    Extra: References(Path.Combine(src, "Infrastructure", provider.Project, $"{provider.Project}.csproj"))
                        .Except(allowed).ToList()))
                .Where(provider => provider.Extra.Count > 0)
                .Select(provider => $"{provider.Project} -> {string.Join(", ", provider.Extra)}")
        ];
    }

    [UnitFact]
    public void GivenTheSources_WhenScanned_ThenPaddleIsAmongTheProviders()
    {
        Assert.Contains(("Paddle", "ArturRios.Heimdall.Billing.Paddle"), Providers(Src));
    }

    [UnitFact]
    public void GivenTheSources_WhenScanned_ThenOnlyEachProvidersProjectNamesIt()
    {
        var offenders = NamingOffenders(Src);

        Assert.True(offenders.Count == 0, $"A provider is named outside its project: {string.Join(", ", offenders)}");
    }

    [UnitFact]
    public void GivenTheProjects_WhenReferencesAreRead_ThenOnlyWebApiReferencesAProvidersProject()
    {
        Assert.Empty(ReferenceOffenders(Src));
        Assert.Contains(
            References(Path.Combine(Src, "Presentation", WebApiProject, $"{WebApiProject}.csproj")),
            reference => reference.StartsWith(ProviderProjectPrefix, StringComparison.Ordinal));
    }

    [UnitFact]
    public void GivenTheProvidersProjects_WhenReferencesAreRead_ThenEachReferencesOnlySharedAndDomain()
    {
        Assert.Empty(ProviderReferenceOffenders(Src));
    }

    // The rules themselves, over a source tree of two providers, so the day a second provider's project is added it is
    // held to them without editing this class.
    [UnitFact]
    public void GivenASecondProvider_WhenTheTreeBreaksEachRule_ThenEachBreachIsFound()
    {
        // Given a tree holding Paddle and a second provider, "Acme", each named, referenced or referencing wrongly once
        var src = Directory.CreateTempSubdirectory("billing-isolation-").FullName;

        try
        {
            void Write(string relative, string content)
            {
                var path = Path.Combine(src, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
            }

            static string Project(params string[] references) =>
                $"<Project>{string.Concat(references.Select(r => $"<ItemGroup><ProjectReference Include=\"..\\{r}\\{r}.csproj\" /></ItemGroup>"))}</Project>";

            Write("Infrastructure/ArturRios.Heimdall.Billing.Paddle/ArturRios.Heimdall.Billing.Paddle.csproj",
                Project("ArturRios.Heimdall.Shared", "ArturRios.Heimdall.Domain"));
            Write("Infrastructure/ArturRios.Heimdall.Billing.Paddle/PaddleClient.cs", "class PaddleClient {}");
            Write("Infrastructure/ArturRios.Heimdall.Billing.Acme/ArturRios.Heimdall.Billing.Acme.csproj",
                Project("ArturRios.Heimdall.Shared", "ArturRios.Heimdall.Data"));
            Write("Infrastructure/ArturRios.Heimdall.Billing.Acme/AcmeClient.cs", "class AcmeClient { // not Paddle\n}");
            Write("Presentation/ArturRios.Heimdall.WebApi/ArturRios.Heimdall.WebApi.csproj",
                Project("ArturRios.Heimdall.Billing.Paddle", "ArturRios.Heimdall.Billing.Acme"));
            Write("Presentation/ArturRios.Heimdall.WebApi/Registration/BillingRegistrationExtensions.cs",
                "using ArturRios.Heimdall.Billing.Acme;\nservices.AddAcmeBilling(read);\nif (p == AcmeBillingRegistration.ProviderName) {}\n");
            Write("Application/ArturRios.Heimdall.Command/Handlers/CheckoutHandler.cs", "// asks acme\n");
            Write("Application/ArturRios.Heimdall.Command/ArturRios.Heimdall.Command.csproj",
                Project("ArturRios.Heimdall.Billing.Acme"));

            // When
            var providers = Providers(src);
            var naming = NamingOffenders(src);
            var references = ReferenceOffenders(src);
            var providerReferences = ProviderReferenceOffenders(src);

            // Then — the registration's three lines are allowed; the rest are found
            Assert.Equal(["Acme", "Paddle"], providers.Select(provider => provider.Name));
            Assert.Equal(
                [
                    $"Acme: {Path.Combine("Application", "ArturRios.Heimdall.Command", "Handlers", "CheckoutHandler.cs")}:1",
                    $"Paddle: {Path.Combine("Infrastructure", "ArturRios.Heimdall.Billing.Acme", "AcmeClient.cs")}:1"
                ],
                naming);
            Assert.Equal(["ArturRios.Heimdall.Command"], references);
            Assert.Equal(["ArturRios.Heimdall.Billing.Acme -> ArturRios.Heimdall.Data"], providerReferences);
        }
        finally
        {
            Directory.Delete(src, recursive: true);
        }
    }
}

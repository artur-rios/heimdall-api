using System.Xml.Linq;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

// The owner's requirement (2026-12-05): the payment provider is replaceable. Every provider ships as a package of the
// ArturRios.Billing family, ArturRios.Billing.<Provider>, behind the family's IBillingProvider. Only the WebApi
// project, which composes the host, references a provider's package, and only its billing registration names the
// provider: its usings, its Add<Provider>Billing call with its <Provider>RegistrationOptions, and its provider-name and
// registration constants. The provider's name is the package name's suffix, so a second provider is held to the same
// rules the day its package is added.
public class BillingProviderIsolationTests
{
    private const string ProviderPackagePrefix = "ArturRios.Billing.";
    private const string WebApiProject = "ArturRios.Heimdall.WebApi";

    private static string Root => Repository.PathTo(".");

    private static bool InBuildOutput(string path) =>
        path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "TestResults");

    private static IEnumerable<string> Files(string folder, string pattern) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories).Where(path => !InBuildOutput(path))
            : [];

    private static IEnumerable<string> PackageReferences(string project) =>
        XDocument.Load(project).Descendants("PackageReference").Select(reference => (string)reference.Attribute("Include")!);

    /// <summary>Every provider's package the repository pins, with the provider's name.</summary>
    private static List<(string Name, string Package)> Providers(string root) =>
        [.. XDocument.Load(Path.Combine(root, "Directory.Packages.props")).Descendants("PackageVersion")
            .Select(version => (string)version.Attribute("Include")!)
            .Where(package => package.StartsWith(ProviderPackagePrefix, StringComparison.Ordinal)
                              && package.Length > ProviderPackagePrefix.Length)
            .Select(package => (package[ProviderPackagePrefix.Length..], package))
            .Order()];

    /// <summary>Every line of a source file that names a provider, outside the registration's allowed lines.</summary>
    private static List<string> NamingOffenders(string root)
    {
        var src = Path.Combine(root, "src");
        var registration = Path.Combine(
            src, "Presentation", WebApiProject, "Registration", "BillingRegistrationExtensions.cs");
        var offenders = new List<string>();

        foreach (var (name, package) in Providers(root))
        {
            foreach (var file in Files(src, "*.cs"))
            {
                var lines = File.ReadAllLines(file);

                for (var index = 0; index < lines.Length; index++)
                {
                    if (!lines[index].Contains(name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var allowed = file == registration
                                  && ((lines[index].Contains($"using {package};", StringComparison.Ordinal)
                                          || lines[index].Contains($"using {package}.", StringComparison.Ordinal))
                                      || lines[index].Contains($".Add{name}Billing(", StringComparison.Ordinal)
                                      || lines[index].Contains($"{name}BillingRegistration.", StringComparison.Ordinal)
                                      || lines[index].Contains($"{name}BillingProvider.ProviderName", StringComparison.Ordinal)
                                      || lines[index].Contains($"new {name}RegistrationOptions", StringComparison.Ordinal));

                    if (!allowed)
                    {
                        offenders.Add($"{name}: {Path.GetRelativePath(src, file)}:{index + 1}");
                    }
                }
            }
        }

        return offenders;
    }

    /// <summary>Every project other than WebApi that references a provider's package.</summary>
    private static List<string> ReferenceOffenders(string root)
    {
        var providers = Providers(root).Select(provider => provider.Package).ToHashSet();

        return
        [
            .. Files(Path.Combine(root, "src"), "*.csproj")
                .Select(path => (Name: Path.GetFileNameWithoutExtension(path), References: PackageReferences(path).ToList()))
                .Where(project => project.Name != WebApiProject && project.References.Any(providers.Contains))
                .Select(project => project.Name)
                .Order()
        ];
    }

    [UnitFact]
    public void GivenThePackages_WhenRead_ThenMonetaIsTheOnlyProvider()
    {
        Assert.Equal([("Moneta", "ArturRios.Billing.Moneta")], Providers(Root));
    }

    [UnitFact]
    public void GivenTheSources_WhenScanned_ThenOnlyTheRegistrationNamesAProvider()
    {
        var offenders = NamingOffenders(Root);

        Assert.True(offenders.Count == 0, $"A provider is named outside its registration: {string.Join(", ", offenders)}");
    }

    [UnitFact]
    public void GivenTheProjects_WhenReferencesAreRead_ThenOnlyWebApiReferencesAProvidersPackage()
    {
        Assert.Empty(ReferenceOffenders(Root));
        Assert.Contains(
            PackageReferences(Path.Combine(Root, "src", "Presentation", WebApiProject, $"{WebApiProject}.csproj")),
            reference => reference.StartsWith(ProviderPackagePrefix, StringComparison.Ordinal));
    }

    // The owner's request (2026-12-17): no Paddle code is left. The code and what deploys it are scanned; the tests may
    // name Paddle, to prove it is refused.
    [UnitFact]
    public void GivenTheCodeAndItsDeployment_WhenScanned_ThenPaddleIsNamedNowhere()
    {
        var deployment = new[] { "Dockerfile", "docker-compose.yml" }.Select(file => Path.Combine(Root, file));

        var offenders = Files(Path.Combine(Root, "src"), "*")
            .Concat(Files(Path.Combine(Root, "docker"), "*"))
            .Concat(deployment)
            .Where(path => File.ReadAllText(path).Contains("paddle", StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(Root, path))
            .Order()
            .ToList();

        Assert.True(offenders.Count == 0, $"Paddle is still named in: {string.Join(", ", offenders)}");
    }

    // The rules themselves, over a tree of two providers, so the day a second provider's package is added it is held
    // to them without editing this class.
    [UnitFact]
    public void GivenASecondProvider_WhenTheTreeBreaksEachRule_ThenEachBreachIsFound()
    {
        // Given a tree pinning Moneta and a second provider, "Acme", each named or referenced wrongly once
        var root = Directory.CreateTempSubdirectory("billing-isolation-").FullName;

        try
        {
            void Write(string relative, string content)
            {
                var path = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
            }

            static string Project(params string[] packages) =>
                $"<Project><ItemGroup>{string.Concat(packages.Select(p => $"<PackageReference Include=\"{p}\" />"))}</ItemGroup></Project>";

            Write("Directory.Packages.props",
                "<Project><ItemGroup><PackageVersion Include=\"ArturRios.Billing\" Version=\"1.0.0\" />"
                + "<PackageVersion Include=\"ArturRios.Billing.Moneta\" Version=\"1.0.0\" />"
                + "<PackageVersion Include=\"ArturRios.Billing.Acme\" Version=\"1.0.0\" /></ItemGroup></Project>");
            Write("src/Presentation/ArturRios.Heimdall.WebApi/ArturRios.Heimdall.WebApi.csproj",
                Project("ArturRios.Billing.Moneta", "ArturRios.Billing.Acme"));
            Write("src/Presentation/ArturRios.Heimdall.WebApi/Registration/BillingRegistrationExtensions.cs",
                "using ArturRios.Billing.Acme;\nservices.AddAcmeBilling(read);\nif (p == AcmeBillingRegistration.ProviderName) {}\n");
            Write("src/Application/ArturRios.Heimdall.Command/Handlers/CheckoutHandler.cs", "// asks moneta\n");
            Write("src/Application/ArturRios.Heimdall.Command/ArturRios.Heimdall.Command.csproj",
                Project("ArturRios.Billing", "ArturRios.Billing.Acme"));

            // When
            var providers = Providers(root);
            var naming = NamingOffenders(root);
            var references = ReferenceOffenders(root);

            // Then — the registration's three lines and the family's own package are allowed; the rest are found
            Assert.Equal(["Acme", "Moneta"], providers.Select(provider => provider.Name));
            Assert.Equal(
                [$"Moneta: {Path.Combine("Application", "ArturRios.Heimdall.Command", "Handlers", "CheckoutHandler.cs")}:1"],
                naming);
            Assert.Equal(["ArturRios.Heimdall.Command"], references);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

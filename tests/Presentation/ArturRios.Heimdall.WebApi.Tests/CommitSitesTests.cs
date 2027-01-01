using System.Text.RegularExpressions;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     Every transaction the API opens is committed through <see cref="ClassifiedCommits" />, read from the
///     source (#413): a commit made past it would throw the provider's exception for a lost connection, and the
///     request would be answered <c>500</c> where every other one is answered <c>503</c>.
/// </summary>
/// <remarks>
///     Only the data project's persistence classes open a database transaction, which the first test holds: a
///     handler commits through <c>IWriteTransaction</c>, whose one implementation is among them. They are also
///     the classes whose operations the OpenAPI document gives this <c>503</c>
///     (<c>OpenApiResponseContractTests</c>), so a transaction opened elsewhere fails here first.
/// </remarks>
public class CommitSitesTests
{
    private static readonly Regex s_commit = new(@"\.Commit(Async)?\(");
    private static readonly Regex s_begin = new(@"\.BeginTransaction(Async)?\(");

    [UnitFact]
    public void GivenTheSource_WhenRead_ThenOnlyTheDataProjectsPersistenceClassesOpenADatabaseTransaction()
    {
        // Given / When
        var opening = Sources("src")
            .Where(file => s_begin.IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(Repository.Root, file).Replace('\\', '/'))
            .ToList();

        // Then
        Assert.NotEmpty(opening);
        Assert.All(opening, file => Assert.StartsWith("src/Infrastructure/ArturRios.Heimdall.Data/Persistence/", file));
    }

    [UnitFact]
    public void GivenTheDataProject_WhenRead_ThenEveryCommitIsTheClassifiedOne()
    {
        // Given / When: the lines that commit a transaction any other way
        var bare = Sources("src", "Infrastructure", "ArturRios.Heimdall.Data")
            .Where(file => Path.GetFileName(file) != $"{nameof(ClassifiedCommits)}.cs")
            .SelectMany(file => File.ReadLines(file)
                .Select((line, index) => (line, index))
                .Where(x => s_commit.IsMatch(x.line) && !x.line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                .Select(x => $"{Path.GetRelativePath(Repository.Root, file)}:{x.index + 1}: {x.line.Trim()}"))
            .ToList();

        // Then
        Assert.True(bare.Count == 0, "Commit through CommitClassifiedAsync:\n" + string.Join("\n", bare));
    }

    private static IEnumerable<string> Sources(params string[] directory) =>
        Directory.EnumerateFiles(Repository.PathTo(directory), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
}

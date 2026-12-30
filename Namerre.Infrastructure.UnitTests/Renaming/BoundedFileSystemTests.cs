using System.Security.Cryptography;
using System.Text;
using Namerre.Application.Renaming;
using Namerre.Infrastructure.Renaming;
using Xunit;

namespace Namerre.Infrastructure.UnitTests.Renaming;

public sealed class BoundedFileSystemTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "namerre-infra-tests", Guid.NewGuid().ToString("N"));
    private readonly string root;
    private readonly BoundedFileSystem fileSystem;

    public BoundedFileSystemTests()
    {
        root = Path.Combine(workspace, "media");
        Directory.CreateDirectory(Path.Combine(root, "Movies"));
        File.WriteAllText(Path.Combine(root, "Movies", "film.mkv"), "content");
        fileSystem = new BoundedFileSystem("media", workspace);
    }

    public void Dispose()
    {
        if (Directory.Exists(workspace)) Directory.Delete(workspace, true);
    }

    [Fact]
    public void CaseOnlyRenamesGoThroughTheStagingPathOnEitherKindOfFileSystem()
    {
        File.WriteAllText(Path.Combine(root, "Movies", "Photo.JPG"), "picture");
        // Windows (and macOS) volumes usually ignore case; Linux ones do not. CI runs both.
        var caseInsensitive = File.Exists(Path.Combine(root, "Movies", "Photo.jpg"));

        Assert.Equal(caseInsensitive, fileSystem.SamePath("Movies/Photo.JPG", "Movies/Photo.jpg"));
        Assert.Equal(caseInsensitive, fileSystem.Exists("Movies/Photo.jpg"));
        if (caseInsensitive)
        {
            // A direct move would collide with the file itself, so the run stages it first.
            Assert.Equal("TargetExists", Assert.Throws<RenameException>(() =>
                fileSystem.Move("Movies/Photo.JPG", "Movies/Photo.jpg")).Code);
        }

        fileSystem.Move("Movies/Photo.JPG", "Movies/.namerre-stage-0123456789abcdef0123456789abcdef");
        fileSystem.Move("Movies/.namerre-stage-0123456789abcdef0123456789abcdef", "Movies/Photo.jpg");

        Assert.Equal("Movies/Photo.jpg", fileSystem.ActualPath("Movies/Photo.jpg"));
        Assert.Contains("Photo.jpg", Directory.GetFiles(Path.Combine(root, "Movies")).Select(Path.GetFileName));
        Assert.DoesNotContain("Photo.JPG", Directory.GetFiles(Path.Combine(root, "Movies")).Select(Path.GetFileName));
        Assert.Equal("picture", File.ReadAllText(Path.Combine(root, "Movies", "Photo.jpg")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void UnconfiguredRootIsUnavailable(string? configured)
    {
        var exception = Assert.Throws<RenameException>(() => _ = new BoundedFileSystem(configured, workspace).Root);

        Assert.Equal("RootUnavailable", exception.Code);
        Assert.Equal(503, exception.Status);
    }

    [Fact]
    public void MissingRootIsUnavailable()
        => Assert.Equal("RootUnavailable", Assert.Throws<RenameException>(() =>
            _ = new BoundedFileSystem("missing", workspace).Root).Code);

    [Fact]
    public void RootIsResolvedAgainstTheBasePathWithoutTrailingSeparator()
    {
        Assert.Equal(root, fileSystem.Root);
        Assert.Equal(root, new BoundedFileSystem(root + Path.DirectorySeparatorChar, workspace).Root);
    }

    [Fact]
    public void RootThatIsAFileIsUnavailable()
    {
        File.WriteAllText(Path.Combine(workspace, "file-root"), "");

        Assert.Equal("RootUnavailable", Assert.Throws<RenameException>(() =>
            _ = new BoundedFileSystem("file-root", workspace).Root).Code);
    }

    [Fact]
    public void FactsReportSizeAndDatesWithoutLeavingTheRoot()
    {
        var full = Path.Combine(root, "Movies", "film.mkv");
        var modified = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(full, modified);

        var facts = fileSystem.Facts("Movies/film.mkv");

        Assert.Equal(7, facts.Size);
        Assert.Equal(new DateTimeOffset(modified), facts.ModifiedUtc);
        Assert.Equal(TimeSpan.Zero, facts.ModifiedUtc.Offset);
        Assert.True(facts.CreatedUtc is null || facts.CreatedUtc.Value.Offset == TimeSpan.Zero);
        Assert.Equal("SourceMissing", Assert.Throws<RenameException>(() => fileSystem.Facts("Movies/gone.mkv")).Code);
        Assert.Equal("InvalidPath", Assert.Throws<RenameException>(() => fileSystem.Facts("../media/Movies/film.mkv")).Code);
    }

    [Fact]
    public void ResolveMapsRelativePathsUnderTheRoot()
        => Assert.Equal(Path.Combine(root, "Movies", "film.mkv"), fileSystem.Resolve("Movies/film.mkv"));

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("Movies\\film.mkv")]
    [InlineData("C:/Windows")]
    [InlineData("Movies/.namerre-stage-0123456789abcdef0123456789abcdef")]
    [InlineData("")]
    public void ResolveRejectsPathsOutsideOrReserved(string path)
    {
        var exception = Assert.Throws<RenameException>(() => fileSystem.Resolve(path));

        Assert.Equal("InvalidPath", exception.Code);
        Assert.Equal(400, exception.Status);
    }

    [Theory]
    [InlineData("Movies/Kirby: Right Back at Ya S01E01.vob", "cannot contain :")]
    [InlineData("Movies/What?.mkv", "cannot contain ?")]
    [InlineData("../outside.txt", "outside the configured root")]
    [InlineData("Movies/CON.txt", "outside the configured root")]
    public void ResolveNamesTheForbiddenCharacter(string path, string message)
    {
        var exception = Assert.Throws<RenameException>(() => fileSystem.Resolve(path));

        Assert.Equal("InvalidPath", exception.Code);
        Assert.Contains(message, exception.Message);
    }

    [Fact]
    public void InternalStagingNamesRequireAGuidSuffix()
    {
        var staging = ".namerre-stage-" + Guid.NewGuid().ToString("N");

        Assert.Equal(Path.Combine(root, "Movies", staging), fileSystem.Resolve("Movies/" + staging, allowInternal: true));
        Assert.Equal(Path.Combine(root, staging), fileSystem.Resolve(staging, allowInternal: true));
        foreach (var invalid in new[] { "Movies/.namerre-stage-nope", "Movies/film.mkv", "../" + staging })
            Assert.Equal("InvalidPath", Assert.Throws<RenameException>(() =>
                fileSystem.Resolve(invalid, allowInternal: true)).Code);
    }

    [Fact]
    public void ResolveRejectsPathsBelowAFile()
        => Assert.Equal("InvalidParent", Assert.Throws<RenameException>(() =>
            fileSystem.Resolve("Movies/film.mkv/child.txt")).Code);

    [Fact]
    public void ExistsDetectsFilesDirectoriesAndStagingEntries()
    {
        var staging = ".namerre-stage-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(root, staging), "");

        Assert.True(fileSystem.Exists("Movies/film.mkv"));
        Assert.True(fileSystem.Exists("Movies"));
        Assert.True(fileSystem.Exists(staging));
        Assert.False(fileSystem.Exists("Movies/other.mkv"));
        Assert.Equal("InvalidPath", Assert.Throws<RenameException>(() => fileSystem.Exists("../media")).Code);
    }

    [Fact]
    public void ValidateAcceptsMissingButWellFormedPaths()
    {
        fileSystem.Validate("New/Folder/file.txt");

        Assert.Throws<RenameException>(() => fileSystem.Validate("New/../file.txt"));
    }

    [Fact]
    public void SamePathShortCircuitsIdenticalPaths()
        => Assert.True(fileSystem.SamePath("Movies/film.mkv", "Movies/film.mkv"));

    [Fact]
    public async Task HashReturnsSha256AndSize()
    {
        var (hash, size) = await fileSystem.Hash("Movies/film.mkv", default);

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("content"))), hash);
        Assert.Equal(7, size);
    }

    [Theory]
    [InlineData("Movies/missing.mkv")]
    [InlineData("Movies")]
    public async Task HashRequiresAnExistingFile(string path)
        => Assert.Equal("SourceMissing", (await Assert.ThrowsAsync<RenameException>(() =>
            fileSystem.Hash(path, default))).Code);

    [Fact]
    public async Task HashHonoursCancellation()
        => await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fileSystem.Hash("Movies/film.mkv", new CancellationToken(true)));

    [Fact]
    public void MissingDirectoriesAreListedOutermostFirst()
    {
        Assert.Equal(["Movies/2024", "Movies/2024/Alien"], fileSystem.MissingDirectories("Movies/2024/Alien/alien.mkv"));
        Assert.Empty(fileSystem.MissingDirectories("Movies/renamed.mkv"));
        Assert.Equal(["New"], fileSystem.MissingDirectories("New/file.mkv"));
    }

    [Fact]
    public void DeleteEmptyDirectoryKeepsNonEmptyAndMissingDirectories()
    {
        Directory.CreateDirectory(Path.Combine(root, "Empty"));

        Assert.True(fileSystem.IsEmptyDirectory("Empty"));
        Assert.False(fileSystem.IsEmptyDirectory("Movies"));
        Assert.False(fileSystem.IsEmptyDirectory("Movies/film.mkv"));
        Assert.False(fileSystem.IsEmptyDirectory("Missing"));
        Assert.True(fileSystem.DeleteEmptyDirectory("Empty"));
        Assert.False(fileSystem.DeleteEmptyDirectory("Movies"));
        Assert.False(fileSystem.DeleteEmptyDirectory("Missing"));

        Assert.False(Directory.Exists(Path.Combine(root, "Empty")));
        Assert.True(File.Exists(Path.Combine(root, "Movies", "film.mkv")));
    }

    [Fact]
    public void CreateDirectoryRequiresAnExistingParentAndAnUnusedName()
    {
        Assert.Equal("ParentMissing", Assert.Throws<RenameException>(() =>
            fileSystem.CreateDirectory("Missing/Child")).Code);
        Assert.Equal("DirectoryChanged", Assert.Throws<RenameException>(() =>
            fileSystem.CreateDirectory("Movies")).Code);
        Assert.Equal("DirectoryChanged", Assert.Throws<RenameException>(() =>
            fileSystem.CreateDirectory("Movies/film.mkv")).Code);
    }

    [Fact]
    public void ActualPathRequiresEveryComponentToExist()
        => Assert.Equal("SourceMissing", Assert.Throws<RenameException>(() =>
            fileSystem.ActualPath("Movies/missing.mkv")).Code);

    [Fact]
    public void ActualPathReturnsStoredNames()
        => Assert.Equal("Movies/film.mkv", fileSystem.ActualPath("Movies/film.mkv"));

    [Fact]
    public void CheckAncestorsAcceptsMissingLeavesAndRejectsFileParents()
    {
        BoundedFileSystem.CheckAncestors(Path.Combine(root, "Movies", "not-yet.mkv"));
        BoundedFileSystem.CheckAncestors(Path.Combine(root, "Movies", "film.mkv"));

        Assert.Equal("InvalidParent", Assert.Throws<RenameException>(() =>
            BoundedFileSystem.CheckAncestors(Path.Combine(root, "Movies", "film.mkv", "x"))).Code);
    }
}

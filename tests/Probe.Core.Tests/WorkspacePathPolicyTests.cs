using System.Text.Json;
using Probe.Core.Json;
using Probe.Core.Safety;
using Xunit;

namespace Probe.Core.Tests;

public sealed class WorkspacePathPolicyTests
{
    private sealed class FakeFileSystemProbe : IFileSystemProbe
    {
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> NonEmptyDirectories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ReparsePoints { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> ProtectedRoots { get; } =
        [
            @"C:\Users\alice",
            @"C:\Users\alice\AppData\Local",
            @"C:\Users\alice\AppData\Local\Temp"
        ];

        public bool DirectoryExists(string path) => Directories.Contains(Trim(path));
        public bool FileExists(string path) => Files.ContainsKey(Trim(path));
        public bool IsDirectoryEmpty(string path) => !NonEmptyDirectories.Contains(Trim(path));
        public bool IsReparsePointOrLink(string path) => ReparsePoints.Contains(Trim(path));
        public string? ReadAllText(string path) => Files.TryGetValue(Trim(path), out var text) ? text : null;
        public IEnumerable<string> GetProtectedRoots() => ProtectedRoots;

        private static string Trim(string p) => Path.GetFullPath(p).TrimEnd('\\', '/');
    }

    [Theory]
    [InlineData("valid-session_1.0", true)]
    [InlineData("s1", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("../escape", false)]
    [InlineData("a/b", false)]
    [InlineData(@"a\b", false)]
    [InlineData("a..b", false)]
    [InlineData("C:evil", false)]
    [InlineData("trailing.", false)]
    [InlineData(".hidden", false)]
    public void ValidateSessionIdentifier_EnforcesSingleSafeIdentifier(string id, bool expectedAllowed)
    {
        var policy = new WorkspacePathPolicy(new FakeFileSystemProbe(), caseInsensitivePaths: true);
        var res = policy.ValidateSessionIdentifier(id);
        Assert.Equal(expectedAllowed, res.IsAllowed);
    }

    [Fact]
    public void ValidateForWorkspaceCreation_RejectsRootsHomeAncestorsSourceAndNestedDestinations()
    {
        var fs = new FakeFileSystemProbe();
        var policy = new WorkspacePathPolicy(fs, caseInsensitivePaths: true);
        var sourceRoot = @"C:\work\myrepo\src";

        // Filesystem root
        Assert.False(policy.ValidateForWorkspaceCreation(@"C:\", sourceRoot).IsAllowed);
        // Home directory & ancestor of home
        Assert.False(policy.ValidateForWorkspaceCreation(@"C:\Users\alice", sourceRoot).IsAllowed);
        Assert.False(policy.ValidateForWorkspaceCreation(@"C:\Users", sourceRoot).IsAllowed);
        Assert.False(policy.ValidateForWorkspaceCreation(@"C:\Users\alice\AppData\Local\Temp", sourceRoot).IsAllowed);
        // Source itself, ancestor of source, and nested inside source
        Assert.False(policy.ValidateForWorkspaceCreation(@"C:\work\myrepo\src", sourceRoot).IsAllowed);
        Assert.False(policy.ValidateForWorkspaceCreation(@"C:\work\myrepo", sourceRoot).IsAllowed);
        Assert.False(policy.ValidateForWorkspaceCreation(@"C:\work\myrepo\src\nested-ws", sourceRoot).IsAllowed);

        // Sibling sharing a textual prefix ("src" vs "src-workspace") MUST be allowed!
        Assert.True(policy.ValidateForWorkspaceCreation(@"C:\work\myrepo\src-workspace", sourceRoot).IsAllowed);
    }

    [Fact]
    public void ValidateForWorkspaceCreation_AndDeletion_RejectsAmbiguousSymlinkOrJunctionAncestors()
    {
        var fs = new FakeFileSystemProbe();
        fs.Directories.Add(@"C:\work\linkdir");
        fs.Directories.Add(@"C:\work\linkdir\child-ws");
        fs.ReparsePoints.Add(@"C:\work\linkdir");

        var policy = new WorkspacePathPolicy(fs, caseInsensitivePaths: true);
        var createRes = policy.ValidateForWorkspaceCreation(@"C:\work\linkdir\child-ws", @"C:\other\src");
        Assert.False(createRes.IsAllowed);
        Assert.Equal("AmbiguousLinkPath", createRes.ReasonCode);

        var delRes = policy.ValidateForWorkspaceDeletion(@"C:\work\linkdir\child-ws");
        Assert.False(delRes.IsAllowed);
        Assert.Equal("AmbiguousLinkPath", delRes.ReasonCode);
    }

    [Fact]
    public void VerifyWorkspaceOwnership_CopiedMarkerFromAnotherPathCannotAuthorizeTarget()
    {
        var fs = new FakeFileSystemProbe();
        var target = @"C:\work\unrelated-folder";
        fs.Directories.Add(target);
        fs.NonEmptyDirectories.Add(target);

        var copiedMarker = new WorkspaceOwnershipMarker
        {
            Kind = WorkspaceOwnershipMarker.WorkspaceKind,
            Id = "id-1",
            Session = "s1",
            CanonicalPath = @"C:\work\real-probe-ws"
        };
        fs.Files[Path.Combine(target, WorkspaceOwnershipMarker.WorkspaceFileName)] =
            JsonSerializer.Serialize(copiedMarker, ProbeJson.Pretty);
        fs.Files[Path.Combine(target, "workspace-state.json")] =
            """{"workspacePath":"C:\\work\\real-probe-ws"}""";

        var policy = new WorkspacePathPolicy(fs, caseInsensitivePaths: true);
        var res = policy.ValidateForWorkspaceDeletion(target);
        Assert.False(res.IsAllowed);
        Assert.Equal("OwnershipPathMismatch", res.ReasonCode);

        var createRes = policy.ValidateForWorkspaceCreation(target, @"C:\other\src");
        Assert.False(createRes.IsAllowed);
        Assert.Equal("UnownedNonEmptyDestination", createRes.ReasonCode);
    }

    [Fact]
    public void IsSameOrDescendant_HandlesPrefixSharingSiblingsCorrectly()
    {
        var policy = new WorkspacePathPolicy(new FakeFileSystemProbe(), caseInsensitivePaths: true);
        Assert.True(policy.IsSameOrDescendant(@"C:\tmp\app", @"C:\tmp\app"));
        Assert.True(policy.IsSameOrDescendant(@"C:\tmp\app\sub", @"C:\tmp\app"));
        Assert.False(policy.IsSameOrDescendant(@"C:\tmp\app-ws", @"C:\tmp\app"));
        Assert.False(policy.IsSameOrDescendant(@"C:\tmp\app2\sub", @"C:\tmp\app"));
    }
}

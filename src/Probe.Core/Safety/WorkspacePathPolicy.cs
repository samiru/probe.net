using System.Text.Json;
using System.Text.RegularExpressions;
using Probe.Core.Json;

namespace Probe.Core.Safety;

public sealed class WorkspaceSafetyException : InvalidOperationException
{
    public WorkspaceSafetyException(string reasonCode, string message) : base(message)
    {
        ReasonCode = reasonCode;
    }

    public string ReasonCode { get; }
}

public sealed class WorkspaceOwnershipMarker
{
    public const string WorkspaceFileName = ".probe-workspace.json";
    public const string SessionFileName = ".probe-session.json";
    public const string WorkspaceKind = "probe-net-workspace";
    public const string SessionKind = "probe-net-session";

    public string Kind { get; set; } = WorkspaceKind;
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = string.Empty;
    public string Session { get; set; } = string.Empty;
    public string CanonicalPath { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? OriginalSolutionPath { get; set; }
}

public sealed record PathValidationResult(bool IsAllowed, string? ReasonCode, string? Reason)
{
    public static PathValidationResult Allow() => new(true, null, null);
    public static PathValidationResult Deny(string code, string reason) => new(false, code, reason);
}

public interface IFileSystemProbe
{
    bool DirectoryExists(string path);
    bool FileExists(string path);
    bool IsDirectoryEmpty(string path);
    bool IsReparsePointOrLink(string path);
    string? ReadAllText(string path);
    IEnumerable<string> GetProtectedRoots();
}

public sealed class SystemFileSystemProbe : IFileSystemProbe
{
    public static SystemFileSystemProbe Instance { get; } = new();

    public bool DirectoryExists(string path) => Directory.Exists(path);
    public bool FileExists(string path) => File.Exists(path);

    public bool IsDirectoryEmpty(string path)
    {
        if (!Directory.Exists(path)) return true;
        return !Directory.EnumerateFileSystemEntries(path).Any();
    }

    public bool IsReparsePointOrLink(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var info = new DirectoryInfo(path);
                if (info.LinkTarget is not null) return true;
                return (info.Attributes & FileAttributes.ReparsePoint) != 0;
            }
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is not null) return true;
                return (info.Attributes & FileAttributes.ReparsePoint) != 0;
            }
            return false;
        }
        catch
        {
            // If attributes cannot be verified reliably, treat as unsafe/ambiguous.
            return true;
        }
    }

    public string? ReadAllText(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }

    public IEnumerable<string> GetProtectedRoots()
    {
        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Personal),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Path.GetTempPath()
        };

        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
            {
                yield return c;
            }
        }
    }
}

/// <summary>
/// Shared path safety and ownership policy enforced across workspace creation, rebuild,
/// explicit cleanup, bulk cleanup, and session cleanup.
/// </summary>
public sealed partial class WorkspacePathPolicy
{
    private readonly IFileSystemProbe _fs;
    private readonly StringComparison _pathComparison;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex SafeIdentifierRegex();

    public WorkspacePathPolicy(IFileSystemProbe? fs = null, bool? caseInsensitivePaths = null)
    {
        _fs = fs ?? SystemFileSystemProbe.Instance;
        var ignoreCase = caseInsensitivePaths ?? OperatingSystem.IsWindows();
        _pathComparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }

    public static WorkspacePathPolicy Default { get; } = new();

    public PathValidationResult ValidateSessionIdentifier(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return PathValidationResult.Deny("InvalidSessionId", "Session identifier cannot be empty.");
        }

        if (sessionId is "." or ".." ||
            sessionId.Contains("..", StringComparison.Ordinal) ||
            sessionId.Contains('/') ||
            sessionId.Contains('\\') ||
            sessionId.Contains(':') ||
            sessionId.EndsWith('.') ||
            !SafeIdentifierRegex().IsMatch(sessionId))
        {
            return PathValidationResult.Deny(
                "InvalidSessionId",
                $"Session identifier '{sessionId}' must be a single safe identifier matching ^[A-Za-z0-9][A-Za-z0-9._-]{{0,127}}$ with no path separators or '..'.");
        }

        return PathValidationResult.Allow();
    }

    public PathValidationResult ValidateForWorkspaceCreation(
        string candidatePath,
        string sourceCopyRoot,
        IEnumerable<string>? additionalProtectedRoots = null)
    {
        var baseCheck = ValidateBasePathSafety(candidatePath, additionalProtectedRoots);
        if (!baseCheck.IsAllowed)
        {
            return baseCheck;
        }

        var normalizedCandidate = NormalizePath(candidatePath);
        var normalizedSource = NormalizePath(sourceCopyRoot);

        // Reject destination equal to source, inside source, or an ancestor of source!
        if (IsSameOrDescendant(normalizedCandidate, normalizedSource))
        {
            return PathValidationResult.Deny(
                "DestinationInsideSource",
                $"Refusing workspace '{normalizedCandidate}': destination equals or is inside source copy tree '{normalizedSource}'.");
        }

        if (IsSameOrDescendant(normalizedSource, normalizedCandidate))
        {
            return PathValidationResult.Deny(
                "DestinationIsSourceAncestor",
                $"Refusing workspace '{normalizedCandidate}': destination is an ancestor of source copy tree '{normalizedSource}'.");
        }

        // Reject if any existing ancestor or target itself is a symlink/junction
        var linkCheck = ValidateNoAmbiguousLinks(normalizedCandidate);
        if (!linkCheck.IsAllowed)
        {
            return linkCheck;
        }

        // If destination already exists and is non-empty, it MUST be a verified Probe.NET-owned workspace!
        if (_fs.DirectoryExists(normalizedCandidate) && !_fs.IsDirectoryEmpty(normalizedCandidate))
        {
            var ownership = VerifyWorkspaceOwnership(normalizedCandidate);
            if (!ownership.IsAllowed)
            {
                return PathValidationResult.Deny(
                    "UnownedNonEmptyDestination",
                    $"Refusing to overwrite non-empty directory '{normalizedCandidate}': {ownership.Reason}");
            }
        }

        return PathValidationResult.Allow();
    }

    public PathValidationResult ValidateForWorkspaceDeletion(
        string candidatePath,
        IEnumerable<string>? additionalProtectedRoots = null)
    {
        var baseCheck = ValidateBasePathSafety(candidatePath, additionalProtectedRoots);
        if (!baseCheck.IsAllowed)
        {
            return baseCheck;
        }

        var normalized = NormalizePath(candidatePath);
        var linkCheck = ValidateNoAmbiguousLinks(normalized);
        if (!linkCheck.IsAllowed)
        {
            return linkCheck;
        }

        if (!_fs.DirectoryExists(normalized))
        {
            return PathValidationResult.Deny("DirectoryNotFound", $"Workspace directory '{normalized}' does not exist.");
        }

        return VerifyWorkspaceOwnership(normalized);
    }

    public PathValidationResult ValidateForSessionDeletion(
        string candidatePath,
        IEnumerable<string>? additionalProtectedRoots = null)
    {
        var baseCheck = ValidateBasePathSafety(candidatePath, additionalProtectedRoots);
        if (!baseCheck.IsAllowed)
        {
            return baseCheck;
        }

        var normalized = NormalizePath(candidatePath);
        var linkCheck = ValidateNoAmbiguousLinks(normalized);
        if (!linkCheck.IsAllowed)
        {
            return linkCheck;
        }

        if (!_fs.DirectoryExists(normalized))
        {
            return PathValidationResult.Deny("DirectoryNotFound", $"Session directory '{normalized}' does not exist.");
        }

        return VerifySessionOwnership(normalized);
    }

    public PathValidationResult VerifyWorkspaceOwnership(string directoryPath)
    {
        var normalized = NormalizePath(directoryPath);
        var markerPath = Path.Combine(normalized, WorkspaceOwnershipMarker.WorkspaceFileName);
        var statePath = Path.Combine(normalized, "workspace-state.json");

        var markerText = _fs.ReadAllText(markerPath);
        if (string.IsNullOrWhiteSpace(markerText))
        {
            return PathValidationResult.Deny(
                "NotProbeWorkspace",
                $"Directory '{normalized}' does not contain a Probe.NET ownership marker ({WorkspaceOwnershipMarker.WorkspaceFileName}).");
        }

        WorkspaceOwnershipMarker? marker;
        try
        {
            marker = JsonSerializer.Deserialize<WorkspaceOwnershipMarker>(markerText, ProbeJson.Pretty);
        }
        catch
        {
            return PathValidationResult.Deny("CorruptOwnershipMarker", $"Ownership marker in '{normalized}' is unreadable.");
        }

        if (marker is null ||
            !string.Equals(marker.Kind, WorkspaceOwnershipMarker.WorkspaceKind, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(marker.Id) ||
            string.IsNullOrWhiteSpace(marker.CanonicalPath))
        {
            return PathValidationResult.Deny("InvalidOwnershipMarker", $"Ownership marker in '{normalized}' has invalid metadata.");
        }

        // A marker file copied into an arbitrary directory cannot authorize deleting/overwriting it!
        var markerCanonical = NormalizePath(marker.CanonicalPath);
        if (!PathsEqual(markerCanonical, normalized))
        {
            return PathValidationResult.Deny(
                "OwnershipPathMismatch",
                $"Ownership marker canonical path ('{markerCanonical}') does not match target path ('{normalized}').");
        }

        // Cross-check workspace-state.json when present (and require it to exist & agree on path)
        var stateText = _fs.ReadAllText(statePath);
        if (string.IsNullOrWhiteSpace(stateText))
        {
            return PathValidationResult.Deny(
                "MissingWorkspaceState",
                $"Directory '{normalized}' is missing required workspace-state.json.");
        }

        try
        {
            using var doc = JsonDocument.Parse(stateText);
            if (!doc.RootElement.TryGetProperty("workspacePath", out var wpProp) ||
                wpProp.ValueKind != JsonValueKind.String ||
                !PathsEqual(NormalizePath(wpProp.GetString()!), normalized))
            {
                return PathValidationResult.Deny(
                    "WorkspaceStatePathMismatch",
                    $"workspace-state.json in '{normalized}' does not match target path.");
            }
        }
        catch
        {
            return PathValidationResult.Deny("CorruptWorkspaceState", $"workspace-state.json in '{normalized}' is unreadable.");
        }

        return PathValidationResult.Allow();
    }

    public PathValidationResult VerifySessionOwnership(string directoryPath)
    {
        var normalized = NormalizePath(directoryPath);
        var markerPath = Path.Combine(normalized, WorkspaceOwnershipMarker.SessionFileName);
        var sessionMetaPath = Path.Combine(normalized, "session.json");

        var markerText = _fs.ReadAllText(markerPath);
        if (string.IsNullOrWhiteSpace(markerText))
        {
            return PathValidationResult.Deny(
                "NotProbeSession",
                $"Directory '{normalized}' does not contain a Probe.NET session ownership marker ({WorkspaceOwnershipMarker.SessionFileName}).");
        }

        WorkspaceOwnershipMarker? marker;
        try
        {
            marker = JsonSerializer.Deserialize<WorkspaceOwnershipMarker>(markerText, ProbeJson.Pretty);
        }
        catch
        {
            return PathValidationResult.Deny("CorruptOwnershipMarker", $"Session ownership marker in '{normalized}' is unreadable.");
        }

        if (marker is null ||
            !string.Equals(marker.Kind, WorkspaceOwnershipMarker.SessionKind, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(marker.Id) ||
            string.IsNullOrWhiteSpace(marker.CanonicalPath) ||
            !PathsEqual(NormalizePath(marker.CanonicalPath), normalized))
        {
            return PathValidationResult.Deny(
                "OwnershipPathMismatch",
                $"Session ownership marker in '{normalized}' does not match target path.");
        }

        if (!_fs.FileExists(sessionMetaPath))
        {
            return PathValidationResult.Deny("MissingSessionMetadata", $"Directory '{normalized}' is missing session.json.");
        }

        return PathValidationResult.Allow();
    }

    public PathValidationResult ValidateBasePathSafety(
        string candidatePath,
        IEnumerable<string>? additionalProtectedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return PathValidationResult.Deny("EmptyPath", "Workspace path cannot be empty.");
        }

        string normalized;
        try
        {
            normalized = NormalizePath(candidatePath);
        }
        catch (Exception ex)
        {
            return PathValidationResult.Deny("InvalidPath", $"Invalid path '{candidatePath}': {ex.Message}");
        }

        if (IsFilesystemRoot(normalized))
        {
            return PathValidationResult.Deny("FilesystemRoot", $"Refusing filesystem root '{normalized}'.");
        }

        foreach (var protectedRoot in _fs.GetProtectedRoots())
        {
            if (string.IsNullOrWhiteSpace(protectedRoot)) continue;
            var normRoot = NormalizePath(protectedRoot);
            // Reject exact match OR any ancestor of a protected root (e.g. C:\Users is an ancestor of C:\Users\samiru)
            if (PathsEqual(normalized, normRoot) || IsSameOrDescendant(normRoot, normalized))
            {
                return PathValidationResult.Deny(
                    "ProtectedSystemOrHomePath",
                    $"Refusing protected path '{normalized}' (matches or contains protected directory '{normRoot}').");
            }
        }

        if (additionalProtectedRoots is not null)
        {
            foreach (var extra in additionalProtectedRoots)
            {
                if (string.IsNullOrWhiteSpace(extra)) continue;
                var normExtra = NormalizePath(extra);
                if (PathsEqual(normalized, normExtra) || IsSameOrDescendant(normExtra, normalized))
                {
                    return PathValidationResult.Deny(
                        "ProtectedManagedRoot",
                        $"Refusing protected managed root or ancestor '{normalized}'.");
                }
            }
        }

        return PathValidationResult.Allow();
    }

    public PathValidationResult ValidateNoAmbiguousLinks(string normalizedPath)
    {
        var current = normalizedPath;
        while (!string.IsNullOrEmpty(current) && !IsFilesystemRoot(current))
        {
            if ((_fs.DirectoryExists(current) || _fs.FileExists(current)) && _fs.IsReparsePointOrLink(current))
            {
                return PathValidationResult.Deny(
                    "AmbiguousLinkPath",
                    $"Refusing path '{normalizedPath}': component '{current}' is a symlink, junction, or reparse point.");
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || PathsEqual(parent, current))
            {
                break;
            }
            current = parent;
        }

        return PathValidationResult.Allow();
    }

    public string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, _pathComparison))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public bool PathsEqual(string a, string b) =>
        string.Equals(NormalizePath(a), NormalizePath(b), _pathComparison);

    public bool IsSameOrDescendant(string candidatePath, string ancestorPath)
    {
        var normCand = NormalizePath(candidatePath);
        var normAnc = NormalizePath(ancestorPath);

        var candRoot = Path.GetPathRoot(normCand) ?? string.Empty;
        var ancRoot = Path.GetPathRoot(normAnc) ?? string.Empty;
        if (!string.Equals(candRoot, ancRoot, _pathComparison))
        {
            return false;
        }

        var candSegs = SplitRelativeSegments(normCand, candRoot);
        var ancSegs = SplitRelativeSegments(normAnc, ancRoot);

        if (candSegs.Length < ancSegs.Length)
        {
            return false;
        }

        for (var i = 0; i < ancSegs.Length; i++)
        {
            if (!string.Equals(candSegs[i], ancSegs[i], _pathComparison))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsFilesystemRoot(string normalizedPath)
    {
        var root = Path.GetPathRoot(normalizedPath);
        return !string.IsNullOrEmpty(root) &&
               string.Equals(
                   normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                   root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string[] SplitRelativeSegments(string normalizedPath, string root)
    {
        var rest = normalizedPath.Length > root.Length
            ? normalizedPath[root.Length..]
            : string.Empty;

        return rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }
}

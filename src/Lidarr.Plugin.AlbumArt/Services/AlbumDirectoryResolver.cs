using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NzbDrone.Core.Plugins.AlbumArt.Services;

public sealed record AlbumDirectoryResolution(
    IReadOnlyList<string> Directories,
    string? RejectionReason = null)
{
    public bool HasSafeTarget => Directories.Count > 0;
}

public sealed record SplitDirectoryResolution(
    IReadOnlyList<string> Directories,
    IReadOnlyList<string> Rejections);

public static partial class AlbumDirectoryResolver
{
    /// <summary>
    /// Validates each track folder on its own for albums stored in several
    /// unrelated folders. Returns null when the album is not split, including
    /// ordinary multi-disc albums that share one album folder.
    /// </summary>
    public static SplitDirectoryResolution? ResolveSplit(
        IEnumerable<string> trackPaths,
        AlbumDirectoryResolution resolution,
        string? artistPath,
        string? rootFolderPath,
        IReadOnlyList<string>? artistNames,
        Func<string, bool> isExclusive)
    {
        ArgumentNullException.ThrowIfNull(trackPaths);
        ArgumentNullException.ThrowIfNull(resolution);
        ArgumentNullException.ThrowIfNull(isExclusive);

        // Compare exact names: folders that differ only in punctuation are
        // separate on disk and each needs its own cover.
        var trackDirectories = GetTrackDirectories(trackPaths)
            .Distinct(PathComparer)
            .ToList();
        if (trackDirectories.Count < 2)
        {
            return null;
        }

        // A common parent is a real album folder unless it is an artist folder.
        // Self-titled albums share the artist's name, so disc folders keep it.
        var normalizedArtistPath = NormalizeDirectory(artistPath);
        if (resolution.Directories.Any(directory =>
                trackDirectories.All(track => IsExactlySameOrInside(track, directory))) &&
            (trackDirectories.All(IsNumberedDiscDirectory) ||
             !resolution.Directories.Any(directory =>
                 IsArtistFolder(directory, normalizedArtistPath, artistNames))))
        {
            return null;
        }

        var normalizedRootPath = NormalizeDirectory(rootFolderPath);
        var directories = new List<string>();
        var rejections = new List<string>();
        foreach (var directory in trackDirectories)
        {
            var exclusive = isExclusive(directory);
            var rejection = GetRejectionCause(
                directory,
                [directory],
                normalizedArtistPath,
                normalizedRootPath,
                exclusive,
                artistNames) ?? (exclusive ? null : "shared by multiple albums");
            if (rejection is null)
            {
                directories.Add(directory);
            }
            else
            {
                rejections.Add($"'{directory}' rejected: {rejection}");
            }
        }

        return new SplitDirectoryResolution(directories, rejections);
    }

    public static AlbumDirectoryResolution Resolve(
        IEnumerable<string> trackPaths,
        string? artistPath = null,
        string? rootFolderPath = null,
        bool? artistDirectoryExclusive = null,
        IReadOnlyList<string>? artistNames = null)
    {
        ArgumentNullException.ThrowIfNull(trackPaths);

        var normalizedArtistPath = NormalizeDirectory(artistPath);
        var normalizedRootPath = NormalizeDirectory(rootFolderPath);
        var trackDirectories = GetTrackDirectories(trackPaths)
            .DistinctBy(GetComparisonKey, PathComparer)
            .ToList();

        if (trackDirectories.Count == 0)
        {
            return new AlbumDirectoryResolution([], "no track directories");
        }

        // Report the actual on-disk track folder before considering an
        // ancestor such as the library root.
        var candidates = new List<string>(trackDirectories);

        // A single imported disc commonly stores tracks in CD1/Disc 1 while
        // album artwork belongs in the parent album directory.
        if (trackDirectories.Count == 1 && LooksLikeDiscDirectory(trackDirectories[0]))
        {
            var parent = Directory.GetParent(trackDirectories[0])?.FullName;
            if (parent is not null)
            {
                candidates.Add(parent);
            }
        }

        var commonDirectory = FindCommonDirectory(trackDirectories);
        if (commonDirectory is not null)
        {
            candidates.Add(commonDirectory);
        }

        var safeCandidates = new List<string>();
        var rejections = new List<(string Candidate, string Cause)>();
        foreach (var candidate in candidates
                     .Select(NormalizeDirectory)
                     .OfType<string>()
                     .DistinctBy(GetComparisonKey, PathComparer))
        {
            var rejection = GetRejectionCause(
                candidate,
                trackDirectories,
                normalizedArtistPath,
                normalizedRootPath,
                artistDirectoryExclusive,
                artistNames);
            if (rejection is null)
            {
                safeCandidates.Add(candidate);
            }
            else
            {
                rejections.Add((candidate, rejection));
            }
        }

        if (safeCandidates.Count > 0)
        {
            return new AlbumDirectoryResolution(safeCandidates);
        }

        var primaryRejection = rejections.FirstOrDefault(value =>
                                   value.Cause != "filesystem root") is { Candidate: not null } preferred
            ? preferred
            : rejections.FirstOrDefault();
        var trackDirectory = trackDirectories[0];
        return new AlbumDirectoryResolution(
            [],
            $"track directory='{trackDirectory}' candidate='{primaryRejection.Candidate ?? "(none)"}' rejected: {primaryRejection.Cause ?? "no candidates"}; " +
            $"artist='{normalizedArtistPath ?? "(unknown)"}' root='{normalizedRootPath ?? "(unknown)"}'");
    }

    internal static bool AreEquivalent(string? left, string? right)
    {
        var normalizedLeft = NormalizeDirectory(left);
        var normalizedRight = NormalizeDirectory(right);
        return normalizedLeft is not null &&
               normalizedRight is not null &&
               PathComparer.Equals(
                   GetComparisonKey(normalizedLeft),
                   GetComparisonKey(normalizedRight));
    }

    internal static bool AreEquivalentArtistFolders(string? left, string? right)
    {
        var leftName = GetFolderNameKey(left);
        var rightName = GetFolderNameKey(right);
        return leftName is not null &&
               rightName is not null &&
               string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool AreEquivalentArtistNames(string? left, string? right)
    {
        return !string.IsNullOrWhiteSpace(left) &&
               !string.IsNullOrWhiteSpace(right) &&
               string.Equals(
                   FoldFolderName(left),
                   FoldFolderName(right),
                   StringComparison.OrdinalIgnoreCase);
    }

    internal static string? GetIdentityKey(string? path)
    {
        var normalized = NormalizeDirectory(path);
        return normalized is null ? null : GetComparisonKey(normalized);
    }

    private static IEnumerable<string> GetTrackDirectories(IEnumerable<string> trackPaths)
    {
        return trackPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => NormalizeDirectory(Path.GetDirectoryName(path)))
            .OfType<string>();
    }

    private static bool IsArtistFolder(
        string directory,
        string? artistPath,
        IReadOnlyList<string>? artistNames)
    {
        var folderName = Path.GetFileName(directory);
        return IsSamePath(directory, artistPath) ||
               AreEquivalentArtistFolders(directory, artistPath) ||
               (artistNames ?? []).Any(name => AreEquivalentArtistNames(folderName, name));
    }

    private static bool IsExactlySameOrInside(string directory, string parent)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(directory, parent, comparison) ||
               directory.StartsWith(
                   Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar,
                   comparison);
    }

    private static bool IsNumberedDiscDirectory(string directory)
    {
        return NumberedDiscRegex().IsMatch(Path.GetFileName(directory));
    }

    private static string? GetRejectionCause(
        string candidate,
        IReadOnlyList<string> trackDirectories,
        string? artistPath,
        string? rootFolderPath,
        bool? artistDirectoryExclusive,
        IReadOnlyList<string>? artistNames)
    {
        if (IsFileSystemRoot(candidate))
        {
            return "filesystem root";
        }

        if (IsSamePath(candidate, rootFolderPath))
        {
            return "library root";
        }

        if (IsSamePath(candidate, artistPath) && artistDirectoryExclusive != true)
        {
            return artistDirectoryExclusive == false
                ? "shared by multiple albums"
                : "same as artist";
        }

        if (artistPath is not null &&
            !IsSameOrDescendant(candidate, artistPath) &&
            !IsEquivalentArtistFolder(candidate, artistPath, rootFolderPath) &&
            !IsExclusiveCollaborationFolder(
                candidate,
                artistPath,
                rootFolderPath,
                artistDirectoryExclusive,
                artistNames))
        {
            return "outside artist path";
        }

        if (rootFolderPath is not null && !IsSameOrDescendant(candidate, rootFolderPath))
        {
            return "outside library root";
        }

        return trackDirectories.All(directory => IsSameOrDescendant(directory, candidate))
            ? null
            : "does not contain all track directories";
    }

    internal static bool IsSameOrDescendant(string path, string candidate)
    {
        var pathParts = GetComparisonParts(path);
        var candidateParts = GetComparisonParts(candidate);
        if (pathParts is null ||
            candidateParts is null ||
            !PathComparer.Equals(pathParts.Value.Root, candidateParts.Value.Root) ||
            candidateParts.Value.Segments.Count > pathParts.Value.Segments.Count)
        {
            return false;
        }

        return candidateParts.Value.Segments
            .Select((segment, index) => AreEquivalentSegments(
                segment,
                pathParts.Value.Segments[index]))
            .All(matches => matches);
    }

    private static bool IsEquivalentArtistFolder(
        string candidate,
        string artistPath,
        string? rootFolderPath)
    {
        var candidateParts = GetComparisonParts(candidate);
        var artistParts = GetComparisonParts(artistPath);
        if (candidateParts is null || artistParts is null)
        {
            return false;
        }

        if (rootFolderPath is not null &&
            (!IsSameOrDescendant(candidate, rootFolderPath) ||
             !IsSameOrDescendant(artistPath, rootFolderPath)))
        {
            return false;
        }

        if (candidateParts.Value.Segments.Count != artistParts.Value.Segments.Count)
        {
            return false;
        }

        return candidateParts.Value.Segments
            .Zip(artistParts.Value.Segments, AreEquivalentSegments)
            .All(matches => matches);
    }

    private static bool IsExclusiveCollaborationFolder(
        string candidate,
        string artistPath,
        string? rootFolderPath,
        bool? artistDirectoryExclusive,
        IReadOnlyList<string>? artistNames)
    {
        var candidateParts = GetComparisonParts(candidate);
        var artistParts = GetComparisonParts(artistPath);
        if (candidateParts is null ||
            artistParts is null ||
            candidateParts.Value.Segments.Count == 0 ||
            artistParts.Value.Segments.Count == 0)
        {
            return false;
        }

        if (rootFolderPath is not null)
        {
            if (!IsSameOrDescendant(candidate, rootFolderPath) ||
                IsSamePath(candidate, rootFolderPath))
            {
                return false;
            }
        }
        else if (IsFileSystemRoot(candidate) ||
                 candidateParts.Value.Segments.Count < 2)
        {
            return false;
        }

        if (artistDirectoryExclusive == false &&
            AreEquivalent(candidate, artistPath))
        {
            return false;
        }

        var candidateFolder = candidateParts.Value.Segments[^1];
        var acceptedArtistNames = new[] { artistParts.Value.Segments[^1] }
            .Concat(artistNames ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (acceptedArtistNames.Any(name =>
                AreEquivalentSegments(candidateFolder, name) ||
                FolderContainsArtistName(candidateFolder, name)))
        {
            return true;
        }

        var parentFolder = candidateParts.Value.Segments.Count > 1
            ? candidateParts.Value.Segments[^2]
            : null;
        return parentFolder is not null &&
               acceptedArtistNames.Any(name =>
                   AreEquivalentSegments(parentFolder, name) ||
                   FolderContainsArtistName(parentFolder, name));
    }

    private static bool AreEquivalentSegments(string left, string right)
    {
        return PathComparer.Equals(left, right) ||
               string.Equals(left, right, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   FoldFolderName(left),
                   FoldFolderName(right),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool FolderContainsArtistName(string folderName, string artistName)
    {
        var folder = FoldFolderName(folderName);
        var artist = FoldFolderName(artistName);
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(artist))
        {
            return false;
        }

        return folder == artist ||
               folder.StartsWith(artist + " ", StringComparison.OrdinalIgnoreCase) ||
               folder.Contains(" " + artist + " ", StringComparison.OrdinalIgnoreCase) ||
               folder.EndsWith(" " + artist, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetFolderNameKey(string? path)
    {
        var parts = GetComparisonParts(path ?? string.Empty);
        return parts is null || parts.Value.Segments.Count == 0
            ? null
            : FoldFolderName(parts.Value.Segments[^1]);
    }

    private static string? FindCommonDirectory(IReadOnlyList<string> directories)
    {
        var candidate = new DirectoryInfo(directories[0]);
        while (candidate is not null)
        {
            if (directories.All(directory => IsSameOrDescendant(directory, candidate.FullName)))
            {
                return candidate.FullName;
            }

            candidate = candidate.Parent;
        }

        return null;
    }

    private static bool LooksLikeDiscDirectory(string directory)
    {
        var name = Path.GetFileName(directory);
        return name.StartsWith("cd", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("disc", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("disk", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFileSystemRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrWhiteSpace(root) && IsSamePath(path, root);
    }

    private static bool IsSamePath(string path, string? other)
    {
        return AreEquivalent(path, other);
    }

    private static string? NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            return root is not null && PathComparer.Equals(fullPath, root)
                ? root
                : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (
            exception is ArgumentException or
            NotSupportedException or
            PathTooLongException)
        {
            return null;
        }
    }

    private static string GetComparisonKey(string path)
    {
        var resolved = ResolveExistingLinks(path);
        var parts = GetPathParts(resolved);
        if (parts is null)
        {
            return FoldForComparison(resolved);
        }

        return string.Join(
            Path.DirectorySeparatorChar,
            new[] { FoldForComparison(parts.Value.Root) }
                .Concat(parts.Value.Segments.Select(FoldForComparison)));
    }

    private static (string Root, IReadOnlyList<string> Segments)? GetComparisonParts(string path)
    {
        var normalized = NormalizeDirectory(path);
        if (normalized is null)
        {
            return null;
        }

        var parts = GetPathParts(ResolveExistingLinks(normalized));
        return parts is null
            ? null
            : (
                FoldForComparison(parts.Value.Root),
                parts.Value.Segments.Select(FoldForComparison).ToList());
    }

    private static (string Root, IReadOnlyList<string> Segments)? GetPathParts(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        var relative = path[root.Length..];
        var segments = relative
            .Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries)
            .ToList();
        return (root, segments);
    }

    private static string ResolveExistingLinks(string path)
    {
        try
        {
            var current = path;
            for (var depth = 0; depth < 32; depth++)
            {
                var resolved = ResolveLinkPass(current);
                if (PathComparer.Equals(resolved, current))
                {
                    return resolved;
                }

                current = resolved;
            }

            return current;
        }
        catch (Exception exception) when (
            exception is IOException or
            UnauthorizedAccessException or
            NotSupportedException)
        {
            return path;
        }
    }

    private static string ResolveLinkPass(string path)
    {
        var parts = GetPathParts(path);
        if (parts is null)
        {
            return path;
        }

        var current = parts.Value.Root;
        foreach (var segment in parts.Value.Segments)
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current))
            {
                continue;
            }

            var target = new DirectoryInfo(current).ResolveLinkTarget(true);
            if (target is not null)
            {
                current = target.FullName;
            }
        }

        return NormalizeDirectory(current) ?? path;
    }

    private static string FoldForComparison(string value)
    {
        var folded = value.Normalize(NormalizationForm.FormC)
            .Select(character => character switch
            {
                '\u2018' or '\u2019' or '\u02BC' or '\uFF07' => '\'',
                '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or
                    '\u2015' or '\u2212' or '\uFE58' or '\uFE63' or '\uFF0D' => '-',
                _ => character
            })
            .ToArray();
        return new string(folded).TrimEnd(' ', '.');
    }

    private static string FoldFolderName(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in FoldForComparison(value).Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(character switch
            {
                '&' or '+' or '/' or '_' => ' ',
                _ => character
            });
        }

        var folded = PunctuationRegex()
            .Replace(builder.ToString(), " ");
        folded = ArticleRegex().Replace(folded, " ");
        folded = WhitespaceRegex().Replace(folded, " ").Trim();
        return folded.ToLowerInvariant();
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex PunctuationRegex();

    [GeneratedRegex(@"\b(the|a|an|and|featuring|feat|ft)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ArticleRegex();

    [GeneratedRegex(@"^(cd|dis[ck])[\s._#-]*\d+", RegexOptions.IgnoreCase)]
    private static partial Regex NumberedDiscRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}

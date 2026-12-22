using NLog;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Plugins.AlbumArt.Connect;
using NzbDrone.Core.Plugins.AlbumArt.Services;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Tags;

namespace NzbDrone.Core.Plugins.AlbumArt.Scheduling;

public sealed class AlbumArtLibraryScan : ScheduledTaskBase<AlbumArtSettings>, IExecute<AlbumArtScanCommand>
{
    private readonly IArtistService _artistService;
    private readonly IAlbumService _albumService;
    private readonly IMediaFileService _mediaFileService;
    private readonly ICoverArtProcessor _processor;
    private readonly IAlbumArtworkResolver _resolver;
    private readonly IArtistArtworkResolver _artistResolver;
    private readonly IMissingArtworkTagService _missingArtworkTags;
    private readonly Lazy<INotificationFactory> _notificationFactory;
    private readonly Lazy<IRootFolderService> _rootFolderService;
    private readonly Logger _logger;

    public AlbumArtLibraryScan(
        IArtistService artistService,
        IAlbumService albumService,
        IMediaFileService mediaFileService,
        IMapCoversToLocal mediaCoverService,
        Lazy<ITagService> tagService,
        Lazy<INotificationFactory> notificationFactory,
        Lazy<IRootFolderService> rootFolderService,
        Logger logger)
    {
        _artistService = artistService;
        _albumService = albumService;
        _mediaFileService = mediaFileService;
        _notificationFactory = notificationFactory;
        _rootFolderService = rootFolderService;
        _processor = new CoverArtProcessor();
        _resolver = new AlbumArtworkResolver(mediaCoverService, logger);
        _artistResolver = new ArtistArtworkResolver(mediaCoverService, logger);
        _missingArtworkTags = new MissingArtworkTagService(artistService, tagService);
        _logger = logger;
    }

    public override string Name => "Album Art Optimizer Scan";

    public override Type CommandType => typeof(AlbumArtScanCommand);

    public override int IntervalMinutes => Settings?.ScanIntervalMinutes ?? 1440;

    public override CommandPriority Priority => CommandPriority.Low;

    public void Execute(AlbumArtScanCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var settings = ResolveSettings();
        var preview = settings.PreviewMissing ? new MissingArtworkPreview() : null;
        var options = settings.ToOptions() with
        {
            DryRun = command.DryRun || settings.DryRun || settings.PreviewMissing
        };
        var optimizeArtistImages = settings.OptimizeArtistImages && preview is null;
        var artists = command.ArtistId is > 0
            ? [_artistService.GetArtist(command.ArtistId.Value)]
            : _artistService.GetAllArtists()
                .Where(artist => artist.Monitored || settings.IncludeUnmonitored)
                .ToList();
        var albumCounters = new ScanCounters();
        var artistCounters = new ScanCounters();
        var unresolvedAlbums = new List<string>();

        foreach (var artist in artists.Where(artist => artist is not null))
        {
            try
            {
                if (optimizeArtistImages)
                {
                    artistCounters.Record(ProcessArtist(artist, options));
                }

                var albums = _albumService.GetAlbumsByArtistMetadataId(artist.ArtistMetadataId)
                    .Where(value => value.Monitored || settings.IncludeUnmonitored)
                    .ToList();
                var trackFilesByAlbum = albums.ToDictionary(
                    album => album.Id,
                    album => _mediaFileService.GetFilesByAlbum(album.Id)
                        .Where(file => File.Exists(file.Path))
                        .ToList());
                var rootFolderPath = ResolveRootFolderPath(artist);
                var artistNames = ArtistIdentityResolver.GetNames(artist);
                var effectiveArtistPath =
                    ArtistPathMappingResolver.Resolve(
                        artistNames,
                        rootFolderPath,
                        options.ArtistPathMappings) ??
                    artist.Path;
                var artistHasUnresolvedAlbums = false;
                foreach (var album in albums)
                {
                    var trackFiles = trackFilesByAlbum[album.Id];
                    if (trackFiles.Count == 0)
                    {
                        continue;
                    }

                    bool? artistDirectoryExclusive = rootFolderPath is null
                        ? null
                        : IsDirectoryExclusive(
                            album.Id,
                            effectiveArtistPath,
                            trackFilesByAlbum);
                    var trackPaths = trackFiles.Select(file => file.Path).ToList();
                    var directoryResolution = AlbumDirectoryResolver.Resolve(
                        trackPaths,
                        effectiveArtistPath,
                        rootFolderPath,
                        artistDirectoryExclusive,
                        artistNames);
                    var split = settings.CoverSplitAlbums
                        ? AlbumDirectoryResolver.ResolveSplit(
                            trackPaths,
                            directoryResolution,
                            effectiveArtistPath,
                            rootFolderPath,
                            artistNames,
                            directory => HoldsOnlyAlbum(directory, album.Id, trackFilesByAlbum))
                        : null;
                    if (split is not null)
                    {
                        directoryResolution = new AlbumDirectoryResolution(
                            split.Directories,
                            split.Rejections.Count > 0 ? string.Join("; ", split.Rejections) : null);
                    }

                    var directories = directoryResolution.Directories;
                    if (preview is not null)
                    {
                        PreviewAlbum(
                            preview,
                            album,
                            artist.Name,
                            trackPaths,
                            directoryResolution,
                            split is not null,
                            options);
                        continue;
                    }

                    if (!directoryResolution.HasSafeTarget)
                    {
                        albumCounters.RecordUnsafePath();
                        albumCounters.Record(new CoverArtResult(CoverArtOutcome.NoArtwork));
                        unresolvedAlbums.Add($"{artist.Name} — {album.Title} (unsafe path)");
                        _logger.Warn(
                            "AlbumArt scan rejected albumId={0} album='{1}': {2}",
                            album.Id,
                            album.Title,
                            directoryResolution.RejectionReason);
                        continue;
                    }

                    var unresolved = ProcessAlbum(
                        album,
                        artist.Name,
                        trackPaths,
                        directories,
                        split is not null,
                        options,
                        albumCounters);
                    if (split is { Rejections.Count: > 0 })
                    {
                        unresolved = true;
                        albumCounters.RecordUnsafePath();
                        _logger.Warn(
                            "AlbumArt scan skipped some folders of split albumId={0} album='{1}': {2}",
                            album.Id,
                            album.Title,
                            directoryResolution.RejectionReason);
                    }

                    artistHasUnresolvedAlbums |= unresolved;
                    if (unresolved)
                    {
                        unresolvedAlbums.Add($"{artist.Name} — {album.Title}");
                    }

                    foreach (var directory in directories)
                    {
                        if (optimizeArtistImages)
                        {
                            artistCounters.Record(ProcessDirectory(directory, options, ArtworkProfile.Artist));
                        }
                    }
                }

                if (!options.DryRun)
                {
                    _missingArtworkTags.Reconcile(artist, artistHasUnresolvedAlbums);
                }
            }
            catch (Exception exception)
            {
                albumCounters.RecordFailure();
                _logger.Warn(exception, "AlbumArt scan failed for artistId={0} artist='{1}'; continuing.", artist.Id, artist.Name);
            }
        }

        if (preview is not null)
        {
            command.ResultMessage = preview.Summary(albumCounters.Failed);
            _logger.Info("AlbumArt missing artwork preview complete: {0}", command.ResultMessage);
            return;
        }

        var unresolvedSummary = string.Join(", ", unresolvedAlbums.Take(25));
        if (unresolvedAlbums.Count > 25)
        {
            unresolvedSummary += $", and {unresolvedAlbums.Count - 25} more";
        }

        command.ResultMessage =
            $"album folders: {albumCounters.Processed} scanned, {albumCounters.Optimized} optimized, {albumCounters.Failed} failed, " +
            $"{unresolvedAlbums.Count} unresolved ({albumCounters.SourceSummary}); " +
            $"unsafe paths: {albumCounters.UnsafePaths}; " +
            $"artist locations: {artistCounters.Processed} scanned, {artistCounters.Optimized} optimized, {artistCounters.Unresolved} unresolved, {artistCounters.Failed} failed ({artistCounters.SourceSummary})" +
            (unresolvedAlbums.Count > 0 ? $"; unresolved: {unresolvedSummary}" : string.Empty);
        _logger.Info("AlbumArt library scan complete: {0}", command.ResultMessage);
    }

    private string? ResolveRootFolderPath(Artist artist)
    {
        if (!string.IsNullOrWhiteSpace(artist.RootFolderPath))
        {
            return artist.RootFolderPath;
        }

        try
        {
            var resolved = _rootFolderService.Value.GetBestRootFolderPath(artist.Path);
            return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
        }
        catch (Exception exception)
        {
            _logger.Warn(
                exception,
                "AlbumArt could not resolve the library root for artistId={0} path='{1}'.",
                artist.Id,
                artist.Path);
            return null;
        }
    }

    private static bool IsDirectoryExclusive(
        int albumId,
        string artistPath,
        IReadOnlyDictionary<int, List<TrackFile>> trackFilesByAlbum)
    {
        var currentDirectories = GetTrackDirectories(trackFilesByAlbum.GetValueOrDefault(albumId));
        if (currentDirectories.Count == 0)
        {
            return false;
        }

        var shared = trackFilesByAlbum
            .Where(entry => entry.Key != albumId)
            .SelectMany(entry => GetTrackDirectories(entry.Value))
            .Any(directory => currentDirectories.Any(current =>
                AlbumDirectoryResolver.AreEquivalent(directory, current)));
        return !shared;
    }

    private bool HoldsOnlyAlbum(
        string directory,
        int albumId,
        IReadOnlyDictionary<int, List<TrackFile>> trackFilesByAlbum)
    {
        // The database query covers every artist and unmonitored albums. The
        // loaded files also catch equivalent spellings of the same folder.
        return !_mediaFileService.GetFilesWithBasePath(directory)
                   .Any(file => file.AlbumId != albumId && File.Exists(file.Path)) &&
               !trackFilesByAlbum
                   .Where(entry => entry.Key != albumId)
                   .SelectMany(entry => GetTrackDirectories(entry.Value))
                   .Any(other => AlbumDirectoryResolver.IsSameOrDescendant(other, directory));
    }

    private void PreviewAlbum(
        MissingArtworkPreview preview,
        Album album,
        string artistName,
        IReadOnlyList<string> trackPaths,
        AlbumDirectoryResolution resolution,
        bool coverEveryDirectory,
        CoverArtOptions options)
    {
        preview.Checked++;
        var name = $"{artistName} — {album.Title}";
        if (resolution.RejectionReason is not null)
        {
            preview.Unsafe.Add(name);
            _logger.Info(
                "AlbumArt preview: albumId={0} album='{1}' status='unsafe folder' reason='{2}'",
                album.Id,
                name,
                resolution.RejectionReason);
        }

        if (!resolution.HasSafeTarget)
        {
            return;
        }

        var context = CreateContext(album, artistName, trackPaths);
        var sidecarOptions = options with { CreateMissingCover = false };
        var missing = new List<string>();
        foreach (var directory in resolution.Directories)
        {
            using var sidecar = _resolver.Resolve(directory, context, sidecarOptions);
            if (sidecar is null)
            {
                missing.Add(directory);
            }
        }

        var hasSidecar = missing.Count < resolution.Directories.Count;
        if (missing.Count == 0 || (hasSidecar && !coverEveryDirectory))
        {
            return;
        }

        string? source = null;
        string reason;
        if (!options.CreateMissingCover)
        {
            reason = "Create missing album covers is off";
        }
        else if (hasSidecar)
        {
            source = "another folder of this album";
            reason = $"available from {source}";
        }
        else
        {
            using var artwork = _resolver.Resolve(missing[0], context, options);
            source = artwork?.SourceKind.ToString();
            reason = source is not null
                ? $"available from {source}"
                : $"no artwork found; {context.Diagnostics.Summary}";
        }

        (source is null ? preview.Unavailable : preview.Available).Add(name);
        _logger.Info(
            "AlbumArt preview: albumId={0} album='{1}' status='missing artwork' folders='{2}' reason='{3}'",
            album.Id,
            name,
            string.Join("', '", missing),
            reason);
    }

    private static AlbumArtworkLookupContext CreateContext(
        Album album,
        string artistName,
        IReadOnlyList<string> trackPaths)
    {
        var release = album.AlbumReleases.Value.FirstOrDefault(value => value.Monitored) ??
                      album.AlbumReleases.Value.FirstOrDefault();
        return new AlbumArtworkLookupContext(album, release, trackPaths, artistName);
    }

    private static IReadOnlyList<string> GetTrackDirectories(IEnumerable<TrackFile>? files)
    {
        return (files ?? [])
            .Select(file => Path.GetDirectoryName(file.Path))
            .OfType<string>()
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();
    }

    private bool ProcessAlbum(
        Album album,
        string artistName,
        IReadOnlyList<string> trackPaths,
        IReadOnlyList<string> directories,
        bool coverEveryDirectory,
        CoverArtOptions options,
        ScanCounters counters)
    {
        if (directories.Count == 0)
        {
            counters.Record(new CoverArtResult(CoverArtOutcome.NoArtwork));
            return true;
        }

        var context = CreateContext(album, artistName, trackPaths);
        string? sidecarDirectory = null;
        var missingDirectories = new List<string>();
        var failed = false;

        foreach (var directory in directories)
        {
            using var artwork = _resolver.Resolve(
                directory,
                context,
                options with { CreateMissingCover = false });
            if (artwork is null)
            {
                missingDirectories.Add(directory);
                continue;
            }

            sidecarDirectory ??= directory;
            var result = _processor.ProcessSidecar(
                artwork.Path!,
                directory,
                options,
                ArtworkProfile.Album);
            counters.Record(result);
            failed |= result.Outcome == CoverArtOutcome.Failed;
        }

        if (missingDirectories.Count == 0 || (sidecarDirectory is not null && !coverEveryDirectory))
        {
            return failed;
        }

        if (sidecarDirectory is not null && !options.CreateMissingCover)
        {
            counters.Record(new CoverArtResult(CoverArtOutcome.NoArtwork));
            return true;
        }

        // Resolve once: a split album reuses artwork already in one of its own
        // folders before trying the other sources.
        using var fallback = _resolver.Resolve(
            sidecarDirectory ?? directories[0],
            context,
            options);
        if (fallback is null)
        {
            counters.Record(new CoverArtResult(CoverArtOutcome.NoArtwork));
            return true;
        }

        IReadOnlyList<string> targets = coverEveryDirectory ? missingDirectories : [directories[0]];
        foreach (var target in targets)
        {
            var result = ProcessFallback(fallback, target, options);
            counters.Record(result);
            failed |= result.Outcome == CoverArtOutcome.Failed;
        }

        return failed;
    }

    private CoverArtResult ProcessFallback(
        ResolvedArtwork artwork,
        string directory,
        CoverArtOptions options)
    {
        if (options.DryRun && artwork.Path is null && artwork.Data is { Length: 0 })
        {
            return new CoverArtResult(
                CoverArtOutcome.WouldOptimize,
                SourcePath: artwork.Description,
                DestinationPath: Path.Combine(directory, ArtworkProfile.Album.NormalizedFileName),
                SourceKind: artwork.SourceKind);
        }

        return artwork.Path is not null
            ? _processor.ProcessSource(
                artwork.Path,
                directory,
                options,
                ArtworkProfile.Album,
                artwork.SourceKind)
            : _processor.ProcessData(
                artwork.Data ?? [],
                artwork.Description,
                directory,
                options,
                ArtworkProfile.Album,
                artwork.SourceKind);
    }

    private CoverArtResult ProcessDirectory(
        string directory,
        CoverArtOptions options,
        ArtworkProfile profile)
    {
        try
        {
            return _processor.Process(directory, options, profile);
        }
        catch (Exception exception)
        {
            _logger.Warn(
                exception,
                "AlbumArt scan failed for profile='{0}' directory='{1}'; continuing.",
                profile.NormalizedFileName,
                directory);
            return new CoverArtResult(CoverArtOutcome.Failed, Error: exception.Message);
        }
    }

    private CoverArtResult ProcessArtist(
        Artist artist,
        CoverArtOptions options)
    {
        try
        {
            using var artwork = _artistResolver.Resolve(artist.Path, artist, options);
            if (artwork is null)
            {
                return new CoverArtResult(CoverArtOutcome.NoArtwork);
            }

            if (options.DryRun && artwork.Path is null && artwork.Data is { Length: 0 })
            {
                return new CoverArtResult(
                    CoverArtOutcome.WouldOptimize,
                    SourcePath: artwork.Description,
                    DestinationPath: Path.Combine(artist.Path, ArtworkProfile.Artist.NormalizedFileName),
                    SourceKind: artwork.SourceKind);
            }

            return artwork.Path is not null
                ? _processor.ProcessSource(
                    artwork.Path,
                    artist.Path,
                    options,
                    ArtworkProfile.Artist,
                    artwork.SourceKind)
                : _processor.ProcessData(
                    artwork.Data ?? [],
                    artwork.Description,
                    artist.Path,
                    options,
                    ArtworkProfile.Artist,
                    artwork.SourceKind);
        }
        catch (Exception exception)
        {
            _logger.Warn(
                exception,
                "AlbumArt artist scan failed: artistId={0} directory='{1}'; continuing.",
                artist.Id,
                artist.Path);
            return new CoverArtResult(CoverArtOutcome.Failed, Error: exception.Message);
        }
    }

    private AlbumArtSettings ResolveSettings()
    {
        try
        {
            var notificationSettings = _notificationFactory.Value.All()
                .Select(definition => definition.Settings)
                .OfType<AlbumArtSettings>()
                .FirstOrDefault();
            if (notificationSettings is not null)
            {
                return notificationSettings;
            }
        }
        catch (Exception exception)
        {
            _logger.Warn(exception, "AlbumArt scan could not resolve Connect settings; using Metadata settings.");
        }

        return Settings ?? new AlbumArtSettings();
    }

    private sealed class MissingArtworkPreview
    {
        private const int MaxListed = 25;

        public int Checked { get; set; }

        public List<string> Available { get; } = [];

        public List<string> Unavailable { get; } = [];

        public List<string> Unsafe { get; } = [];

        public string Summary(int failed)
        {
            return $"preview only, nothing was changed: {Checked} albums checked, {failed} failed" +
                   Describe("missing, artwork available", Available) +
                   Describe("missing, no artwork found", Unavailable) +
                   Describe("unsafe folders", Unsafe) +
                   "; see the log for every album and reason";
        }

        private static string Describe(string label, List<string> albums)
        {
            var listed = string.Join(", ", albums.Take(MaxListed));
            var more = albums.Count > MaxListed ? $", and {albums.Count - MaxListed} more" : string.Empty;
            return $"; {label}: {albums.Count}" + (albums.Count > 0 ? $" ({listed}{more})" : string.Empty);
        }
    }

    private sealed class ScanCounters
    {
        public int Processed { get; private set; }

        public int Optimized { get; private set; }

        public int Failed { get; private set; }

        public int Unresolved { get; private set; }

        public int UnsafePaths { get; private set; }

        private Dictionary<ArtworkSourceKind, int> Sources { get; } = [];

        public string SourceSummary =>
            string.Join(
                ", ",
                Enum.GetValues<ArtworkSourceKind>()
                    .Select(source => $"{source.ToString().ToLowerInvariant()}: {Sources.GetValueOrDefault(source)}"));

        public void Record(CoverArtResult result)
        {
            Processed++;
            Optimized += result.Outcome is CoverArtOutcome.Optimized or CoverArtOutcome.WouldOptimize ? 1 : 0;
            Unresolved += result.Outcome == CoverArtOutcome.NoArtwork ? 1 : 0;
            Failed += result.Outcome == CoverArtOutcome.Failed ? 1 : 0;
            if (result.SourceKind is { } source)
            {
                Sources[source] = Sources.GetValueOrDefault(source) + 1;
            }
        }

        public void RecordFailure()
        {
            Failed++;
        }

        public void RecordUnsafePath()
        {
            UnsafePaths++;
        }
    }
}

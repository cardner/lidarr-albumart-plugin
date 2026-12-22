using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NLog;
using NzbDrone.Core.Extras.Metadata;
using NzbDrone.Core.Extras.Metadata.Consumers.Xbmc;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Plugins.AlbumArt.Connect;
using NzbDrone.Core.Plugins.AlbumArt.Scheduling;
using NzbDrone.Core.Plugins.AlbumArt.Services;
using NzbDrone.Core.RootFolders;
using SixLabors.ImageSharp;

namespace NzbDrone.Core.Plugins.AlbumArt.ArtistNfo;

public sealed partial class ArtistNfoTask : ScheduledTaskBase<ArtistNfoSettings>, IExecute<ArtistNfoCommand>
{
    private const string FileName = "artist.nfo";
    private const int MaxConsecutiveLookupFailures = 5;

    private readonly IArtistService _artistService;
    private readonly IAlbumService _albumService;
    private readonly IMediaFileService _mediaFileService;
    private readonly IMapCoversToLocal _coverMapper;
    private readonly Lazy<IMetadataFactory> _metadataFactory;
    private readonly Lazy<INotificationFactory> _notificationFactory;
    private readonly Lazy<IRootFolderService> _rootFolderService;
    private readonly IArtistDetailsClient _details;
    private readonly IArtworkDownloader _downloader;
    private readonly Logger _logger;
    private int _withoutAudioDb;

    public ArtistNfoTask(
        IArtistService artistService,
        IAlbumService albumService,
        IMediaFileService mediaFileService,
        IMapCoversToLocal coverMapper,
        Lazy<IMetadataFactory> metadataFactory,
        Lazy<INotificationFactory> notificationFactory,
        Lazy<IRootFolderService> rootFolderService,
        Logger logger)
        : this(
            artistService,
            albumService,
            mediaFileService,
            coverMapper,
            metadataFactory,
            notificationFactory,
            rootFolderService,
            new ArtistDetailsClient(logger),
            new CoverArtArchiveDownloader(logger),
            logger)
    {
    }

    internal ArtistNfoTask(
        IArtistService artistService,
        IAlbumService albumService,
        IMediaFileService mediaFileService,
        IMapCoversToLocal coverMapper,
        Lazy<IMetadataFactory> metadataFactory,
        Lazy<INotificationFactory> notificationFactory,
        Lazy<IRootFolderService> rootFolderService,
        IArtistDetailsClient details,
        IArtworkDownloader downloader,
        Logger logger)
    {
        _artistService = artistService;
        _albumService = albumService;
        _mediaFileService = mediaFileService;
        _coverMapper = coverMapper;
        _metadataFactory = metadataFactory;
        _notificationFactory = notificationFactory;
        _rootFolderService = rootFolderService;
        _details = details;
        _downloader = downloader;
        _logger = logger;
    }

    private enum Outcome
    {
        Created,
        Replaced,
        Existing,
        Skipped,
        LookupFailed
    }

    public override string Name => "Artist NFO (full)";

    public override Type CommandType => typeof(ArtistNfoCommand);

    public override int IntervalMinutes => Settings?.ScanIntervalMinutes ?? 1440;

    public override CommandPriority Priority => CommandPriority.Low;

    public void Execute(ArtistNfoCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        // Lidarr runs commands on an instance without a definition.
        var definitions = _metadataFactory.Value.All();
        if (definitions.FirstOrDefault(definition =>
                definition.Enable && definition.Settings is ArtistNfoSettings)?.Settings
            is not ArtistNfoSettings settings)
        {
            command.ResultMessage = $"{Name} is turned off in Settings → Metadata; nothing was done.";
            return;
        }

        var warning = string.Empty;
        if (definitions.Any(definition =>
                definition.Enable && definition.Settings is XbmcMetadataSettings { ArtistMetadata: true }))
        {
            warning = "; WARNING: Lidarr's Kodi (XBMC) / Emby artist metadata is on and will overwrite these files";
            _logger.Warn("Artist NFO: Lidarr's Kodi (XBMC) / Emby metadata also writes artist.nfo and will overwrite full files. Turn off its Artist Metadata option.");
        }

        var mappings = ResolvePathMappings();
        var artists = command.ArtistId is > 0
            ? [_artistService.GetArtist(command.ArtistId.Value)]
            : _artistService.GetAllArtists();
        var counts = Enum.GetValues<Outcome>().ToDictionary(outcome => outcome, _ => 0);
        var backdrops = 0;
        var failed = 0;
        _withoutAudioDb = 0;
        var consecutiveLookupFailures = 0;
        foreach (var artist in artists.Where(artist => artist is not null))
        {
            try
            {
                var outcome = ProcessArtist(artist, settings, mappings, ref backdrops);
                counts[outcome]++;
                if (outcome == Outcome.LookupFailed)
                {
                    if (++consecutiveLookupFailures == MaxConsecutiveLookupFailures)
                    {
                        _logger.Warn("Artist NFO stopped early: online lookups keep failing. The next run continues.");
                        warning = "; stopped early because online lookups kept failing" + warning;
                        break;
                    }
                }
                else if (outcome is Outcome.Created or Outcome.Replaced)
                {
                    consecutiveLookupFailures = 0;
                }
            }
            catch (Exception exception)
            {
                failed++;
                _logger.Warn(exception, "Artist NFO failed for artistId={0} artist='{1}'; continuing.", artist.Id, artist.Name);
            }
        }

        if (_withoutAudioDb > 0)
        {
            warning = $"; TheAudioDB refused the plugin, so {_withoutAudioDb} files use a biography from Wikipedia or Lidarr, if any, and have no TheAudioDB ID" + warning;
        }

        var verb = settings.DryRun ? "would be " : string.Empty;
        command.ResultMessage =
            $"artist.nfo: {counts[Outcome.Created]} {verb}created, {counts[Outcome.Replaced]} {verb}replaced, " +
            $"{counts[Outcome.Existing]} already present, {counts[Outcome.Skipped]} skipped, " +
            $"{counts[Outcome.LookupFailed]} to retry after a failed lookup, {failed} failed; " +
            $"backdrops: {backdrops} {verb}added{warning}";
        _logger.Info("Artist NFO run complete: {0}", command.ResultMessage);
    }

    private Outcome ProcessArtist(Artist artist, ArtistNfoSettings settings, string? mappings, ref int backdrops)
    {
        var root = ResolveRootFolder(artist);
        var directory = ArtistPathMappingResolver.Resolve(ArtistIdentityResolver.GetNames(artist), root, mappings) ??
                        artist.Path;
        var trackFiles = _mediaFileService.GetFilesByArtist(artist.Id);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            directory = FindMusicFolder(directory, trackFiles) ?? directory;
        }

        if (string.IsNullOrWhiteSpace(directory) ||
            !Directory.Exists(directory) ||
            string.IsNullOrWhiteSpace(root) ||
            AlbumDirectoryResolver.AreEquivalent(directory, root) ||
            !AlbumDirectoryResolver.IsSameOrDescendant(directory, root) ||
            !Guid.TryParse(artist.ForeignArtistId, out var musicBrainzId))
        {
            _logger.Debug("Artist NFO skipped artist='{0}': no usable folder or MusicBrainz ID at '{1}'.", artist.Name, directory);
            return Outcome.Skipped;
        }

        var target = Path.Combine(directory, FileName);
        var exists = File.Exists(target);
        var replace = exists && settings.ReplaceLidarrFiles && ArtistNfoDocument.IsLidarrExport(target);
        var needsBackdrop = settings.CreateBackdrop &&
                            FindImage(directory, BackdropRegex()) is null &&
                            (FindCachedFanart(artist) ?? FindRemoteFanart(artist)) is not null;
        if (exists && !replace && !needsBackdrop)
        {
            return Outcome.Existing;
        }

        var files = trackFiles
            .Where(file => IsInside(file.Path, directory) && File.Exists(file.Path))
            .ToList();
        if (files.Count == 0)
        {
            return exists ? Outcome.Existing : Outcome.Skipped;
        }

        if (settings.DryRun)
        {
            if (needsBackdrop)
            {
                backdrops++;
                _logger.Info("Artist NFO preview: would add a backdrop to '{0}'", directory);
            }

            if (exists && !replace)
            {
                return Outcome.Existing;
            }

            _logger.Info("Artist NFO preview: would {0} '{1}'", replace ? "replace" : "create", target);
            return replace ? Outcome.Replaced : Outcome.Created;
        }

        if (needsBackdrop && SaveBackdrop(artist, directory))
        {
            backdrops++;
        }

        if (exists && !replace)
        {
            return Outcome.Existing;
        }

        var details = _details.Get(musicBrainzId.ToString("D"));
        if (details is null)
        {
            return Outcome.LookupFailed;
        }

        var contents = BuildDocument(artist, musicBrainzId, directory, files, details, settings).ToBytes();
        if (replace && !File.Exists(target + ".bak"))
        {
            File.Copy(target, target + ".bak");
        }

        // Without overwrite, a file that appeared during the lookup is kept.
        WriteAtomically(target, contents, replace);
        _withoutAudioDb += details.AudioDbRefused ? 1 : 0;
        _logger.Info("Artist NFO {0} '{1}'", replace ? "replaced" : "created", target);
        return replace ? Outcome.Replaced : Outcome.Created;
    }

    /// <summary>
    /// Lidarr's artist folder can be an empty twin of the one holding the music,
    /// differing only in case or punctuation. Returns the folder with the music.
    /// </summary>
    private static string? FindMusicFolder(string directory, IReadOnlyList<TrackFile> files)
    {
        directory = Path.TrimEndingDirectorySeparator(directory);
        if (files.Any(file => IsInside(file.Path, directory)))
        {
            return directory;
        }

        var depth = directory.Split(Path.DirectorySeparatorChar).Length;
        return files
            .Select(file => file.Path.Split(Path.DirectorySeparatorChar))
            .Where(parts => parts.Length > depth)
            .GroupBy(parts => string.Join(Path.DirectorySeparatorChar, parts.Take(depth)), StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Key)
            .FirstOrDefault(folder => AlbumDirectoryResolver.IsSameOrDescendant(folder, directory));
    }

    private static bool IsInside(string path, string directory)
    {
        return path.StartsWith(
            Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private ArtistNfoDocument BuildDocument(
        Artist artist,
        Guid musicBrainzId,
        string directory,
        IReadOnlyList<TrackFile> files,
        ArtistDetails details,
        ArtistNfoSettings settings)
    {
        var albums = ReadAlbums(artist, directory, files);
        var poster = FindImage(directory, FolderRegex()) ?? FindImage(directory, PosterRegex());
        var backdrop = FindImage(directory, BackdropRegex());
        return new ArtistNfoDocument
        {
            Title = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
            MusicBrainzId = musicBrainzId.ToString("D"),
            Biography = details.Biography ?? artist.Metadata?.Value?.Overview ?? string.Empty,
            DateAdded = albums.Select(album => album.DateAdded).OfType<string>().Min(StringComparer.Ordinal),
            Formed = details.Formed,
            Ended = details.Ended,
            RuntimeMinutes = albums.Sum(album => album.Minutes),
            Country = details.Country,
            Genres = albums.SelectMany(album => album.Genres)
                .SelectMany(genre => genre.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal)
                .ToList(),
            Styles = details.Styles,
            AudioDbId = details.AudioDbId,
            PosterPath = poster is null ? null : settings.MapArtPath(poster),
            FanartPath = backdrop is null ? null : settings.MapArtPath(backdrop),
            Albums = albums.Select(album => new ArtistNfoAlbum(album.Title, album.Year)).ToList()
        };
    }

    /// <summary>
    /// Reads each album folder's album.nfo, and fills whatever it lacks from Lidarr.
    /// </summary>
    private IReadOnlyList<AlbumInfo> ReadAlbums(Artist artist, string directory, IReadOnlyList<TrackFile> files)
    {
        var known = _albumService.GetAlbumsByArtistMetadataId(artist.ArtistMetadataId)
            .ToDictionary(album => album.Id);
        var filesByFolder = files
            .Where(file => known.ContainsKey(file.AlbumId))
            .ToLookup(
                file => Path.GetRelativePath(directory, file.Path).Split(Path.DirectorySeparatorChar) is { Length: > 1 } parts
                    ? parts[0]
                    : string.Empty,
                StringComparer.Ordinal);
        var folders = Directory.EnumerateDirectories(directory)
            .Select(path => Path.GetFileName(path)!)
            .Append(string.Empty)
            .Order(StringComparer.Ordinal);
        var result = new List<AlbumInfo>();
        foreach (var folder in folders)
        {
            var fromLidarr = filesByFolder[folder]
                .GroupBy(file => file.AlbumId)
                .Select(group => FromLidarr(known[group.Key], group))
                .ToList();
            var fromFile = folder.Length == 0
                ? null
                : ReadAlbumNfo(Path.Combine(directory, folder, "album.nfo"));
            if (fromFile is null || fromLidarr.Count > 1)
            {
                result.AddRange(fromLidarr);
                continue;
            }

            var fallback = fromLidarr.FirstOrDefault();
            result.Add(new AlbumInfo(
                string.IsNullOrWhiteSpace(fromFile.Title) ? fallback?.Title ?? folder : fromFile.Title,
                fromFile.Year ?? fallback?.Year,
                fromFile.Minutes > 0 ? fromFile.Minutes : fallback?.Minutes ?? 0,
                fromFile.Genres.Count > 0 ? fromFile.Genres : fallback?.Genres ?? [],
                fromFile.DateAdded ?? fallback?.DateAdded));
        }

        return result.OrderBy(album => album.DateAdded, StringComparer.Ordinal).ToList();
    }

    private static AlbumInfo FromLidarr(Album album, IEnumerable<TrackFile> files)
    {
        var releases = album.AlbumReleases?.Value ?? [];
        var release = releases.FirstOrDefault(value => value.Monitored) ?? releases.FirstOrDefault();
        return new AlbumInfo(
            album.Title,
            (release?.ReleaseDate ?? album.ReleaseDate)?.Year.ToString(CultureInfo.InvariantCulture),
            (int)Math.Round((release?.Duration ?? 0) / 60000d),
            album.Genres ?? [],
            files.Min(file => file.DateAdded).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
    }

    private AlbumInfo? ReadAlbumNfo(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var root = XDocument.Load(path).Root;
            if (root is null || root.Name.LocalName != "album")
            {
                return null;
            }

            string? Value(string name) =>
                root.Element(name)?.Value.Trim() is { Length: > 0 } value ? value : null;
            return new AlbumInfo(
                Value("title") ?? string.Empty,
                Value("year"),
                int.TryParse(Value("runtime"), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ? minutes : 0,
                root.Elements("genre")
                    .Select(element => element.Value.Trim())
                    .Where(value => value.Length > 0)
                    .ToList(),
                Value("dateadded"));
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            _logger.Debug(exception, "Artist NFO could not read '{0}'; using Lidarr's album data.", path);
            return null;
        }
    }

    private bool SaveBackdrop(Artist artist, string directory)
    {
        try
        {
            var data = FindCachedFanart(artist) is { } cached
                ? File.ReadAllBytes(cached)
                : _downloader.Download(FindRemoteFanart(artist)!);

            if (data is null || data.Length == 0)
            {
                return false;
            }

            var extension = Image.DetectFormat(data).Name switch
            {
                "JPEG" => ".jpg",
                "PNG" => ".png",
                _ => null
            };
            if (extension is null)
            {
                return false;
            }

            WriteAtomically(Path.Combine(directory, "backdrop" + extension), data, false);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ImageFormatException)
        {
            _logger.Warn(exception, "Artist NFO could not save a backdrop for artist='{0}'.", artist.Name);
            return false;
        }
    }

    /// <summary>
    /// Lidarr can hold cached images for an artist whose image list is empty, and
    /// its own pages then use the cache. So look for the file, not the list entry.
    /// </summary>
    private string? FindCachedFanart(Artist artist)
    {
        return new[] { ".jpg", ".png", ".jpeg" }
            .Select(extension => _coverMapper.GetCoverPath(
                artist.Id,
                MediaCoverEntity.Artist,
                MediaCoverTypes.Fanart,
                extension))
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }

    private static string? FindRemoteFanart(Artist artist)
    {
        var fanart = artist.Metadata?.Value?.Images?.FirstOrDefault(image => image.CoverType == MediaCoverTypes.Fanart);
        return Uri.TryCreate(fanart?.RemoteUrl ?? fanart?.Url, UriKind.Absolute, out var uri) &&
               uri.Scheme == Uri.UriSchemeHttps &&
               !uri.IsLoopback
            ? uri.AbsoluteUri
            : null;
    }

    private static string? FindImage(string directory, Regex pattern)
    {
        return Directory.EnumerateFiles(directory)
            .Where(path => pattern.IsMatch(Path.GetFileName(path)))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static void WriteAtomically(string target, byte[] contents, bool overwrite)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, contents);
            File.Move(temporary, target, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string? ResolveRootFolder(Artist artist)
    {
        return string.IsNullOrWhiteSpace(artist.RootFolderPath)
            ? _rootFolderService.Value.GetBestRootFolderPath(artist.Path)
            : artist.RootFolderPath;
    }

    private string? ResolvePathMappings()
    {
        // Shared with the artwork connection, so mappings are entered once.
        return _notificationFactory.Value.All()
            .Select(definition => definition.Settings)
            .OfType<AlbumArtSettings>()
            .FirstOrDefault()?.ArtistPathMappings;
    }

    [GeneratedRegex(@"^(backdrop|fanart)\d*\.(jpg|jpeg|png)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BackdropRegex();

    [GeneratedRegex(@"^folder\.(jpg|jpeg|png)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FolderRegex();

    [GeneratedRegex(@"^(poster|artist)\.(jpg|jpeg|png)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PosterRegex();

    private sealed record AlbumInfo(
        string Title,
        string? Year,
        int Minutes,
        IReadOnlyList<string> Genres,
        string? DateAdded);
}

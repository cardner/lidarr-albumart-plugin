using Moq;
using NLog;
using NzbDrone.Core.Extras.Metadata;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Plugins.AlbumArt.Connect;
using NzbDrone.Core.Plugins.AlbumArt.Scheduling;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Tags;
using SkiaSharp;
using Xunit;

namespace Lidarr.Plugin.AlbumArt.Tests;

public sealed class AlbumArtLibraryScanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"album-art-scan-{Guid.NewGuid():N}");
    private readonly List<Artist> _artists = [];
    private readonly List<Album> _albums = [];
    private readonly List<TrackFile> _files = [];
    private readonly Mock<ITagService> _tags = new();
    private readonly Mock<IArtistService> _artistService = new();

    public AlbumArtLibraryScanTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void New_options_are_off_by_default()
    {
        var settings = new AlbumArtSettings();

        Assert.False(settings.CoverSplitAlbums);
        Assert.False(settings.IncludeUnmonitored);
        Assert.False(settings.PreviewMissing);
    }

    [Fact]
    public void Split_album_stays_unresolved_when_option_is_off()
    {
        var album = AddAlbum(AddArtist("Band"), "Album", "Band/Album", "MUSIC/Band/Album");
        AddCover(album);

        var message = Scan(new AlbumArtSettings());

        Assert.Contains("unsafe paths: 1", message, StringComparison.Ordinal);
        Assert.False(HasCover("Band/Album"));
        Assert.False(HasCover("MUSIC/Band/Album"));
    }

    [Fact]
    public void Split_album_gets_a_cover_in_every_folder_and_rescan_changes_nothing()
    {
        var album = AddAlbum(AddArtist("Band"), "Album", "Band/Album", "MUSIC/Band/Album");
        AddCover(album);
        var settings = new AlbumArtSettings { CoverSplitAlbums = true };

        var message = Scan(settings);

        Assert.Contains("0 unresolved", message, StringComparison.Ordinal);
        Assert.True(HasCover("Band/Album"));
        Assert.True(HasCover("MUSIC/Band/Album"));
        Assert.False(HasCover("Band"));
        Assert.False(HasCover("MUSIC"));
        Assert.False(HasCover(string.Empty));

        var before = Snapshot();
        Assert.Contains("0 optimized", Scan(settings), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void Split_album_reuses_a_sibling_cover_and_keeps_existing_artwork()
    {
        AddAlbum(AddArtist("Band"), "Album", "Band/Album", "MUSIC/Band/Album");
        WriteImage("MUSIC/Band/Album/cover.jpg", 320);
        var existing = File.ReadAllBytes(At("MUSIC/Band/Album/cover.jpg"));

        Scan(new AlbumArtSettings { CoverSplitAlbums = true });

        Assert.Equal(existing, File.ReadAllBytes(At("MUSIC/Band/Album/cover.jpg")));
        using var copied = SKBitmap.Decode(At("Band/Album/cover.jpg"));
        Assert.Equal(320, copied.Width);
    }

    [Fact]
    public void Folders_that_differ_only_in_punctuation_each_get_a_cover()
    {
        AddAlbum(AddArtist("Band"), "You'll Be Fine", "Band/You'll Be Fine", "Band/You\u2019ll Be Fine");
        WriteImage("Band/You'll Be Fine/cover.jpg", 320);

        Scan(new AlbumArtSettings { CoverSplitAlbums = true });

        Assert.True(HasCover("Band/You\u2019ll Be Fine"));
    }

    [Fact]
    public void Split_album_is_not_filled_when_creating_covers_is_off()
    {
        AddAlbum(AddArtist("Band"), "Album", "Band/Album", "MUSIC/Band/Album");
        WriteImage("Band/Album/cover.jpg", 320);

        var message = Scan(new AlbumArtSettings { CoverSplitAlbums = true, CreateMissingCover = false });

        Assert.Contains("1 unresolved", message, StringComparison.Ordinal);
        Assert.False(HasCover("MUSIC/Band/Album"));
    }

    [Fact]
    public void Split_folders_under_one_artist_do_not_put_a_cover_in_the_artist_folder()
    {
        var artist = AddArtist("Band");
        AddCover(AddAlbum(artist, "Album", "Band/Album", "Band/Album Deluxe"));
        WriteImage("Band/Other/cover.jpg", 200);
        AddAlbum(artist, "Other", "Band/Other");

        Scan(new AlbumArtSettings { CoverSplitAlbums = true });

        Assert.True(HasCover("Band/Album"));
        Assert.True(HasCover("Band/Album Deluxe"));
        Assert.False(HasCover("Band"));
    }

    [Theory]
    [InlineData("Band/Album/CD1", "Band/Album/CD2", "Band/Album")]
    [InlineData("Band/Band/Disc 1", "Band/Band/Disc 2", "Band/Band")]
    public void Multi_disc_album_keeps_one_cover_in_the_album_folder(string first, string second, string parent)
    {
        AddCover(AddAlbum(AddArtist("Band"), "Album", first, second));

        Scan(new AlbumArtSettings { CoverSplitAlbums = true });

        Assert.True(HasCover(parent));
        Assert.False(HasCover(first));
        Assert.False(HasCover(second));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Split_folder_shared_with_any_other_album_is_skipped(bool sameArtist)
    {
        var artist = AddArtist("Band");
        AddCover(AddAlbum(artist, "Album", "Band/Album", "Band/Mixed"));
        AddAlbum(sameArtist ? artist : AddArtist("Someone Else"), "Other", "Band/Mixed").Monitored = false;

        var message = Scan(new AlbumArtSettings { CoverSplitAlbums = true });

        Assert.True(HasCover("Band/Album"));
        Assert.False(HasCover("Band/Mixed"));
        Assert.Contains("Band — Album", message, StringComparison.Ordinal);
        Assert.Contains("unsafe paths: 1", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Split_folder_of_an_unrelated_artist_is_skipped()
    {
        AddCover(AddAlbum(AddArtist("Band"), "Album", "Band/Album", "Stranger/Soundtrack"));

        Scan(new AlbumArtSettings { CoverSplitAlbums = true });

        Assert.True(HasCover("Band/Album"));
        Assert.False(HasCover("Stranger/Soundtrack"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unmonitored_artists_and_albums_are_scanned_only_when_enabled(bool enabled)
    {
        var monitored = AddArtist("Band");
        var album = AddAlbum(monitored, "Album", "Band/Album");
        album.Monitored = false;
        AddCover(album);
        var unmonitored = AddArtist("Quiet");
        unmonitored.Monitored = false;
        AddCover(AddAlbum(unmonitored, "Record", "Quiet/Record"));

        Scan(new AlbumArtSettings { IncludeUnmonitored = enabled });

        Assert.Equal(enabled, HasCover("Band/Album"));
        Assert.Equal(enabled, HasCover("Quiet/Record"));
    }

    [Fact]
    public void Preview_lists_missing_artwork_without_changing_files_or_tags()
    {
        var artist = AddArtist("Band");
        AddCover(AddAlbum(artist, "Fixable", "Band/Fixable"));
        AddAlbum(artist, "Hopeless", "Band/Hopeless");
        AddAlbum(artist, "Scattered", "Band/Scattered", "MUSIC/Band/Scattered");
        AddAlbum(artist, "Fine", "Band/Fine");
        // These would normally be converted, renamed and removed.
        WriteImage("Band/Fine/folder.png", 1800);
        WriteImage("Band/artist.png", 1800);
        var before = Snapshot();

        var message = Scan(new AlbumArtSettings { PreviewMissing = true, UseCoverArtArchive = false });

        Assert.Equal(before, Snapshot());
        Assert.Contains("nothing was changed: 4 albums checked", message, StringComparison.Ordinal);
        Assert.Contains("artwork available: 1 (Band — Fixable)", message, StringComparison.Ordinal);
        Assert.Contains("no artwork found: 1 (Band — Hopeless)", message, StringComparison.Ordinal);
        Assert.Contains("unsafe folders: 1 (Band — Scattered)", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Fine", message, StringComparison.Ordinal);
        _artistService.Verify(value => value.UpdateArtist(It.IsAny<Artist>(), It.IsAny<bool>()), Times.Never);
        _tags.Verify(value => value.Add(It.IsAny<Tag>()), Times.Never);
    }

    [Fact]
    public void Preview_reports_split_folders_that_can_reuse_a_sibling_cover()
    {
        AddAlbum(AddArtist("Band"), "Album", "Band/Album", "MUSIC/Band/Album");
        WriteImage("Band/Album/cover.jpg", 320);
        var before = Snapshot();

        var message = Scan(new AlbumArtSettings
        {
            PreviewMissing = true,
            CoverSplitAlbums = true,
            UseCoverArtArchive = false
        });

        Assert.Equal(before, Snapshot());
        Assert.Contains("artwork available: 1 (Band — Album)", message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
    }

    private string Scan(AlbumArtSettings settings)
    {
        // Keep the tests off the network; embedded lookup needs real audio.
        settings.UseCoverArtArchive = false;
        settings.ExtractEmbeddedArtwork = false;
        _artistService.Setup(value => value.GetAllArtists()).Returns(_artists);
        _tags.Setup(value => value.All()).Returns([]);
        _tags.Setup(value => value.Add(It.IsAny<Tag>())).Returns((Tag tag) => tag);
        var albumService = new Mock<IAlbumService>();
        albumService.Setup(value => value.GetAlbumsByArtistMetadataId(It.IsAny<int>()))
            .Returns((int id) => _albums.Where(album => album.ArtistMetadataId == id).ToList());
        var mediaFiles = new Mock<IMediaFileService>();
        mediaFiles.Setup(value => value.GetFilesByAlbum(It.IsAny<int>()))
            .Returns((int id) => _files.Where(file => file.AlbumId == id).ToList());
        mediaFiles.Setup(value => value.GetFilesWithBasePath(It.IsAny<string>()))
            .Returns((string path) => _files
                .Where(file => file.Path.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .ToList());
        var covers = new Mock<IMapCoversToLocal>();
        covers.Setup(value => value.GetCoverPath(
                It.IsAny<int>(),
                It.IsAny<MediaCoverEntity>(),
                It.IsAny<MediaCoverTypes>(),
                It.IsAny<string>(),
                It.IsAny<int?>()))
            .Returns((int id, MediaCoverEntity _, MediaCoverTypes _, string _, int? _) =>
                Path.Combine(_root, ".lidarr", $"{id}.jpg"));
        var notifications = new Mock<INotificationFactory>();
        notifications.Setup(value => value.All())
            .Returns([new NotificationDefinition { Settings = settings }]);
        var rootFolders = new Mock<IRootFolderService>();
        rootFolders.Setup(value => value.GetBestRootFolderPath(It.IsAny<string>())).Returns(_root);
        var scan = new AlbumArtLibraryScan(
            _artistService.Object,
            albumService.Object,
            mediaFiles.Object,
            covers.Object,
            new Lazy<ITagService>(() => _tags.Object),
            new Lazy<INotificationFactory>(() => notifications.Object),
            new Lazy<IRootFolderService>(() => rootFolders.Object),
            LogManager.GetCurrentClassLogger())
        {
            Definition = new MetadataDefinition { Settings = new AlbumArtSettings() }
        };
        var command = new AlbumArtScanCommand();
        scan.Execute(command);
        return command.ResultMessage;
    }

    private Artist AddArtist(string name)
    {
        var id = _artists.Count + 1;
        var artist = new Artist
        {
            Id = id,
            ArtistMetadataId = id + 100,
            Name = name,
            Monitored = true,
            Path = At(name)
        };
        Directory.CreateDirectory(artist.Path);
        _artists.Add(artist);
        return artist;
    }

    private Album AddAlbum(Artist artist, string title, params string[] folders)
    {
        var album = new Album
        {
            Id = _albums.Count + 1,
            ArtistMetadataId = artist.ArtistMetadataId,
            Title = title,
            Monitored = true,
            AlbumReleases = new List<AlbumRelease>
            {
                new() { ForeignReleaseId = Guid.NewGuid().ToString(), Monitored = true }
            }
        };
        _albums.Add(album);
        foreach (var folder in folders)
        {
            Directory.CreateDirectory(At(folder));
            var path = Path.Combine(At(folder), $"{album.Id}.flac");
            File.WriteAllBytes(path, []);
            _files.Add(new TrackFile { AlbumId = album.Id, Path = path });
        }

        return album;
    }

    private void AddCover(Album album)
    {
        album.Images = [new MediaCover(MediaCoverTypes.Cover, "http://localhost/cover.jpg")];
        WriteImage($".lidarr/{album.Id}.jpg", 500);
    }

    private string At(string relative) => Path.Combine(_root, relative);

    private bool HasCover(string folder) => File.Exists(Path.Combine(At(folder), "cover.jpg"));

    private List<string> Snapshot()
    {
        return Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Select(path => $"{path}|{new FileInfo(path).Length}|{File.GetLastWriteTimeUtc(path).Ticks}")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private void WriteImage(string relative, int size)
    {
        var path = At(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(size, size);
        bitmap.Erase(SKColors.SteelBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(
            path.EndsWith(".png", StringComparison.Ordinal) ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg,
            90);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }
}

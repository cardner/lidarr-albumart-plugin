using System.Net;
using System.Text;
using System.Xml.Linq;
using Moq;
using NLog;
using NzbDrone.Core.Extras.Metadata;
using NzbDrone.Core.Extras.Metadata.Consumers.Xbmc;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Plugins.AlbumArt.ArtistNfo;
using NzbDrone.Core.Plugins.AlbumArt.Connect;
using NzbDrone.Core.Plugins.AlbumArt.Services;
using NzbDrone.Core.RootFolders;
using SkiaSharp;
using Xunit;

namespace Lidarr.Plugin.AlbumArt.Tests;

public sealed class ArtistNfoTests : IDisposable
{
    private const string Id = "0743b15a-3c32-48c8-ad58-cb325350befa";
    private const string LidarrExport =
        "<artist>\n  <name>Band</name>\n  <rating>10.0</rating>\n  <musicbrainzartistid>" + Id +
        "</musicbrainzartistid>\n  <biography />\n  <outline />\n</artist>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"artist-nfo-{Guid.NewGuid():N}");
    private readonly List<Artist> _artists = [];
    private readonly List<Album> _albums = [];
    private readonly List<TrackFile> _files = [];
    private readonly List<MetadataDefinition> _definitions = [];
    private readonly Mock<IArtistDetailsClient> _details = new();
    private readonly ArtistNfoSettings _settings = new();
    private string _mappings = string.Empty;

    public ArtistNfoTests()
    {
        Directory.CreateDirectory(_root);
        _definitions.Add(new MetadataDefinition { Enable = true, Settings = _settings });
        _details.Setup(value => value.Get(It.IsAny<string>()))
            .Returns(new ArtistDetails("Bio & more\r\nLine 2", "42", "1991-11-01", "2003-01-01", "United Kingdom", ["britpop"]));
    }

    [Fact]
    public void Writes_the_exact_full_layout()
    {
        AddArtist("Band");
        AddTrack(1, "Band/Second");
        AddTrack(1, "Band/First");
        WriteAlbumNfo("Band/Second", "Second <2>", "1997", "60", "2025-08-30 00:20:05", "Rock; Britpop");
        WriteAlbumNfo("Band/First", "First", "1994", "53", "2025-08-29 23:31:48", "Rock");
        File.WriteAllText(At("Band/folder.jpg"), "x");
        File.WriteAllText(At("Band/artist.jpg"), "x");
        File.WriteAllText(At("Band/backdrop1.jpg"), "x");
        _settings.ArtPathMapping = $"{_root}=/volume1/Music";

        Assert.Contains("1 created", Run(), StringComparison.Ordinal);

        var expected = $"""
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <artist>
              <biography>Bio &amp; more
            Line 2</biography>
              <outline>Bio &amp; more
            Line 2</outline>
              <lockdata>false</lockdata>
              <dateadded>2025-08-29 23:31:48</dateadded>
              <title>Band</title>
              <year>1991</year>
              <formed>1991-11-01</formed>
              <enddate>2003-01-01</enddate>
              <runtime>113</runtime>
              <country>United Kingdom</country>
              <genre>Britpop</genre>
              <genre>Rock</genre>
              <style>britpop</style>
              <audiodbartistid>42</audiodbartistid>
              <musicbrainzartistid>{Id}</musicbrainzartistid>
              <art>
                <poster>/volume1/Music/Band/folder.jpg</poster>
                <fanart>/volume1/Music/Band/backdrop1.jpg</fanart>
              </art>
              <disbanded>2003-01-01</disbanded>
              <album>
                <title>First</title>
                <year>1994</year>
              </album>
              <album>
                <title>Second &lt;2&gt;</title>
                <year>1997</year>
              </album>
            </artist>
            """.ReplaceLineEndings("\n");
        var bytes = File.ReadAllBytes(At("Band/artist.nfo"));
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        Assert.Equal(expected, Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    [Fact]
    public void Unknown_details_are_left_out_and_empty_elements_match_the_layout()
    {
        AddArtist("Band");
        AddTrack(1, "Band/Album");
        _details.Setup(value => value.Get(Id)).Returns(new ArtistDetails(null, null, null, null, null, []));

        Run();

        var text = File.ReadAllText(At("Band/artist.nfo"));
        Assert.Contains("<biography />", text, StringComparison.Ordinal);
        Assert.Contains("<art />", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<year>1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("audiodbartistid", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Lidarr_fills_in_when_album_nfo_is_missing_or_short()
    {
        AddArtist("Band");
        AddTrack(1, "Band/NoFile", "From Lidarr");
        AddTrack(1, "Band/Short", "Lidarr title");
        File.WriteAllText(At("Band/Short/album.nfo"), "<album><title>File title</title></album>");

        Run();

        var root = XDocument.Load(At("Band/artist.nfo")).Root!;
        Assert.Equal(["File title", "From Lidarr"], root.Elements("album").Select(album => album.Element("title")!.Value).Order());
        Assert.All(root.Elements("album"), album => Assert.Equal("2001", album.Element("year")!.Value));
        Assert.Equal("80", root.Element("runtime")!.Value);
        Assert.Equal("Punk", root.Element("genre")!.Value);
    }

    [Fact]
    public void Existing_files_are_never_changed_by_default()
    {
        AddArtist("Band");
        AddTrack(1, "Band/Album");
        File.WriteAllText(At("Band/artist.nfo"), LidarrExport);

        Assert.Contains("1 already present", Run(), StringComparison.Ordinal);

        Assert.Equal(LidarrExport, File.ReadAllText(At("Band/artist.nfo")));
        _details.Verify(value => value.Get(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void Replace_option_backs_up_Lidarr_files_and_leaves_all_others()
    {
        const string full = "<artist><name>Full</name><musicbrainzartistid>x</musicbrainzartistid><lockdata>false</lockdata></artist>";
        AddArtist("Band");
        AddTrack(1, "Band/Album");
        AddArtist("Full");
        AddTrack(2, "Full/Album");
        AddArtist("Broken");
        AddTrack(3, "Broken/Album");
        File.WriteAllText(At("Band/artist.nfo"), LidarrExport);
        File.WriteAllText(At("Full/artist.nfo"), full);
        File.WriteAllText(At("Broken/artist.nfo"), "<artist>");
        _settings.ReplaceLidarrFiles = true;

        var message = Run();

        Assert.Contains("1 replaced, 2 already present", message, StringComparison.Ordinal);
        Assert.Equal(LidarrExport, File.ReadAllText(At("Band/artist.nfo.bak")));
        Assert.Contains("<lockdata>", File.ReadAllText(At("Band/artist.nfo")), StringComparison.Ordinal);
        Assert.Equal(full, File.ReadAllText(At("Full/artist.nfo")));
        Assert.Equal("<artist>", File.ReadAllText(At("Broken/artist.nfo")));
        Assert.Contains("0 replaced, 3 already present", Run(), StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_lookups_write_nothing_and_stop_the_run_early()
    {
        for (var id = 1; id <= 7; id++)
        {
            AddArtist($"Band{id}");
            AddTrack(id, $"Band{id}/Album");
        }

        _details.Setup(value => value.Get(It.IsAny<string>())).Returns((ArtistDetails?)null);

        var message = Run();

        Assert.Contains("5 to retry", message, StringComparison.Ordinal);
        Assert.Contains("stopped early", message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_root, "*artist.nfo*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Preview_and_disabled_entries_change_nothing()
    {
        AddArtist("Band");
        AddTrack(1, "Band/Album");
        _settings.DryRun = true;
        Assert.Contains("1 would be created", Run(), StringComparison.Ordinal);

        _settings.DryRun = false;
        _definitions[0].Enable = false;
        Assert.Contains("turned off", Run(), StringComparison.Ordinal);

        Assert.False(File.Exists(At("Band/artist.nfo")));
        _details.Verify(value => value.Get(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void Library_root_missing_folders_and_empty_artists_are_skipped()
    {
        AddArtist("Root").Path = _root;
        AddTrack(1, "Loose");
        AddArtist("Gone").Path = At("Nowhere");
        AddArtist("Empty");

        Assert.Contains("0 created", Run(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_root, "*artist.nfo*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("Fun", "Fun_")]
    [InlineData("Jack\u2019s Mannequin", "Jack's Mannequin")]
    public void File_goes_to_the_folder_with_the_music_not_an_empty_twin(string lidarrFolder, string musicFolder)
    {
        AddArtist(lidarrFolder);
        AddTrack(1, $"{musicFolder}/Album");

        Assert.Contains("1 created", Run(), StringComparison.Ordinal);

        Assert.False(File.Exists(At($"{lidarrFolder}/artist.nfo")));
        Assert.Single(XDocument.Load(At($"{musicFolder}/artist.nfo")).Root!.Elements("album"));
        Assert.Contains("1 already present", Run(), StringComparison.Ordinal);
    }

    [Fact]
    public void Music_in_an_unrelated_folder_does_not_get_a_file()
    {
        AddArtist("Band");
        AddTrack(1, "Someone Else/Album");

        Assert.Contains("0 created", Run(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_root, "artist.nfo", SearchOption.AllDirectories));
    }

    [Fact]
    public void Artwork_connection_path_mapping_is_used()
    {
        AddArtist("MF DOOM").Path = At("missing");
        AddTrack(1, "DOOM/Album");
        _mappings = "MF DOOM=DOOM";

        Run();

        Assert.Contains("<title>DOOM</title>", File.ReadAllText(At("DOOM/artist.nfo")), StringComparison.Ordinal);
    }

    [Fact]
    public void Warns_when_the_Kodi_export_would_overwrite_files()
    {
        var kodi = new MetadataDefinition { Enable = true, Settings = new XbmcMetadataSettings { ArtistMetadata = true } };
        _definitions.Add(kodi);
        Assert.Contains("WARNING", Run(), StringComparison.Ordinal);

        kodi.Enable = false;
        Assert.DoesNotContain("WARNING", Run(), StringComparison.Ordinal);
    }

    [Fact]
    public void Backdrop_is_added_only_when_asked_and_missing()
    {
        var artist = AddArtist("Band");
        artist.Metadata.Value.Images = [new MediaCover(MediaCoverTypes.Fanart, "http://localhost/fanart.jpg")];
        AddTrack(1, "Band/Album");
        WriteJpeg(".lidarr/1.jpg");
        Run();
        Assert.False(File.Exists(At("Band/backdrop.jpg")));

        _settings.CreateBackdrop = true;
        Assert.Contains("backdrops: 1 added", Run(), StringComparison.Ordinal);
        Assert.Equal(File.ReadAllBytes(At(".lidarr/1.jpg")), File.ReadAllBytes(At("Band/backdrop.jpg")));

        Assert.Contains("backdrops: 0 added", Run(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cached_fanart_is_found_when_the_artist_has_no_image_records()
    {
        AddArtist("Band").Metadata.Value.Images = [];
        WriteJpeg(".lidarr/1.jpg");
        AddTrack(1, "Band/Album");
        File.WriteAllText(At("Band/artist.nfo"), "<artist />");
        _settings.CreateBackdrop = true;
        _settings.DryRun = true;

        Assert.Contains("backdrops: 1 would be added", Run(), StringComparison.Ordinal);

        Assert.False(File.Exists(At("Band/backdrop.jpg")));

        _settings.DryRun = false;
        Assert.Contains("backdrops: 1 added", Run(), StringComparison.Ordinal);
        Assert.Equal(File.ReadAllBytes(At(".lidarr/1.jpg")), File.ReadAllBytes(At("Band/backdrop.jpg")));
        Assert.Equal("<artist />", File.ReadAllText(At("Band/artist.nfo")));
    }

    [Fact]
    public void No_backdrop_is_promised_without_fanart()
    {
        AddArtist("Band");
        AddTrack(1, "Band/Album");
        _settings.CreateBackdrop = true;
        _settings.DryRun = true;

        Assert.Contains("backdrops: 0 would be added", Run(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void Import_queues_one_artist_only_when_enabled(bool enabled, int expected)
    {
        _definitions[0].Enable = enabled;
        var queue = new Mock<IManageCommandQueue>();
        var handler = new ArtistNfoImportHandler(
            new Lazy<IMetadataFactory>(MetadataFactory),
            new Lazy<IManageCommandQueue>(() => queue.Object),
            LogManager.GetCurrentClassLogger());

        handler.Handle(new AlbumImportedEvent(AddArtist("Band"), new Album(), new AlbumRelease(), [], [], true, null));

        queue.Verify(
            value => value.Push(
                It.Is<ArtistNfoCommand>(command => command.ArtistId == 1 && !command.UpdateScheduledTask),
                CommandPriority.Low,
                It.IsAny<CommandTrigger>()),
            Times.Exactly(expected));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("/Music=/volume1/Music", true)]
    [InlineData("/Music", false)]
    [InlineData("/Music=", false)]
    public void Art_path_mapping_is_validated(string mapping, bool valid)
    {
        Assert.Equal(valid, new ArtistNfoSettings { ArtPathMapping = mapping }.Validate().IsValid);
    }

    [Fact]
    public void Art_path_mapping_matches_whole_folder_names()
    {
        var settings = new ArtistNfoSettings { ArtPathMapping = "/Music=/volume1/Music" };

        Assert.Equal("/volume1/Music/A/folder.jpg", settings.MapArtPath("/Music/A/folder.jpg"));
        Assert.Equal("/Music2/A/folder.jpg", settings.MapArtPath("/Music2/A/folder.jpg"));
    }

    [Fact]
    public void Client_reads_both_sites_and_retries_when_busy()
    {
        var busy = true;
        var waits = new List<TimeSpan>();
        var client = Client(
            request =>
            {
                if (request.Host == "musicbrainz.org" && busy)
                {
                    busy = false;
                    return (HttpStatusCode.ServiceUnavailable, string.Empty);
                }

                return (HttpStatusCode.OK, request.Host == "musicbrainz.org"
                    ? """{"area":{"name":"London"},"country":"GB","life-span":{"begin":"1991-11","end":null},"tags":[{"name":"punk","count":2},{"name":"bad","count":0},{"name":"emo","count":1}]}"""
                    : $$"""{"artists":[{"idArtist":"113116","strMusicBrainzID":"{{Id}}","strBiographyEN":"Bio"}]}""");
            },
            waits);

        var details = client.Get(Id)!;

        Assert.Equal(("Bio", "113116", "1991-11-01", null, "United Kingdom"), (details.Biography, details.AudioDbId, details.Formed, details.Ended, details.Country));
        Assert.Equal(["emo", "punk"], details.Styles);
        Assert.Contains(TimeSpan.FromSeconds(3), waits);
    }

    [Fact]
    public void Client_tells_an_unknown_artist_from_a_failed_lookup()
    {
        var unknown = Client(request => request.Host == "musicbrainz.org"
            ? (HttpStatusCode.NotFound, string.Empty)
            : (HttpStatusCode.OK, """{"artists":null}"""));
        var wrongArtist = Client(request => request.Host == "musicbrainz.org"
            ? (HttpStatusCode.OK, "{}")
            : (HttpStatusCode.OK, """{"artists":[{"idArtist":"1","strMusicBrainzID":"other","strBiographyEN":"Wrong"}]}"""));

        Assert.NotNull(unknown.Get(Id));
        Assert.Null(unknown.Get(Id)!.Biography);
        Assert.Null(wrongArtist.Get(Id)!.Biography);
        Assert.Null(Client(_ => (HttpStatusCode.ServiceUnavailable, string.Empty)).Get(Id));
        Assert.Null(Client(_ => (HttpStatusCode.OK, "<html>")).Get(Id));
        Assert.Null(unknown.Get("not-an-id"));
    }

    [Fact]
    public void Client_stops_asking_a_site_that_refuses_it_and_keeps_the_rest()
    {
        var audioDbRequests = 0;
        var client = Client(request =>
        {
            if (request.Host == "musicbrainz.org")
            {
                return (HttpStatusCode.OK, """{"life-span":{"begin":"1991"}}""");
            }

            audioDbRequests++;
            return (HttpStatusCode.Forbidden, "blocked");
        });

        Assert.True(client.Get(Id)!.AudioDbRefused);
        Assert.Equal("1991-01-01", client.Get(Id)!.Formed);
        Assert.Equal(1, audioDbRequests);
    }

    [Theory]
    [InlineData("Q292061", "", "Wiki bio")]
    [InlineData("Q1", "", null)]
    [InlineData("Q292061", ",\"disambiguation\":\"\"", null)]
    public void Client_uses_Wikipedia_only_for_the_linked_artist(string pageItem, string extra, string? expected)
    {
        var client = WikipediaClient(
            """{"entities":{"Q292061":{"id":"Q292061","sitelinks":{"enwiki":{"title":"A&B (band)"}}}}}""",
            uri =>
            {
                Assert.EndsWith("titles=A%26B%20%28band%29", uri.AbsoluteUri, StringComparison.Ordinal);
                return (HttpStatusCode.OK, "{\"query\":{\"pages\":[{\"extract\":\"Wiki bio\",\"pageprops\":{\"wikibase_item\":\"" + pageItem + "\"" + extra + "}}]}}");
            });

        Assert.Equal(expected, client.Get(Id)!.Biography);
    }

    [Fact]
    public void Client_retries_later_when_Wikipedia_is_down_but_not_when_it_has_no_article()
    {
        const string linked = """{"entities":{"Q292061":{"id":"Q292061","sitelinks":{"enwiki":{"title":"Band"}}}}}""";

        Assert.Null(WikipediaClient(linked, _ => (HttpStatusCode.ServiceUnavailable, string.Empty)).Get(Id));
        Assert.Null(WikipediaClient(linked, _ => (HttpStatusCode.Forbidden, string.Empty)).Get(Id)!.Biography);
        var noArticle = WikipediaClient(
            """{"entities":{"Q292061":{"id":"Q292061","sitelinks":{}}}}""",
            _ => throw new InvalidOperationException("Wikipedia should not be asked."));
        Assert.Null(noArticle.Get(Id)!.Biography);
    }

    [Theory]
    [InlineData("Monk (; October 10, 1917) was", "Monk (October 10, 1917) was")]
    [InlineData("Band (; , ) is", "Band is")]
    [InlineData("Tricot (Hepburn: toriko; ) is", "Tricot (Hepburn: toriko) is")]
    [InlineData("Band (UK) is; ok", "Band (UK) is; ok")]
    public void Wikipedia_leftover_punctuation_is_removed(string text, string expected)
    {
        Assert.Equal(expected, ArtistDetailsClient.CleanIntro(text));
    }

    [Fact]
    public void Refused_details_fall_back_to_Lidarr_and_are_reported()
    {
        AddArtist("Band").Metadata.Value.Overview = "Lidarr bio";
        AddTrack(1, "Band/Album");
        _details.Setup(value => value.Get(Id))
            .Returns(new ArtistDetails(null, null, null, null, null, [], AudioDbRefused: true));

        Assert.Contains("TheAudioDB refused the plugin, so 1 files", Run(), StringComparison.Ordinal);
        Assert.Contains("<biography>Lidarr bio</biography>", File.ReadAllText(At("Band/artist.nfo")), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
    }

    private static ArtistDetailsClient Client(
        Func<Uri, (HttpStatusCode Status, string Body)> respond,
        List<TimeSpan>? waits = null)
    {
        return new ArtistDetailsClient(
            LogManager.GetCurrentClassLogger(),
            new StubHandler(respond),
            wait => waits?.Add(wait));
    }

    private static ArtistDetailsClient WikipediaClient(
        string wikidata,
        Func<Uri, (HttpStatusCode Status, string Body)> wikipedia)
    {
        return Client(uri => uri.Host switch
        {
            "musicbrainz.org" => (HttpStatusCode.OK, """{"relations":[{"type":"wikidata","url":{"resource":"https://www.wikidata.org/wiki/Q292061"}}]}"""),
            "www.wikidata.org" => (HttpStatusCode.OK, wikidata),
            "en.wikipedia.org" => wikipedia(uri),
            _ => (HttpStatusCode.Forbidden, string.Empty)
        });
    }

    private string Run()
    {
        var artists = new Mock<IArtistService>();
        artists.Setup(value => value.GetAllArtists()).Returns(_artists);
        var albums = new Mock<IAlbumService>();
        albums.Setup(value => value.GetAlbumsByArtistMetadataId(It.IsAny<int>()))
            .Returns((int id) => _albums.Where(album => album.ArtistMetadataId == id).ToList());
        var files = new Mock<IMediaFileService>();
        files.Setup(value => value.GetFilesByArtist(It.IsAny<int>()))
            .Returns((int id) => _files
                .Where(file => _albums.Single(album => album.Id == file.AlbumId).ArtistMetadataId == id + 100)
                .ToList());
        var covers = new Mock<IMapCoversToLocal>();
        covers.Setup(value => value.GetCoverPath(
                It.IsAny<int>(),
                It.IsAny<MediaCoverEntity>(),
                It.IsAny<MediaCoverTypes>(),
                It.IsAny<string>(),
                It.IsAny<int?>()))
            .Returns((int id, MediaCoverEntity _, MediaCoverTypes _, string _, int? _) => At($".lidarr/{id}.jpg"));
        var notifications = new Mock<INotificationFactory>();
        notifications.Setup(value => value.All())
            .Returns([new NotificationDefinition { Settings = new AlbumArtSettings { ArtistPathMappings = _mappings } }]);
        var rootFolders = new Mock<IRootFolderService>();
        rootFolders.Setup(value => value.GetBestRootFolderPath(It.IsAny<string>())).Returns(_root);
        var task = new ArtistNfoTask(
            artists.Object,
            albums.Object,
            files.Object,
            covers.Object,
            new Lazy<IMetadataFactory>(MetadataFactory),
            new Lazy<INotificationFactory>(() => notifications.Object),
            new Lazy<IRootFolderService>(() => rootFolders.Object),
            _details.Object,
            new CoverArtArchiveDownloader(
                LogManager.GetCurrentClassLogger(),
                new StubHandler(_ => (HttpStatusCode.NotFound, string.Empty))),
            LogManager.GetCurrentClassLogger());
        var command = new ArtistNfoCommand();
        task.Execute(command);
        return command.CompletionMessage;
    }

    private IMetadataFactory MetadataFactory()
    {
        var factory = new Mock<IMetadataFactory>();
        factory.Setup(value => value.All()).Returns(_definitions);
        return factory.Object;
    }

    private Artist AddArtist(string name)
    {
        var id = _artists.Count + 1;
        var artist = new Artist
        {
            Id = id,
            ArtistMetadataId = id + 100,
            Path = At(name),
            Metadata = new ArtistMetadata { Name = name, ForeignArtistId = Id }
        };
        Directory.CreateDirectory(artist.Path);
        _artists.Add(artist);
        return artist;
    }

    private void AddTrack(int artistId, string folder, string title = "Album")
    {
        var album = new Album
        {
            Id = _albums.Count + 1,
            ArtistMetadataId = artistId + 100,
            Title = title,
            Genres = ["Punk"],
            ReleaseDate = new DateTime(2001, 2, 3),
            AlbumReleases = new List<AlbumRelease> { new() { Monitored = true, Duration = 40 * 60000 } }
        };
        _albums.Add(album);
        Directory.CreateDirectory(At(folder));
        var path = Path.Combine(At(folder), "1.flac");
        File.WriteAllBytes(path, []);
        _files.Add(new TrackFile { AlbumId = album.Id, Path = path, DateAdded = new DateTime(2025, 1, 2) });
    }

    private void WriteAlbumNfo(string folder, string title, string year, string runtime, string added, params string[] genres)
    {
        new XElement(
            "album",
            new XElement("title", title),
            new XElement("year", year),
            new XElement("runtime", runtime),
            new XElement("dateadded", added),
            genres.Select(genre => new XElement("genre", genre))).Save(At($"{folder}/album.nfo"));
    }

    private void WriteJpeg(string relative)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(relative))!);
        using var bitmap = new SKBitmap(64, 64);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 80);
        File.WriteAllBytes(At(relative), data.ToArray());
    }

    private string At(string relative) => Path.Combine(_root, relative);

    private sealed class StubHandler(Func<Uri, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = respond(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}

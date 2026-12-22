using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using NLog;

namespace NzbDrone.Core.Plugins.AlbumArt.ArtistNfo;

public sealed record ArtistDetails(
    string? Biography,
    string? AudioDbId,
    string? Formed,
    string? Ended,
    string? Country,
    IReadOnlyList<string> Styles,
    bool AudioDbRefused = false);

public interface IArtistDetailsClient
{
    /// <summary>Returns null when a site could not be reached, so the caller can retry later.</summary>
    ArtistDetails? Get(string musicBrainzId);
}

internal sealed partial class ArtistDetailsClient : IArtistDetailsClient
{
    // 123 is TheAudioDB's public key for free use, limited to 30 requests a minute.
    private const string AudioDbUrl = "https://www.theaudiodb.com/api/v1/json/123/artist-mb.php?i=";
    private const string MusicBrainzUrl = "https://musicbrainz.org/ws/2/artist/";
    private const string WikidataUrl = "https://www.wikidata.org/w/api.php?action=wbgetentities&props=sitelinks&sitefilter=enwiki&format=json&ids=";
    private const string WikipediaUrl = "https://en.wikipedia.org/w/api.php?action=query&prop=extracts%7Cpageprops&ppprop=disambiguation%7Cwikibase_item&exintro=1&explaintext=1&redirects=1&format=json&formatversion=2&titles=";
    private const int MaxAttempts = 4;
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(2);

    private readonly HttpClient _client;
    private readonly Action<TimeSpan> _wait;
    private readonly Logger _logger;
    private readonly Dictionary<string, DateTime> _nextRequest = [];
    private DateTime _audioDbRefusedUntil;

    public ArtistDetailsClient(Logger logger)
        : this(logger, new HttpClientHandler(), Thread.Sleep)
    {
    }

    internal ArtistDetailsClient(Logger logger, HttpMessageHandler handler, Action<TimeSpan> wait)
    {
        _logger = logger;
        _wait = wait;
        _client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = MaxResponseBytes
        };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LidarrAlbumArtOptimizer", "1.0"));
    }

    private enum Lookup
    {
        Answered,
        Refused,
        Failed
    }

    public ArtistDetails? Get(string musicBrainzId)
    {
        if (!Guid.TryParse(musicBrainzId, out var parsed))
        {
            return null;
        }

        var id = parsed.ToString("D");
        JsonDocument? audioDb = null;
        if (DateTime.UtcNow >= _audioDbRefusedUntil)
        {
            switch (GetJson(AudioDbUrl + id, TimeSpan.FromSeconds(2.1), out audioDb))
            {
                case Lookup.Failed:
                    return null;
                case Lookup.Refused:
                    // Its firewall can turn this plugin away. Respect that and stop asking for a while.
                    _audioDbRefusedUntil = DateTime.UtcNow.AddHours(12);
                    break;
            }
        }

        using (audioDb)
        {
            if (GetJson(
                    $"{MusicBrainzUrl}{id}?inc=tags+url-rels&fmt=json",
                    TimeSpan.FromSeconds(1.1),
                    out var musicBrainz) != Lookup.Answered)
            {
                return null;
            }

            using (musicBrainz)
            {
                var details = Parse(id, audioDb?.RootElement, musicBrainz?.RootElement) with
                {
                    AudioDbRefused = DateTime.UtcNow < _audioDbRefusedUntil
                };
                if (details.Biography is not null)
                {
                    return details;
                }

                return TryGetWikipediaIntro(musicBrainz?.RootElement, out var intro)
                    ? details with { Biography = intro }
                    : null;
            }
        }
    }

    internal static string? NormalizeDate(string? value)
    {
        if (DateTime.TryParseExact(
                value,
                ["yyyy", "yyyy-MM", "yyyy-MM-dd"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static ArtistDetails Parse(string id, JsonElement? audioDb, JsonElement? musicBrainz)
    {
        string? biography = null;
        string? audioDbId = null;
        if (Property(audioDb, "artists") is { ValueKind: JsonValueKind.Array } artists &&
            artists.GetArrayLength() > 0)
        {
            var artist = artists[0];
            var match = Text(artist, "strMusicBrainzID");
            if (match is null || match.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                biography = Text(artist, "strBiographyEN") ?? Text(artist, "strBiography");
                audioDbId = Text(artist, "idArtist");
            }
        }

        var lifeSpan = Property(musicBrainz, "life-span");
        var styles = Property(musicBrainz, "tags") is { ValueKind: JsonValueKind.Array } tags
            ? tags.EnumerateArray()
                .Where(tag => Property(tag, "count") is { ValueKind: JsonValueKind.Number } count &&
                              count.GetInt32() > 0)
                .Select(tag => Text(tag, "name"))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList()
            : [];
        return new ArtistDetails(
            biography,
            audioDbId,
            NormalizeDate(Text(lifeSpan, "begin")),
            NormalizeDate(Text(lifeSpan, "end")),
            Country(musicBrainz),
            styles);
    }

    /// <summary>
    /// Follows MusicBrainz's Wikidata link to the English article, so an artist
    /// is never matched by name. False means a lookup failed and can be retried.
    /// </summary>
    private bool TryGetWikipediaIntro(JsonElement? musicBrainz, out string? intro)
    {
        intro = null;
        var item = Property(musicBrainz, "relations") is { ValueKind: JsonValueKind.Array } relations
            ? relations.EnumerateArray()
                .Where(relation => Text(relation, "type") == "wikidata")
                .Select(relation => Text(Property(relation, "url"), "resource")?.Split('/')[^1])
                .FirstOrDefault(value => value is { Length: > 1 } &&
                                         value[0] == 'Q' &&
                                         value.Skip(1).All(char.IsAsciiDigit))
            : null;
        if (item is null)
        {
            return true;
        }

        var spacing = TimeSpan.FromSeconds(1);
        var lookup = GetJson(WikidataUrl + item, spacing, out var wikidata);
        string? entityId = null;
        string? title = null;
        using (wikidata)
        {
            if (lookup != Lookup.Answered)
            {
                return lookup == Lookup.Refused;
            }

            if (Property(wikidata?.RootElement, "entities") is { ValueKind: JsonValueKind.Object } entities)
            {
                // A merged item comes back under its new ID.
                var entity = entities.EnumerateObject().Select(value => value.Value).FirstOrDefault();
                entityId = Text(entity, "id");
                title = Text(Property(Property(entity, "sitelinks"), "enwiki"), "title");
            }
        }

        if (title is null)
        {
            return true;
        }

        lookup = GetJson(WikipediaUrl + Uri.EscapeDataString(title), spacing, out var wikipedia);
        using (wikipedia)
        {
            if (lookup != Lookup.Answered)
            {
                return lookup == Lookup.Refused;
            }

            if (Property(Property(wikipedia?.RootElement, "query"), "pages") is { ValueKind: JsonValueKind.Array } pages &&
                pages.GetArrayLength() > 0)
            {
                var properties = Property(pages[0], "pageprops");
                if (Text(properties, "wikibase_item") == entityId &&
                    Property(properties, "disambiguation") is null)
                {
                    intro = Text(pages[0], "extract") is { } extract ? CleanIntro(extract) : null;
                }
            }
        }

        return true;
    }

    /// <summary>Plain-text extracts drop pronunciations but keep their punctuation, as in "Monk (; born 1917)".</summary>
    internal static string CleanIntro(string text)
    {
        return EmptyParentheses().Replace(
            TrailingPunctuation().Replace(LeadingPunctuation().Replace(text, "("), ")"),
            string.Empty);
    }

    [GeneratedRegex(@"\((?:\s*[;,])+\s*")]
    private static partial Regex LeadingPunctuation();

    [GeneratedRegex(@"(?:\s*[;,])+\s*\)")]
    private static partial Regex TrailingPunctuation();

    [GeneratedRegex(@" ?\(\s*\)")]
    private static partial Regex EmptyParentheses();

    private static string? Country(JsonElement? artist)
    {
        var area = Property(artist, "area");
        var code = Text(artist, "country");
        if (Property(area, "iso-3166-1-codes") is { ValueKind: JsonValueKind.Array } || code is null)
        {
            return Text(area, "name");
        }

        try
        {
            // The area is a city or region here; the code still names the country.
            return new RegionInfo(code).EnglishName;
        }
        catch (ArgumentException)
        {
            return Text(area, "name");
        }
    }

    private static JsonElement? Property(JsonElement? element, string name)
    {
        return element is { ValueKind: JsonValueKind.Object } value &&
               value.TryGetProperty(name, out var property) &&
               property.ValueKind != JsonValueKind.Null
            ? property
            : null;
    }

    private static string? Text(JsonElement? element, string name)
    {
        return Property(element, name) is { ValueKind: JsonValueKind.String } value &&
               !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
    }

    /// <summary>Answered with a null document means the site has no such artist.</summary>
    private Lookup GetJson(string url, TimeSpan spacing, out JsonDocument? document)
    {
        document = null;
        var host = new Uri(url).Host;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (_nextRequest.TryGetValue(host, out var next) && next > DateTime.UtcNow)
            {
                _wait(next - DateTime.UtcNow);
            }

            string reason;
            var retryAfter = TimeSpan.Zero;
            try
            {
                using var response = _client.GetAsync(url).GetAwaiter().GetResult();
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return Lookup.Answered;
                }

                if (response.IsSuccessStatusCode)
                {
                    document = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                    return Lookup.Answered;
                }

                reason = $"status {(int)response.StatusCode}";
                retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.Zero;
                if (response.StatusCode != HttpStatusCode.TooManyRequests &&
                    (int)response.StatusCode < 500)
                {
                    _logger.Warn("Artist NFO lookup refused: host='{0}' {1}", host, reason);
                    return Lookup.Refused;
                }
            }
            catch (Exception exception) when (
                exception is HttpRequestException or OperationCanceledException or IOException or JsonException)
            {
                reason = exception.Message;
            }
            finally
            {
                _nextRequest[host] = DateTime.UtcNow + spacing;
            }

            if (attempt < MaxAttempts)
            {
                var backoff = TimeSpan.FromSeconds(3 * Math.Pow(2, attempt - 1));
                if (retryAfter > MaxRetryAfter)
                {
                    _logger.Warn("Artist NFO lookup postponed: host='{0}' asked to wait {1}", host, retryAfter);
                    return Lookup.Failed;
                }

                _wait(retryAfter > backoff ? retryAfter : backoff);
            }
            else
            {
                _logger.Warn("Artist NFO lookup failed: host='{0}' {1}", host, reason);
            }
        }

        return Lookup.Failed;
    }
}

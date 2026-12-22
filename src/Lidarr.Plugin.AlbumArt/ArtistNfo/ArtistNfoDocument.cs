using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NzbDrone.Core.Plugins.AlbumArt.ArtistNfo;

internal sealed record ArtistNfoAlbum(string Title, string? Year);

internal sealed record ArtistNfoDocument
{
    public required string Title { get; init; }
    public required string MusicBrainzId { get; init; }
    public string Biography { get; init; } = string.Empty;
    public string? DateAdded { get; init; }
    public string? Formed { get; init; }
    public string? Ended { get; init; }
    public int RuntimeMinutes { get; init; }
    public string? Country { get; init; }
    public IReadOnlyList<string> Genres { get; init; } = [];
    public IReadOnlyList<string> Styles { get; init; } = [];
    public string? AudioDbId { get; init; }
    public string? PosterPath { get; init; }
    public string? FanartPath { get; init; }
    public IReadOnlyList<ArtistNfoAlbum> Albums { get; init; } = [];

    /// <summary>Writes the Jellyfin layout: UTF-8 with a BOM, LF line endings.</summary>
    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        using (var xml = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(true),
            Indent = true,
            NewLineChars = "\n"
        }))
        {
            xml.WriteStartDocument(true);
            xml.WriteStartElement("artist");
            Write(xml, "biography", Biography);
            Write(xml, "outline", Biography);
            Write(xml, "lockdata", "false");
            WriteOptional(xml, "dateadded", DateAdded);
            Write(xml, "title", Title);
            WriteOptional(xml, "year", Formed?[..4]);
            WriteOptional(xml, "formed", Formed);
            WriteOptional(xml, "enddate", Ended);
            Write(xml, "runtime", XmlConvert.ToString(RuntimeMinutes));
            WriteOptional(xml, "country", Country);
            foreach (var genre in Genres)
            {
                Write(xml, "genre", genre);
            }

            foreach (var style in Styles)
            {
                Write(xml, "style", style);
            }

            WriteOptional(xml, "audiodbartistid", AudioDbId);
            Write(xml, "musicbrainzartistid", MusicBrainzId);
            xml.WriteStartElement("art");
            WriteOptional(xml, "poster", PosterPath);
            WriteOptional(xml, "fanart", FanartPath);
            xml.WriteEndElement();
            WriteOptional(xml, "disbanded", Ended);
            foreach (var album in Albums)
            {
                xml.WriteStartElement("album");
                Write(xml, "title", album.Title);
                WriteOptional(xml, "year", album.Year);
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }

        return stream.ToArray();
    }

    /// <summary>
    /// True only for the short file Lidarr's Kodi export writes. Anything with
    /// an unknown element is treated as someone else's file.
    /// </summary>
    public static bool IsLidarrExport(string path)
    {
        try
        {
            var root = XDocument.Load(path).Root;
            return root is not null &&
                   root.Name.LocalName == "artist" &&
                   root.Element("name") is not null &&
                   root.Element("musicbrainzartistid") is not null &&
                   root.Elements().All(element => element.Name.LocalName is
                       "name" or "rating" or "musicbrainzartistid" or "biography" or "outline");
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static void WriteOptional(XmlWriter xml, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Write(xml, name, value);
        }
    }

    private static void Write(XmlWriter xml, string name, string value)
    {
        xml.WriteElementString(name, Clean(value));
    }

    private static string Clean(string value)
    {
        var text = value.ReplaceLineEndings("\n").Trim();
        var clean = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            if (XmlConvert.IsXmlChar(text[index]))
            {
                clean.Append(text[index]);
            }
            else if (index + 1 < text.Length &&
                     XmlConvert.IsXmlSurrogatePair(text[index + 1], text[index]))
            {
                clean.Append(text[index]).Append(text[++index]);
            }
        }

        return clean.ToString();
    }
}

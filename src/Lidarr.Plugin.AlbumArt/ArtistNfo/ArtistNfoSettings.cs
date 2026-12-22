using FluentValidation;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.ThingiProvider;
using NzbDrone.Core.Validation;

namespace NzbDrone.Core.Plugins.AlbumArt.ArtistNfo;

public sealed class ArtistNfoSettings : IProviderConfig
{
    private static readonly ArtistNfoSettingsValidator Validator = new();

    [FieldDefinition(0, Label = "Scan interval (minutes)", Type = FieldType.Number, HelpText = "How often to look for artists without an artist.nfo. Minimum 60; defaults to 1440 (24 hours).")]
    public int ScanIntervalMinutes { get; set; } = 1440;

    [FieldDefinition(1, Label = "Replace Lidarr's short files", Type = FieldType.Checkbox, HelpText = "Replace artist.nfo files written by Lidarr's Kodi export with the full version. The old file is kept as artist.nfo.bak. No other existing file is ever replaced.")]
    public bool ReplaceLidarrFiles { get; set; }

    [FieldDefinition(2, Label = "Add missing backdrops", Type = FieldType.Checkbox, HelpText = "Save Lidarr's fanart as backdrop.jpg when the artist folder has no backdrop or fanart image.")]
    public bool CreateBackdrop { get; set; }

    [FieldDefinition(3, Label = "Preview only", Type = FieldType.Checkbox, HelpText = "List the artists that would get a file in the log, without online lookups or writing anything.")]
    public bool DryRun { get; set; }

    [FieldDefinition(4, Label = "Artwork path mapping", Type = FieldType.Textbox, Advanced = true, HelpText = "Optional LidarrPath=OtherPath, such as /Music=/volume1/Music, for the image paths written inside the file.")]
    public string ArtPathMapping { get; set; } = string.Empty;

    public NzbDroneValidationResult Validate()
    {
        return new NzbDroneValidationResult(Validator.Validate(this));
    }

    internal string MapArtPath(string path)
    {
        var separator = ArtPathMapping?.IndexOf('=') ?? -1;
        if (separator <= 0)
        {
            return path;
        }

        var from = ArtPathMapping![..separator].Trim().TrimEnd('/', '\\');
        var to = ArtPathMapping[(separator + 1)..].Trim().TrimEnd('/', '\\');
        return path.StartsWith(from, StringComparison.Ordinal) &&
               path.Length > from.Length &&
               path[from.Length] is '/' or '\\'
            ? to + path[from.Length..]
            : path;
    }
}

public sealed class ArtistNfoSettingsValidator : AbstractValidator<ArtistNfoSettings>
{
    public ArtistNfoSettingsValidator()
    {
        RuleFor(settings => settings.ScanIntervalMinutes)
            .GreaterThanOrEqualTo(60)
            .WithMessage("Scan interval must be at least 60 minutes.");
        RuleFor(settings => settings.ArtPathMapping)
            .Must(value =>
            {
                var parts = value.Split('=');
                return parts.Length == 2 && parts.All(part => part.Trim().Length > 1);
            })
            .When(settings => !string.IsNullOrWhiteSpace(settings.ArtPathMapping))
            .WithMessage("Artwork path mapping must look like /Music=/volume1/Music.");
    }
}

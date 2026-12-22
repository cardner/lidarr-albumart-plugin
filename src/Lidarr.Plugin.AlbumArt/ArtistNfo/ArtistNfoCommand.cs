using NzbDrone.Core.Messaging.Commands;

namespace NzbDrone.Core.Plugins.AlbumArt.ArtistNfo;

public sealed class ArtistNfoCommand : Command
{
    private string _resultMessage = string.Empty;

    public ArtistNfoCommand()
    {
        SendUpdatesToClient = true;
    }

    public int? ArtistId { get; set; }

    public string ResultMessage
    {
        get => _resultMessage;
        set => _resultMessage = value;
    }

    public override string CompletionMessage => _resultMessage;

    // Lookups are rate limited, so an import waits for a running scan.
    public override bool IsTypeExclusive => true;

    // A run for one imported artist must not postpone the scheduled scan.
    public override bool UpdateScheduledTask => ArtistId is null;
}

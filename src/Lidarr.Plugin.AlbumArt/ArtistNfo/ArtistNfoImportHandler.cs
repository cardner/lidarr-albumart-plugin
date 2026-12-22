using NLog;
using NzbDrone.Core.Extras.Metadata;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;

namespace NzbDrone.Core.Plugins.AlbumArt.ArtistNfo;

/// <summary>Queues a run for the imported artist so lookups never delay the import.</summary>
public sealed class ArtistNfoImportHandler : IHandle<AlbumImportedEvent>
{
    private readonly Lazy<IMetadataFactory> _metadataFactory;
    private readonly Lazy<IManageCommandQueue> _commandQueue;
    private readonly Logger _logger;

    public ArtistNfoImportHandler(
        Lazy<IMetadataFactory> metadataFactory,
        Lazy<IManageCommandQueue> commandQueue,
        Logger logger)
    {
        _metadataFactory = metadataFactory;
        _commandQueue = commandQueue;
        _logger = logger;
    }

    public void Handle(AlbumImportedEvent message)
    {
        try
        {
            if (message.Artist is { Id: > 0 } artist &&
                _metadataFactory.Value.All().Any(definition =>
                    definition.Enable && definition.Settings is ArtistNfoSettings))
            {
                _commandQueue.Value.Push(
                    new ArtistNfoCommand { ArtistId = artist.Id },
                    CommandPriority.Low);
            }
        }
        catch (Exception exception)
        {
            _logger.Warn(exception, "Artist NFO could not be queued; the album import itself is unaffected.");
        }
    }
}

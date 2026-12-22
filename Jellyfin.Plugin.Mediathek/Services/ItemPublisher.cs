using Jellyfin.Plugin.Mediathek.Channel;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Turns Mediathek entries into real Jellyfin items, so that every client can play them.</summary>
public class ItemPublisher
{
    private readonly IChannelManager _channels;
    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly MediathekStore _store;
    private readonly ILogger<ItemPublisher> _logger;
    private readonly SemaphoreSlim _lock = new(1);

    /// <summary>Initializes a new instance of the <see cref="ItemPublisher"/> class.</summary>
    /// <param name="channels">Channel manager.</param>
    /// <param name="library">Library manager.</param>
    /// <param name="paths">Application paths.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="logger">Logger.</param>
    public ItemPublisher(IChannelManager channels, ILibraryManager library, IApplicationPaths paths, MediathekStore store, ILogger<ItemPublisher> logger)
    {
        _channels = channels;
        _library = library;
        _paths = paths;
        _store = store;
        _logger = logger;
    }

    /// <summary>Gets the Jellyfin id of the channel.</summary>
    public Guid ChannelId => _library.GetNewItemId("Channel " + MediathekChannel.ChannelName, typeof(MediaBrowser.Controller.Channels.Channel));

    /// <summary>Publishes entries in the folder of recent results.</summary>
    /// <param name="items">The entries.</param>
    /// <param name="folders">Folders found along with them.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Jellyfin item ids by entry key or folder id.</returns>
    public async Task<IReadOnlyDictionary<string, Guid>> PublishAsync(IReadOnlyCollection<MediathekItem> items, IReadOnlyCollection<FoundFolder> folders, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _store.AddRecent(items, folders);
            var channelId = ChannelId;
            DropListings(channelId);
            await _channels.GetChannelsInternalAsync(new MediaBrowser.Model.Channels.ChannelQuery()).ConfigureAwait(false);

            var root = await ListAsync(channelId, Guid.Empty).ConfigureAwait(false);
            var folder = root.FirstOrDefault(i => i.ExternalId == MediathekChannel.RecentFolder)
                ?? throw new InvalidOperationException("Mediathek-Kanal ist nicht verfügbar.");
            var published = await ListAsync(channelId, folder.Id).ConfigureAwait(false);

            var wanted = items.Select(i => i.Key).Concat(folders.Select(f => f.Id)).ToHashSet(StringComparer.Ordinal);
            return published
                .Select(i => (Key: i is Folder ? i.ExternalId : MediathekChannel.KeyOf(i.ExternalId), i.Id))
                .Where(i => i.Key is not null && wanted.Contains(i.Key))
                .ToDictionary(i => i.Key!, i => i.Id, StringComparer.Ordinal);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Opens one folder, so that Jellyfin creates its items.</summary>
    /// <param name="folder">Folder id of the channel.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task OpenAsync(string folder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var channelId = ChannelId;
        var known = _library.GetItemList(new InternalItemsQuery { ChannelIds = [channelId], ExternalId = folder }).FirstOrDefault(i => i is Folder && i.ExternalId == folder)
            ?? throw new InvalidOperationException("Ordner ist nicht angelegt.");
        await ListAsync(channelId, known.Id).ConfigureAwait(false);
    }

    /// <summary>Opens folders like a visitor would, so that their content is ready when one comes.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        var channelId = ChannelId;
        await _channels.GetChannelsInternalAsync(new MediaBrowser.Model.Channels.ChannelQuery()).ConfigureAwait(false);
        var root = await ListAsync(channelId, Guid.Empty).ConfigureAwait(false);
        var folders = root.Where(f => f.ExternalId != Shelves.Letters && f.ExternalId != Shelves.Recent).ToList();
        if (folders.Find(f => f.ExternalId == Shelves.Channels) is { } channels)
        {
            folders.Remove(channels);
            folders.AddRange(await ListAsync(channelId, channels.Id).ConfigureAwait(false));
        }

        foreach (var folder in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ListAsync(channelId, folder.Id).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<BaseItem>> ListAsync(Guid channelId, Guid folderId)
    {
        var query = new InternalItemsQuery { ChannelIds = [channelId], ParentId = folderId };
        return (await _channels.GetChannelItemsInternal(query, new Progress<double>(), CancellationToken.None).ConfigureAwait(false)).Items;
    }

    /// <summary>The cache key already invalidates old listings; this only keeps their files from piling up.</summary>
    private void DropListings(Guid channelId)
    {
        try
        {
            var folder = Path.Combine(_paths.CachePath, "channels", channelId.ToString("N"));
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Alte Kanal-Listen nicht gelöscht");
        }
    }
}

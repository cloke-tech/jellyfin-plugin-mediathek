using System.Globalization;
using Jellyfin.Plugin.Mediathek.Channel;
using Jellyfin.Plugin.Mediathek.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Mediathek;

/// <summary>Plugin settings.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the server folder downloads are written to.</summary>
    public string DownloadPath { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether only administrators may download to the server.</summary>
    public bool ServerDownloadAdminOnly { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Jellyfin's own search also searches the Mediatheken.</summary>
    public bool EnableNativeSearch { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the details page in the web client gets a button to save programmes without logo and bars.</summary>
    public bool EnableSaveButton { get; set; } = true;

    /// <summary>Gets or sets the highest resolution that is preselected for playback.</summary>
    public int PreferredMaxHeight { get; set; } = 2160;

    /// <summary>Gets or sets the number of parallel downloads.</summary>
    public int ParallelDownloads { get; set; } = 2;

    /// <summary>Gets or sets saved searches shown as channel folders, one per line.</summary>
    public string SavedSearches { get; set; } = "Tatort\nTerra X\nDas Traumschiff";

    /// <summary>Gets or sets the broadcasters shown as channel folders, one per line.</summary>
    public string BrowseChannels { get; set; } = "ARD\nZDF\nARTE.DE\n3Sat\nPHOENIX\nKiKA\nBR\nHR\nMDR\nNDR\nRBB\nSWR\nWDR\nORF\nSRF";

    /// <summary>Splits a multi-line setting.</summary>
    /// <param name="value">The setting.</param>
    /// <returns>The non-empty lines.</returns>
    public static string[] Lines(string? value)
        => (value ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>The plugin.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>Initializes a new instance of the <see cref="Plugin"/> class.</summary>
    /// <param name="applicationPaths">Application paths.</param>
    /// <param name="xmlSerializer">XML serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>Gets the running instance.</summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>Gets the current settings.</summary>
    public static PluginConfiguration Config => Instance?.Configuration ?? new PluginConfiguration();

    /// <inheritdoc />
    public override string Name => "Mediathek";

    /// <inheritdoc />
    public override string Description => "Öffentlich-rechtliche Mediatheken durchsuchen, streamen und herunterladen (bis 4K).";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("5b0f3b55-4b0c-4a53-9d0e-6f1b0f6c2d7a");

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = "Mediathek",
            DisplayName = "Mediathek",
            EnableInMainMenu = true,
            MenuIcon = "live_tv",
            EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Web.config.html", GetType().Namespace)
        }
    ];
}

/// <summary>Registers the plugin services.</summary>
public class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<MediathekStore>();
        serviceCollection.AddSingleton<MediathekClient>();
        serviceCollection.AddSingleton<UhdIndex>();
        serviceCollection.AddSingleton<StreamResolver>();
        serviceCollection.AddSingleton<Vocabulary>();
        serviceCollection.AddSingleton<SearchService>();
        serviceCollection.AddSingleton<Archive>();
        serviceCollection.AddSingleton<ItemPublisher>();
        serviceCollection.AddSingleton<TileMaker>();
        serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, Api.WebClientFilter>();
        serviceCollection.AddSingleton<IChannel, MediathekChannel>();
        serviceCollection.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(o => o.Filters.Add<Api.VersionsFilter>());
        serviceCollection.AddSingleton<DownloadService>();
        serviceCollection.AddHostedService(p => p.GetRequiredService<DownloadService>());
    }
}

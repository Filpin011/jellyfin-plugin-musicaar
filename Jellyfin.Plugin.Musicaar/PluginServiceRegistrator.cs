using System;
using Jellyfin.Plugin.Musicaar.Accounts;
using Jellyfin.Plugin.Musicaar.Api;
using Jellyfin.Plugin.Musicaar.Channels;
using Jellyfin.Plugin.Musicaar.Discovery;
using Jellyfin.Plugin.Musicaar.Library;
using Jellyfin.Plugin.Musicaar.MediaSources;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Musicaar;

/// <summary>
/// Registers the plugin's services in Jellyfin's container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient(MusicaarClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        serviceCollection.AddSingleton<MusicaarClient>();
        serviceCollection.AddSingleton<BackupStore>();
        serviceCollection.AddSingleton<LibrarySync>();
        serviceCollection.AddSingleton<TrackUsage>();
        serviceCollection.AddSingleton<IChannel, MusicaarChannel>();

        // audio .strm items only play through our source (Jellyfin 12.4 serves the .strm file itself otherwise)
        MusicaarMediaSourceManager.Decorate(serviceCollection);

        // searching a library also brings in Musicaar music (items search: MusicaarSearchProvider; artist search: this filter)
        serviceCollection.AddSingleton<IDiscoveryIndexer, JellyfinDiscoveryIndexer>();
        serviceCollection.AddSingleton<SearchDiscovery>();
        serviceCollection.AddSingleton<ArtistSearchFilter>();
        serviceCollection.Configure<MvcOptions>(o => o.Filters.AddService<ArtistSearchFilter>());
        serviceCollection.AddSingleton<ArtistDiscovery>();
        serviceCollection.AddSingleton<ArtistPageFilter>();
        serviceCollection.Configure<MvcOptions>(o => o.Filters.AddService<ArtistPageFilter>());

        // /Items/{id}/File and /Download serve the audio (not the .strm text); lyrics fall back to Musicaar
        serviceCollection.AddSingleton<MusicaarItemFileFilter>();
        serviceCollection.Configure<MvcOptions>(o => o.Filters.AddService<MusicaarItemFileFilter>());

        // per-user Musicaar accounts: two-way playlist sync (PlaylistSyncTask and the accounts controller are found by the type scan)
        serviceCollection.AddSingleton<AccountLinks>();
        serviceCollection.AddSingleton<IJellyfinPlaylists, JellyfinPlaylists>();
        serviceCollection.AddSingleton<PlaylistSync>();

        // the scheduled task, the metadata and media source providers and the controller are found by Jellyfin's type scan
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MergeVersions
{
    public class MergeVersionsManager : IDisposable
    {
        private readonly ILibraryManager _libraryManager;
        private readonly Timer _timer;
        private readonly ILogger<MergeVersionsManager> _logger; // TODO logging
        private readonly SessionInfo _session;
        private readonly IFileSystem _fileSystem;

        public MergeVersionsManager(
            ILibraryManager libraryManager,
            ILogger<MergeVersionsManager> logger,
            IFileSystem fileSystem
        )
        {
            _libraryManager = libraryManager;
            _logger = logger;
            _fileSystem = fileSystem;
            _timer = new Timer(_ => OnTimerElapsed(), null, Timeout.Infinite, Timeout.Infinite);
        }

        // ksullivan86 fork (jellyfin-10.11): every loop below runs one item at a
        // time. Upstream's movie loops used Parallel.ForEach with an async lambda,
        // which returns at the first await: the scheduled task reported "done"
        // while merges still ran, and many writes to the library database ran at
        // once with a shared, unguarded counter. Cancellation is honoured between
        // items, so stopping the task in the dashboard stops it.
        public async Task MergeMoviesAsync(IProgress<double> progress, CancellationToken cancellationToken = default)
        {
            _logger.LogInformation("Scanning for repeated movies");

            var duplicateMovies = GetMoviesFromLibrary()
                .GroupBy(x => x.ProviderIds["Tmdb"])
                .Where(group => group.Count() > 1 &&
                group.Any(movie => movie.PrimaryVersionId == null &&
                                    !movie.LinkedAlternateVersions.Any()))
                .ToList();

            _logger.LogInformation("Found {Count} groups of repeated movies", duplicateMovies.Count);

            var current = 0;
            foreach (var m in duplicateMovies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var first = m.First();
                _logger.LogInformation("Merging {Name} ({Year})", first.Name, first.ProductionYear);
                await MergeVersions(m.Select(e => e.Id).ToList()).ConfigureAwait(false);
                progress?.Report(++current / (double)duplicateMovies.Count * 100);
            }
            progress?.Report(100);
        }

        public async Task SplitMoviesAsync(IProgress<double> progress, CancellationToken cancellationToken = default)
        {
            var movies = GetMoviesFromLibrary();
            var current = 0;
            foreach (var m in movies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogInformation("Splitting {Name} ({Year})", m.Name, m.ProductionYear);
                await DeleteAlternateSources(m.Id).ConfigureAwait(false);
                progress?.Report(++current / (double)movies.Count * 100);
            }
            progress?.Report(100);
        }

        public async Task MergeEpisodesAsync(IProgress<double> progress, CancellationToken cancellationToken = default)
        {
            _logger.LogInformation("Scanning for repeated episodes");

            var episodes = GetEpisodesFromLibrary();
            var duplicateEpisodes = episodes
                .GroupBy(GetEpisodeMergeKey, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1 &&
                                group.Any(episode => episode.PrimaryVersionId == null &&
                                                     !episode.LinkedAlternateVersions.Any()))
                .ToList();

            _logger.LogInformation(
                "Found {EpisodeCount} episodes and {GroupCount} groups of repeated episodes",
                episodes.Count,
                duplicateEpisodes.Count);

            var current = 0;
            foreach (var e in duplicateEpisodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var first = e.First();
                _logger.LogInformation("Merging {Series} S{Season}E{Episode}", first.SeriesName, first.ParentIndexNumber, first.IndexNumber);
                await MergeVersions(e.Select(x => x.Id).ToList()).ConfigureAwait(false);
                progress?.Report(++current / (double)duplicateEpisodes.Count * 100);
            }
            progress?.Report(100);
        }

        public async Task SplitEpisodesAsync(IProgress<double> progress, CancellationToken cancellationToken = default)
        {
            var episodes = GetEpisodesFromLibrary();
            var current = 0;

            foreach (var e in episodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogInformation("Splitting {Episode} ({Series})", e.IndexNumber, e.SeriesName);
                await DeleteAlternateSources(e.Id).ConfigureAwait(false);
                progress?.Report(++current / (double)episodes.Count * 100);
            }
            progress?.Report(100);
        }

        // Which episodes are copies of one another. Backported from upstream
        // #114 (master, Jellyfin 12 line): season and episode numbers first, so
        // copies whose files carry different episode titles still merge; then a
        // provider id; then upstream's old title key. Changed here: upstream keys
        // the show by its NAME, which would merge two different shows that share
        // a name (a remake and its original). This fork keys the show by its own
        // provider id, falling back to its name and first-aired year.
        internal static string GetEpisodeMergeKey(Episode episode)
        {
            var series = GetSeriesKey(episode);

            if (episode.ParentIndexNumber.HasValue && episode.IndexNumber.HasValue)
            {
                return $"number:{series}:{episode.ParentIndexNumber}:{episode.IndexNumber}:{episode.IndexNumberEnd}";
            }

            foreach (var provider in new[] { "Tvdb", "Tmdb", "Imdb" })
            {
                if (episode.ProviderIds.TryGetValue(provider, out var providerId)
                    && !string.IsNullOrWhiteSpace(providerId))
                {
                    return $"provider:{series}:{provider}:{providerId}";
                }
            }

            return $"title:{series}:{episode.SeasonName}:{episode.Name}:{episode.ProductionYear}";
        }

        internal static string GetSeriesKey(Episode episode)
        {
            var ids = episode.Series?.ProviderIds;
            if (ids != null)
            {
                foreach (var provider in new[] { "Tvdb", "Tmdb", "Imdb" })
                {
                    if (ids.TryGetValue(provider, out var id) && !string.IsNullOrWhiteSpace(id))
                    {
                        return $"{provider}={id}";
                    }
                }
            }

            return $"name={episode.SeriesName}|{episode.Series?.ProductionYear}";
        }

        private List<Movie> GetMoviesFromLibrary()
        {
            return _libraryManager
                    .GetItemList(
                        new InternalItemsQuery
                        {
                            IncludeItemTypes = [BaseItemKind.Movie],
                            IsVirtualItem = false,
                            Recursive = true,
                        }
                )
                .Select(m => m as Movie)
                .Where(m => m.ProviderIds.ContainsKey("Tmdb"))
                .Where(IsEligible)
                .ToList();
        }

        private List<Episode> GetEpisodesFromLibrary()
        {
            return _libraryManager
                .GetItemList(
                    new InternalItemsQuery
                    {
                        IncludeItemTypes = [BaseItemKind.Episode],
                        IsVirtualItem = false,
                        Recursive = true,
                    }
                )
                .Select(m => m as Episode)
                .Where(IsEligible)
                .ToList();
        }

        private async Task MergeVersions(List<Guid> ids)
        {
            var items = ids.Select(i => _libraryManager.GetItemById<BaseItem>(i, null))
                .OfType<Video>()
                .OrderBy(i => i.Id)
                .ToList();

            if (items.Count < 2)
            {
                return;
            }

            var primaryVersion = items.FirstOrDefault(i =>
                i.MediaSourceCount > 1 && string.IsNullOrEmpty(i.PrimaryVersionId)
            );
            if (primaryVersion is null)
            {
                primaryVersion = items
                    .OrderBy(i =>
                    {
                        if (i.Video3DFormat.HasValue || i.VideoType != VideoType.VideoFile)
                        {
                            return 1;
                        }

                        return 0;
                    })
                    .ThenByDescending(i => i.GetDefaultVideoStream()?.Width ?? 0)
                    .First();
            }

            var alternateVersionsOfPrimary = primaryVersion
                .LinkedAlternateVersions.Where(l => items.Any(i => i.Path == l.Path))
                .ToList();

            var alternateVersionsChanged = false;
            foreach (var item in items.Where(i =>
                !i.Id.Equals(primaryVersion.Id) &&
                !alternateVersionsOfPrimary.Any(l => l.ItemId == i.Id)))
            {
                item.SetPrimaryVersionId(
                    primaryVersion.Id.ToString("N", CultureInfo.InvariantCulture)
                );

                await item.UpdateToRepositoryAsync(
                        ItemUpdateType.MetadataEdit,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);

                // TODO: due to check in foreach it can't be an alternate version yet?
                AddToAlternateVersionsIfNotPresent(alternateVersionsOfPrimary,
                                                new LinkedChild { Path = item.Path,
                                                                  ItemId = item.Id });

                foreach (var linkedItem in item.LinkedAlternateVersions)
                {
                    AddToAlternateVersionsIfNotPresent(alternateVersionsOfPrimary,
                                                    linkedItem);
                }

                if (item.LinkedAlternateVersions.Length > 0)
                {
                    item.LinkedAlternateVersions = [];
                    await item.UpdateToRepositoryAsync(
                            ItemUpdateType.MetadataEdit,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
                alternateVersionsChanged = true;
            }

            if (alternateVersionsChanged)
            {
                primaryVersion.LinkedAlternateVersions = alternateVersionsOfPrimary.ToArray();
                await primaryVersion
                    .UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        private async Task DeleteAlternateSources(Guid itemId)
        {
            var item = _libraryManager.GetItemById<Video>(itemId);
            if (item is null)
            {
                return;
            }

            if (item.LinkedAlternateVersions.Length == 0 && item.PrimaryVersionId != null)
            {
                item = _libraryManager.GetItemById<Video>(Guid.Parse(item.PrimaryVersionId));
            }

            if (item is null)
            {
                return;
            }

            foreach (var link in item.GetLinkedAlternateVersions())
            {
                link.SetPrimaryVersionId(null);
                link.LinkedAlternateVersions = [];

                await link.UpdateToRepositoryAsync(
                        ItemUpdateType.MetadataEdit,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }

            item.LinkedAlternateVersions = [];
            item.SetPrimaryVersionId(null);
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None)
                .ConfigureAwait(false);
        }

        private bool IsEligible(BaseItem item)
        {
            if (IsInInactiveLibrary(item) || IsInExcludedLibrary(item))
            {
                return false;
            }
            return true;
        }

        private bool IsInExcludedLibrary(BaseItem item)
        {
           return Plugin.Instance.PluginConfiguration.LocationsExcluded != null
                  && Plugin.Instance.PluginConfiguration.LocationsExcluded
                    .Any(s => _fileSystem.ContainsSubPath(s, item.Path));
        }

        private bool IsInInactiveLibrary(BaseItem item)
        {
            if (item is not Movie)
            {
                return false;
            }

            var parentPath = item.DisplayParent?.Path;
            if (string.IsNullOrWhiteSpace(parentPath))
            {
                return false;
            }

            var virtualFolders = _libraryManager.GetVirtualFolders();

            return !virtualFolders
                .SelectMany(vf => vf.Locations ?? Array.Empty<string>())
                .Any(libPath => string.Equals(libPath, parentPath, StringComparison.OrdinalIgnoreCase) ||
                                _fileSystem.ContainsSubPath(libPath, parentPath));
        }
        private void AddToAlternateVersionsIfNotPresent(List<LinkedChild> alternateVersions,
                                                        LinkedChild newVersion)
        {
            if (!alternateVersions.Any(
                i => string.Equals(i.Path,
                                newVersion.Path,
                                StringComparison.OrdinalIgnoreCase
                            )))
            {
                alternateVersions.Add(newVersion);
            }
        }

        private void OnTimerElapsed() { }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer?.Dispose();
                _session?.DisposeAsync();
            }
        }
    }
}

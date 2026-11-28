using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Plugin.Tidal;
using TidalSharp.Exceptions;

namespace NzbDrone.Core.Indexers.Tidal
{
    public class TidalParser : IParseIndexerResponse
    {
        private static readonly AsyncLocal<bool> LastPageHasMore = new();
        private readonly Logger _logger;

        internal static bool HasMorePages => LastPageHasMore.Value;

        public TidalIndexerSettings Settings { get; set; }

        public TidalParser()
        {
            _logger = NzbDroneLogger.GetLogger(this);
        }

        public IList<ReleaseInfo> ParseResponse(IndexerResponse response)
        {
            LastPageHasMore.Value = false;
            var torrentInfos = new List<ReleaseInfo>();
            var content = new HttpResponse<TidalSearchResponse>(response.HttpResponse).Content;

            if (string.IsNullOrWhiteSpace(content))
            {
                return torrentInfos;
            }

            try
            {
                var json = JObject.Parse(content);

                if (json["albums"] != null || json["tracks"] != null)
                {
                    ParseSearchResponse(json.ToObject<TidalSearchResponse>(), torrentInfos);
                }
                else if (json["items"] != null)
                {
                    ParseArtistAlbumsResponse(json.ToObject<TidalSearchResponse.Albums>(), torrentInfos);
                }
                else if (json["id"] != null && json["title"] != null)
                {
                    // Direct album lookup by Tidal metadata ID — accept directly and normalize names if needed
                    var album = json.ToObject<TidalSearchResponse.Album>();
                    if (album != null)
                    {
                        var criteria = TidalRequestGenerator.Criteria;
                        var pool = AddToSearchPool(new[] { album });
                        var artistOverride = TidalMetadataMatcher.GetArtistOverrideIfNeeded(criteria, album);
                        string albumOverride = null;

                        if (criteria is AlbumSearchCriteria albumCriteria)
                        {
                            var isDoubleASide = albumCriteria.AlbumTitle?.Contains(" / ", StringComparison.Ordinal) == true;
                            var combinedAdded = TidalReleaseBuilder.TryAddCombinedSplitAlbumReleases(
                                criteria, albumCriteria, pool, Settings, torrentInfos, _logger);

                            if (!combinedAdded && (!isDoubleASide || TidalMetadataMatcher.MatchAlbumTitles(new[] { albumCriteria.AlbumTitle }, album.Title)))
                            {
                                albumOverride = TidalMetadataMatcher.GetAlbumOverrideIfNeeded(albumCriteria.AlbumTitle, album.Title);
                            }
                        }

                        torrentInfos.AddRange(TidalReleaseBuilder.ProcessAlbumResult(album, Settings, artistOverride, albumOverride));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, $"Failed to parse Tidal response from {response.HttpRequest?.Url}");
                return Array.Empty<ReleaseInfo>();
            }

            return torrentInfos
                .GroupBy(r => r.Guid)
                .Select(g => g.First())
                .OrderByDescending(o => o.Size)
                .ToArray();
        }

        private void ParseArtistAlbumsResponse(TidalSearchResponse.Albums albumsResponse, List<ReleaseInfo> torrentInfos)
        {
            var rawCount = albumsResponse?.Items?.Length ?? 0;
            var hasMore = albumsResponse != null &&
                          rawCount > 0 &&
                          albumsResponse.Offset + rawCount < albumsResponse.TotalNumberOfItems;

            var allAlbums = (albumsResponse?.Items ?? Array.Empty<TidalSearchResponse.Album>())
                .Where(a => a != null)
                .GroupBy(a => a.Id)
                .Select(g => g.First())
                .ToArray();

            if (allAlbums.Length == 0)
            {
                LastPageHasMore.Value = false;
                return;
            }

            var criteria = TidalRequestGenerator.Criteria;
            var strategy = (TidalSearchStrategy)(Settings?.SearchStrategy ?? 0);

            if (criteria is AlbumSearchCriteria albumCriteria)
            {
                var pool = AddToSearchPool(allAlbums);
                var candidateTitles = TidalMetadataMatcher.GetCandidateAlbumTitles(criteria);
                var matchedAny = false;
                var isDoubleASide = albumCriteria.AlbumTitle?.Contains(" / ", StringComparison.Ordinal) == true;
                var combinedAdded = TidalReleaseBuilder.TryAddCombinedSplitAlbumReleases(
                    criteria, albumCriteria, pool, Settings, torrentInfos, _logger);

                foreach (var tidalAlbum in allAlbums)
                {
                    var titleMatch = candidateTitles.Count > 0 && TidalMetadataMatcher.MatchAlbumTitles(candidateTitles, tidalAlbum.Title, _logger);
                    var metadataMatch = !titleMatch ? TidalMetadataMatcher.MatchAlbumByMetadata(criteria, tidalAlbum, _logger) : null;

                    if (titleMatch || metadataMatch != null)
                    {
                        matchedAny = true;
                    }

                    if (strategy == TidalSearchStrategy.Comprehensive || titleMatch || metadataMatch != null)
                    {
                        var artistOverride = TidalMetadataMatcher.GetArtistOverrideIfNeeded(criteria, tidalAlbum);
                        string albumOverride = null;
                        if (metadataMatch != null)
                        {
                            albumOverride = TidalMetadataMatcher.GetAlbumOverrideIfNeeded(metadataMatch.Title, tidalAlbum.Title);
                        }
                        else if (titleMatch && !combinedAdded && (!isDoubleASide || tidalAlbum.Title?.Contains(" / ", StringComparison.Ordinal) == true))
                        {
                            albumOverride = TidalMetadataMatcher.GetAlbumOverrideIfNeeded(albumCriteria.AlbumTitle, tidalAlbum.Title);
                        }

                        torrentInfos.AddRange(TidalReleaseBuilder.ProcessAlbumResult(tidalAlbum, Settings, artistOverride, albumOverride));
                    }
                }

                LastPageHasMore.Value = hasMore && !(matchedAny && strategy != TidalSearchStrategy.Comprehensive);
                return;
            }

            LastPageHasMore.Value = hasMore;
            foreach (var tidalAlbum in allAlbums)
            {
                var artistOverride = TidalMetadataMatcher.GetArtistOverrideIfNeeded(criteria, tidalAlbum);
                var metadataMatch = TidalMetadataMatcher.MatchAlbumByMetadata(criteria, tidalAlbum, _logger);
                var albumOverride = metadataMatch != null
                    ? TidalMetadataMatcher.GetAlbumOverrideIfNeeded(metadataMatch.Title, tidalAlbum.Title)
                    : null;

                torrentInfos.AddRange(TidalReleaseBuilder.ProcessAlbumResult(tidalAlbum, Settings, artistOverride, albumOverride));
            }
        }

        private void ParseSearchResponse(TidalSearchResponse jsonResponse, List<ReleaseInfo> torrentInfos)
        {
            if (jsonResponse == null)
            {
                return;
            }

            var criteria = TidalRequestGenerator.Criteria;
            if (criteria == null || string.IsNullOrEmpty(criteria.ArtistQuery))
            {
                _logger.Error("Tidal parser is operating on a request that had no artist defined.");
                return;
            }

            var allAlbums = (jsonResponse.AlbumResults?.Items ?? Array.Empty<TidalSearchResponse.Album>())
                .Where(a => a != null)
                .GroupBy(a => a.Id)
                .Select(g => g.First())
                .ToArray();

            var strategy = (TidalSearchStrategy)(Settings?.SearchStrategy ?? 0);
            var candidateArtists = TidalMetadataMatcher.GetCandidateArtistNames(criteria);
            var candidateAlbums = TidalMetadataMatcher.GetCandidateAlbumTitles(criteria);
            var albumCriteria = criteria as AlbumSearchCriteria;

            _logger.Trace($"Tidal search '{criteria.Artist.Name}' (album: {albumCriteria?.AlbumTitle ?? "(none)"}): {allAlbums.Length} albums fetched, strategy: {strategy}");

            var matchedEntries = new List<(TidalSearchResponse.Album Album, Album MetadataMatch, bool IsVerifiedMatch)>();

            if (strategy == TidalSearchStrategy.Comprehensive)
            {
                foreach (var album in allAlbums)
                {
                    var isArtistMatch = TidalMetadataMatcher.MatchArtistNames(candidateArtists, album);
                    var metadataMatch = isArtistMatch ? TidalMetadataMatcher.MatchAlbumByMetadata(criteria, album, _logger) : null;
                    matchedEntries.Add((album, metadataMatch, isArtistMatch));
                }
            }
            else if (albumCriteria != null)
            {
                foreach (var album in allAlbums)
                {
                    if (!TidalMetadataMatcher.MatchArtistNames(candidateArtists, album))
                    {
                        continue;
                    }

                    if (TidalMetadataMatcher.MatchAlbumTitles(candidateAlbums, album.Title, _logger))
                    {
                        matchedEntries.Add((album, null, true));
                    }
                    else
                    {
                        var metadataMatch = TidalMetadataMatcher.MatchAlbumByMetadata(criteria, album, _logger);
                        if (metadataMatch != null)
                        {
                            matchedEntries.Add((album, metadataMatch, true));
                        }
                    }
                }
            }
            else
            {
                foreach (var album in allAlbums)
                {
                    if (TidalMetadataMatcher.MatchArtistNames(candidateArtists, album))
                    {
                        var metadataMatch = TidalMetadataMatcher.MatchAlbumByMetadata(criteria, album, _logger);
                        matchedEntries.Add((album, metadataMatch, true));
                    }
                }
            }

            if (matchedEntries.Count == 0 && strategy != TidalSearchStrategy.Comprehensive)
            {
                var artistMatched = allAlbums.Where(a => TidalMetadataMatcher.MatchArtistNames(candidateArtists, a)).Take(50).ToArray();
                if (artistMatched.Length > 0)
                {
                    _logger.Trace($"No exact album matches found, falling back to {artistMatched.Length} artist-matched albums");
                    foreach (var album in artistMatched)
                    {
                        matchedEntries.Add((album, null, false));
                    }
                }
                else
                {
                    _logger.Trace("No artist or album matches found, falling back to top 15 raw results");
                    foreach (var album in allAlbums.Take(15))
                    {
                        matchedEntries.Add((album, null, false));
                    }
                }
            }

            var artistMatchedForPool = allAlbums.Where(a => TidalMetadataMatcher.MatchArtistNames(candidateArtists, a)).ToArray();
            var pool = AddToSearchPool(artistMatchedForPool);
            var isDoubleASide = albumCriteria?.AlbumTitle?.Contains(" / ", StringComparison.Ordinal) == true;
            var combinedAdded = albumCriteria != null &&
                                TidalReleaseBuilder.TryAddCombinedSplitAlbumReleases(
                                    criteria,
                                    albumCriteria,
                                    pool,
                                    Settings,
                                    torrentInfos,
                                    _logger);

            foreach (var entry in matchedEntries)
            {
                string artistOverride = null;
                string albumOverride = null;

                if (entry.IsVerifiedMatch)
                {
                    artistOverride = TidalMetadataMatcher.GetArtistOverrideIfNeeded(criteria, entry.Album);
                    if (entry.MetadataMatch != null)
                    {
                        albumOverride = TidalMetadataMatcher.GetAlbumOverrideIfNeeded(entry.MetadataMatch.Title, entry.Album.Title);
                    }
                    else if (!combinedAdded &&
                             albumCriteria != null &&
                             (!isDoubleASide || entry.Album.Title?.Contains(" / ", StringComparison.Ordinal) == true) &&
                             TidalMetadataMatcher.MatchAlbumTitles(candidateAlbums, entry.Album.Title))
                    {
                        albumOverride = TidalMetadataMatcher.GetAlbumOverrideIfNeeded(albumCriteria.AlbumTitle, entry.Album.Title);
                    }
                }

                torrentInfos.AddRange(TidalReleaseBuilder.ProcessAlbumResult(entry.Album, Settings, artistOverride, albumOverride));
            }

            var processedAlbumIds = new HashSet<string>(matchedEntries.Select(e => e.Album.Id), StringComparer.Ordinal);
            var trackLimit = strategy == TidalSearchStrategy.Comprehensive ? 300 : 10;
            var trackItems = jsonResponse.TrackResults?.Items ?? Array.Empty<TidalSearchResponse.Track>();

            foreach (var track in trackItems.Take(trackLimit))
            {
                if (track?.Album?.Id != null && processedAlbumIds.Add(track.Album.Id))
                {
                    var processTrackTask = ProcessTrackAlbumResultAsync(track, strategy, candidateArtists, candidateAlbums);
                    processTrackTask.Wait();
                    if (processTrackTask.Result != null)
                    {
                        torrentInfos.AddRange(processTrackTask.Result);
                    }
                }
            }

            // Re-check combined split album releases in case TrackResults added a missing single
            if (!combinedAdded && albumCriteria != null && isDoubleASide)
            {
                var updatedPool = TidalRequestGenerator.SearchAlbums?.ToArray() ?? pool;
                TidalReleaseBuilder.TryAddCombinedSplitAlbumReleases(
                    criteria, albumCriteria, updatedPool, Settings, torrentInfos, _logger);
            }
        }

        private static TidalSearchResponse.Album[] AddToSearchPool(IEnumerable<TidalSearchResponse.Album> albums)
        {
            var pool = TidalRequestGenerator.SearchAlbums;
            if (pool == null)
            {
                return albums.Where(a => a != null).GroupBy(a => a.Id).Select(g => g.First()).ToArray();
            }

            lock (pool)
            {
                var existingIds = new HashSet<string>(pool.Select(a => a.Id), StringComparer.Ordinal);
                foreach (var album in albums)
                {
                    if (album?.Id != null && existingIds.Add(album.Id))
                    {
                        pool.Add(album);
                    }
                }

                return pool.ToArray();
            }
        }

        private async Task<IEnumerable<ReleaseInfo>> ProcessTrackAlbumResultAsync(
            TidalSearchResponse.Track result,
            TidalSearchStrategy strategy,
            List<string> candidateArtists,
            List<string> candidateAlbums)
        {
            try
            {
                var album = (await TidalAPI.Instance.Client.API.GetAlbum(result.Album.Id)).ToObject<TidalSearchResponse.Album>();
                var criteria = TidalRequestGenerator.Criteria;

                string artistOverride = null;
                string albumOverride = null;

                if (strategy != TidalSearchStrategy.Comprehensive && criteria != null)
                {
                    if (!TidalMetadataMatcher.MatchArtistNames(candidateArtists, album))
                    {
                        return null;
                    }

                    artistOverride = TidalMetadataMatcher.GetArtistOverrideIfNeeded(criteria, album);
                    AddToSearchPool(new[] { album });

                    if (criteria is AlbumSearchCriteria albumCriteria)
                    {
                        var titleMatch = TidalMetadataMatcher.MatchAlbumTitles(candidateAlbums, album.Title, _logger);
                        var metadataMatch = !titleMatch ? TidalMetadataMatcher.MatchAlbumByMetadata(criteria, album, _logger) : null;

                        if (!titleMatch && metadataMatch == null)
                        {
                            return null;
                        }

                        var isDoubleASide = albumCriteria.AlbumTitle?.Contains(" / ", StringComparison.Ordinal) == true;
                        if (metadataMatch != null)
                        {
                            albumOverride = TidalMetadataMatcher.GetAlbumOverrideIfNeeded(metadataMatch.Title, album.Title);
                        }
                        else if (!isDoubleASide || album.Title?.Contains(" / ", StringComparison.Ordinal) == true)
                        {
                            albumOverride = TidalMetadataMatcher.GetAlbumOverrideIfNeeded(albumCriteria.AlbumTitle, album.Title);
                        }
                    }
                }

                return TidalReleaseBuilder.ProcessAlbumResult(album, Settings, artistOverride, albumOverride);
            }
            catch (ResourceNotFoundException)
            {
                return null;
            }
        }
    }
}

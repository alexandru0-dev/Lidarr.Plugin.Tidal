using System;
using System.Collections.Generic;
using System.Threading;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;
using NzbDrone.Plugin.Tidal;

namespace NzbDrone.Core.Indexers.Tidal
{
    public class TidalRequestGenerator : IIndexerRequestGenerator
    {
        private const int ArtistAlbumsPageSize = 100;
        private const int DefaultArtistAlbumsMaxPages = 5;
        private const int SearchMaxPages = 1;

        private static readonly AsyncLocal<SearchCriteriaBase> SearchCriteria = new();
        private static readonly AsyncLocal<List<TidalSearchResponse.Album>> AccumulatedAlbums = new();

        public static SearchCriteriaBase Criteria => SearchCriteria.Value;
        internal static List<TidalSearchResponse.Album> SearchAlbums => AccumulatedAlbums.Value;

        public TidalIndexerSettings Settings { get; set; }
        public Logger Logger { get; set; }

        public virtual IndexerPageableRequestChain GetRecentRequests()
        {
            SearchCriteria.Value = new AlbumSearchCriteria
            {
                Artist = new Artist { Name = "Korn" },
                AlbumTitle = "Follow the Leader"
            };

            var pageableRequests = new IndexerPageableRequestChain();
            pageableRequests.Add(GetRequests("Korn Follow the Leader"));

            return pageableRequests;
        }

        public IndexerPageableRequestChain GetSearchRequests(AlbumSearchCriteria searchCriteria)
        {
            SearchCriteria.Value = searchCriteria;
            AccumulatedAlbums.Value = new List<TidalSearchResponse.Album>();

            var chain = new IndexerPageableRequestChain();
            var aggregateAll = searchCriteria.InteractiveSearch ||
                               (TidalSearchStrategy)(Settings?.SearchStrategy ?? 0) == TidalSearchStrategy.Comprehensive;

            var tidalAlbumIds = TidalMetadataLinkExtractor.CollectTidalAlbumIds(searchCriteria);
            var tidalArtistIds = TidalMetadataLinkExtractor.CollectTidalArtistIds(searchCriteria);
            var (includeAlbums, includeEpsAndSingles) = TidalMetadataLinkExtractor.DetermineArtistAlbumFilters(searchCriteria);
            var alternateQueries = TidalMetadataLinkExtractor.CollectAlternateScriptQueries(searchCriteria, searchCriteria.AlbumQuery);

            if (aggregateAll)
            {
                chain.AddTier();
                foreach (var albumId in tidalAlbumIds)
                {
                    Logger?.Debug($"Using Tidal album metadata link ID: {albumId}");
                    chain.Add(GetAlbumRequests(albumId));
                }

                foreach (var artistId in tidalArtistIds)
                {
                    Logger?.Debug($"Using Tidal artist metadata link ID: {artistId}");
                    AddArtistRequests(chain, artistId, includeAlbums, includeEpsAndSingles);
                }

                chain.Add(GetRequests($"{searchCriteria.ArtistQuery} {searchCriteria.AlbumQuery}"));

                foreach (var query in alternateQueries)
                {
                    Logger?.Debug($"Adding alternate-script Tidal search: {query}");
                    chain.Add(GetRequests(query));
                }

                return chain;
            }

            if (tidalAlbumIds.Count > 0)
            {
                chain.AddTier();
                foreach (var albumId in tidalAlbumIds)
                {
                    Logger?.Debug($"Using Tidal album metadata link ID: {albumId}");
                    chain.Add(GetAlbumRequests(albumId));
                }
            }

            if (tidalArtistIds.Count > 0)
            {
                chain.AddTier();
                foreach (var artistId in tidalArtistIds)
                {
                    Logger?.Debug($"Using Tidal artist metadata link ID: {artistId}");
                    AddArtistRequests(chain, artistId, includeAlbums, includeEpsAndSingles);
                }
            }

            chain.AddTier(GetRequests($"{searchCriteria.ArtistQuery} {searchCriteria.AlbumQuery}"));

            if (alternateQueries.Count > 0)
            {
                chain.AddTier();
                foreach (var query in alternateQueries)
                {
                    Logger?.Debug($"Adding alternate-script Tidal search fallback: {query}");
                    chain.Add(GetRequests(query));
                }
            }

            return chain;
        }

        public IndexerPageableRequestChain GetSearchRequests(ArtistSearchCriteria searchCriteria)
        {
            SearchCriteria.Value = searchCriteria;
            AccumulatedAlbums.Value = new List<TidalSearchResponse.Album>();

            var chain = new IndexerPageableRequestChain();
            var aggregateAll = searchCriteria.InteractiveSearch ||
                               (TidalSearchStrategy)(Settings?.SearchStrategy ?? 0) == TidalSearchStrategy.Comprehensive;

            var tidalArtistIds = TidalMetadataLinkExtractor.CollectTidalArtistIds(searchCriteria);
            var alternateQueries = TidalMetadataLinkExtractor.CollectAlternateScriptQueries(searchCriteria, null);

            if (aggregateAll)
            {
                chain.AddTier();
                foreach (var artistId in tidalArtistIds)
                {
                    Logger?.Debug($"Using Tidal artist metadata link ID: {artistId}");
                    AddArtistRequests(chain, artistId, includeAlbums: true, includeEpsAndSingles: true);
                }

                chain.Add(GetRequests(searchCriteria.ArtistQuery));

                foreach (var query in alternateQueries)
                {
                    Logger?.Debug($"Adding alternate-script Tidal artist search: {query}");
                    chain.Add(GetRequests(query));
                }

                return chain;
            }

            if (tidalArtistIds.Count > 0)
            {
                chain.AddTier();
                foreach (var artistId in tidalArtistIds)
                {
                    Logger?.Debug($"Using Tidal artist metadata link ID: {artistId}");
                    AddArtistRequests(chain, artistId, includeAlbums: true, includeEpsAndSingles: true);
                }
            }

            chain.AddTier(GetRequests(searchCriteria.ArtistQuery));

            if (alternateQueries.Count > 0)
            {
                chain.AddTier();
                foreach (var query in alternateQueries)
                {
                    Logger?.Debug($"Adding alternate-script Tidal artist search fallback: {query}");
                    chain.Add(GetRequests(query));
                }
            }

            return chain;
        }

        private void AddArtistRequests(IndexerPageableRequestChain chain, string artistId, bool includeAlbums, bool includeEpsAndSingles)
        {
            if (includeAlbums)
            {
                chain.Add(GetArtistAlbumsRequests(artistId));
            }

            if (includeEpsAndSingles)
            {
                chain.Add(GetArtistEpsAndSinglesRequests(artistId));
            }
        }

        private int GetArtistAlbumsMaxPages() => Math.Clamp(Settings?.MaxArtistAlbumPages ?? DefaultArtistAlbumsMaxPages, 1, 10);

        private static void EnsureValidToken()
        {
            var client = TidalAPI.Instance?.Client;
            if (client?.ActiveUser == null)
            {
                return;
            }

            if (DateTime.UtcNow > client.ActiveUser.ExpirationDate)
            {
                if (client.ActiveUser.ExpirationDate == DateTime.MinValue)
                {
                    client.ForceRefreshToken().Wait();
                }
                else
                {
                    client.IsLoggedIn().Wait();
                }
            }
        }

        private static IndexerRequest CreateAuthorizedRequest(string method, Dictionary<string, string> data = null)
        {
            var url = TidalAPI.Instance!.GetAPIUrl(method, data);
            var req = new IndexerRequest(url, HttpAccept.Json);
            req.HttpRequest.Method = System.Net.Http.HttpMethod.Get;
            req.HttpRequest.Headers.Add("Authorization", $"{TidalAPI.Instance.Client.ActiveUser.TokenType} {TidalAPI.Instance.Client.ActiveUser.AccessToken}");
            return req;
        }

        private IEnumerable<IndexerRequest> GetAlbumRequests(string albumId)
        {
            EnsureValidToken();
            yield return CreateAuthorizedRequest($"albums/{albumId}");
        }

        private IEnumerable<IndexerRequest> GetArtistAlbumsRequests(string artistId)
        {
            EnsureValidToken();

            var maxPages = GetArtistAlbumsMaxPages();
            for (var page = 0; page < maxPages; page++)
            {
                var data = new Dictionary<string, string>
                {
                    ["limit"] = $"{ArtistAlbumsPageSize}",
                    ["offset"] = $"{page * ArtistAlbumsPageSize}",
                };

                yield return CreateAuthorizedRequest($"artists/{artistId}/albums", data);
            }
        }

        private IEnumerable<IndexerRequest> GetArtistEpsAndSinglesRequests(string artistId)
        {
            EnsureValidToken();

            var maxPages = GetArtistAlbumsMaxPages();
            for (var page = 0; page < maxPages; page++)
            {
                var data = new Dictionary<string, string>
                {
                    ["filter"] = "EPSANDSINGLES",
                    ["limit"] = $"{ArtistAlbumsPageSize}",
                    ["offset"] = $"{page * ArtistAlbumsPageSize}",
                };

                yield return CreateAuthorizedRequest($"artists/{artistId}/albums", data);
            }
        }

        private IEnumerable<IndexerRequest> GetRequests(string searchParameters)
        {
            EnsureValidToken();

            var pageSize = (TidalSearchStrategy)(Settings?.SearchStrategy ?? 0) switch
            {
                TidalSearchStrategy.Fast => 100,
                TidalSearchStrategy.Comprehensive => 300,
                _ => 100
            };

            for (var page = 0; page < SearchMaxPages; page++)
            {
                var data = new Dictionary<string, string>
                {
                    ["query"] = searchParameters,
                    ["limit"] = $"{pageSize}",
                    ["types"] = "albums,tracks",
                    ["offset"] = $"{page * pageSize}",
                };

                yield return CreateAuthorizedRequest("search", data);
            }
        }
    }
}

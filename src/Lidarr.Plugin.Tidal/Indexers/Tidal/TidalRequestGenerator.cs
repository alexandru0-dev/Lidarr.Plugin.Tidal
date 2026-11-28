using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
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
        private const int ArtistAlbumsMaxPages = 3;
        private const int SearchMaxPages = 1;

        private static readonly Regex TidalUrlRegex = new Regex(
            @"(?:https?://)?(?:(?:listen|www)\.)?tidal\.com/(?:browse/)?(?<type>artist|album)/(?<id>\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Share full search criteria with TidalParser across async/parallel requests
        private static readonly AsyncLocal<SearchCriteriaBase> SearchCriteria = new();

        public static SearchCriteriaBase Criteria => SearchCriteria.Value;

        public TidalIndexerSettings Settings { get; set; }
        public Logger Logger { get; set; }

        public virtual IndexerPageableRequestChain GetRecentRequests()
        {
            // Lidarr's Indexer dialog "test" button runs GetRecentRequests and expects at least one result for the test to pass.
            // This plugin doesn't support RSS-style "recent" data, so this dummy implementation is just to satisfy the test.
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

            var chain = new IndexerPageableRequestChain();

            // Tier 1: Direct Tidal album metadata links (most exact)
            var tidalAlbumIds = CollectTidalAlbumIds(searchCriteria);
            if (tidalAlbumIds.Count > 0)
            {
                chain.AddTier();
                foreach (var albumId in tidalAlbumIds)
                {
                    Logger?.Debug($"Using Tidal album metadata link ID: {albumId}");
                    chain.Add(GetAlbumRequests(albumId));
                }
            }

            // Tier 2: Tidal artist metadata links (single or multiple artists from artist/albums/tracks)
            var tidalArtistIds = CollectTidalArtistIds(searchCriteria);
            if (tidalArtistIds.Count > 0)
            {
                chain.AddTier();
                foreach (var artistId in tidalArtistIds)
                {
                    Logger?.Debug($"Using Tidal artist metadata link ID: {artistId}");
                    chain.Add(GetArtistAlbumsRequests(artistId));
                    chain.Add(GetArtistEpsAndSinglesRequests(artistId));
                }
            }

            // Tier 3: Global text search fallback
            chain.AddTier(GetRequests($"{searchCriteria.ArtistQuery} {searchCriteria.AlbumQuery}"));

            return chain;
        }

        public IndexerPageableRequestChain GetSearchRequests(ArtistSearchCriteria searchCriteria)
        {
            SearchCriteria.Value = searchCriteria;

            var chain = new IndexerPageableRequestChain();

            // Tier 1: Tidal artist metadata links
            var tidalArtistIds = CollectTidalArtistIds(searchCriteria);
            if (tidalArtistIds.Count > 0)
            {
                chain.AddTier();
                foreach (var artistId in tidalArtistIds)
                {
                    Logger?.Debug($"Using Tidal artist metadata link ID: {artistId}");
                    chain.Add(GetArtistAlbumsRequests(artistId));
                    chain.Add(GetArtistEpsAndSinglesRequests(artistId));
                }
            }

            // Tier 2: Global text search fallback
            chain.AddTier(GetRequests(searchCriteria.ArtistQuery));

            return chain;
        }

        private static List<string> CollectTidalAlbumIds(SearchCriteriaBase searchCriteria)
        {
            var links = searchCriteria.Albums?
                .Where(a => a?.Links != null)
                .SelectMany(a => a.Links);

            return ExtractTidalIds(links, "album").ToList();
        }

        private static List<string> CollectTidalArtistIds(SearchCriteriaBase searchCriteria)
        {
            var allLinks = new List<Links>();

            if (searchCriteria.Artist?.Metadata?.Value?.Links != null)
            {
                allLinks.AddRange(searchCriteria.Artist.Metadata.Value.Links);
            }

            if (searchCriteria.Albums != null)
            {
                foreach (var album in searchCriteria.Albums)
                {
                    if (album == null)
                    {
                        continue;
                    }

                    if (album.Links != null)
                    {
                        allLinks.AddRange(album.Links);
                    }

                    if (album.ArtistMetadata?.Value?.Links != null)
                    {
                        allLinks.AddRange(album.ArtistMetadata.Value.Links);
                    }

                    if (album.Artist?.Value?.Metadata?.Value?.Links != null)
                    {
                        allLinks.AddRange(album.Artist.Value.Metadata.Value.Links);
                    }
                }
            }

            if (searchCriteria.Tracks != null)
            {
                foreach (var track in searchCriteria.Tracks)
                {
                    if (track == null)
                    {
                        continue;
                    }

                    if (track.ArtistMetadata?.Value?.Links != null)
                    {
                        allLinks.AddRange(track.ArtistMetadata.Value.Links);
                    }

                    if (track.Artist?.Value?.Metadata?.Value?.Links != null)
                    {
                        allLinks.AddRange(track.Artist.Value.Metadata.Value.Links);
                    }
                }
            }

            return ExtractTidalIds(allLinks, "artist").ToList();
        }

        private static IEnumerable<string> ExtractTidalIds(IEnumerable<Links> links, string expectedType)
        {
            if (links == null)
            {
                yield break;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var link in links)
            {
                if (string.IsNullOrWhiteSpace(link?.Url))
                {
                    continue;
                }

                if (!string.Equals(link.Name, "tidal", StringComparison.OrdinalIgnoreCase) &&
                    !link.Url.Contains("tidal.com", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var match = TidalUrlRegex.Match(link.Url);
                if (!match.Success)
                {
                    continue;
                }

                var type = match.Groups["type"].Value;
                var id = match.Groups["id"].Value;
                if (string.Equals(type, expectedType, StringComparison.OrdinalIgnoreCase) && seen.Add(id))
                {
                    yield return id;
                }
            }
        }

        private static void EnsureValidToken()
        {
            var client = TidalAPI.Instance?.Client;
            if (client?.ActiveUser == null)
            {
                return;
            }

            if (DateTime.UtcNow > client.ActiveUser.ExpirationDate)
            {
                // ensure we always have an accurate expiration date
                if (client.ActiveUser.ExpirationDate == DateTime.MinValue)
                {
                    client.ForceRefreshToken().Wait();
                }
                else
                {
                    client.IsLoggedIn().Wait(); // calls an internal function which handles refreshes if needed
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

            for (var page = 0; page < ArtistAlbumsMaxPages; page++)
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

            for (var page = 0; page < ArtistAlbumsMaxPages; page++)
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

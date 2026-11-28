using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Plugin.Tidal;
using TidalSharp.Data;
using TidalSharp.Exceptions;

namespace NzbDrone.Core.Indexers.Tidal
{
    public class TidalParser : IParseIndexerResponse
    {
        private static readonly Regex BeginningThe = new Regex(@"^the\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex StandardizeSingleQuotes = new Regex(@"[\u0060\u00B4\u2018\u2019]", RegexOptions.Compiled);
        private static readonly Regex RepeatingSpaces = new Regex(@"\s{2,}", RegexOptions.Compiled);
        private static readonly Regex TrailingBrackets = new Regex(@"\s*[\(\[{].*[\)\]}]\s*$", RegexOptions.Compiled);
        private readonly Logger _logger;

        public TidalIndexerSettings Settings { get; set; }

        public TidalParser()
        {
            _logger = NzbDroneLogger.GetLogger(this);
        }

        private static string NormalizeForMatch(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return "";
            }

            // Strip leading "The "
            text = BeginningThe.Replace(text, "");

            // Standardize single quotes
            text = StandardizeSingleQuotes.Replace(text, "'");

            // Collapse repeating spaces
            text = RepeatingSpaces.Replace(text, " ").Trim();

            // Remove accents
            text = text.RemoveAccent();

            // Strip trailing disambiguators (brackets/parentheses)
            text = TrailingBrackets.Replace(text, "");

            // Lowercase
            return text.ToLowerInvariant();
        }

        public IList<ReleaseInfo> ParseResponse(IndexerResponse response)
        {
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
                    // Direct album lookup by Tidal metadata ID — accept directly
                    var album = json.ToObject<TidalSearchResponse.Album>();
                    if (album != null)
                    {
                        torrentInfos.AddRange(ProcessAlbumResult(album));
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
            var allAlbums = (albumsResponse?.Items ?? Array.Empty<TidalSearchResponse.Album>())
                .Where(a => a != null)
                .GroupBy(a => a.Id)
                .Select(g => g.First())
                .ToArray();

            if (allAlbums.Length == 0)
            {
                return;
            }

            var criteria = TidalRequestGenerator.Criteria;
            var strategy = (TidalSearchStrategy)(Settings?.SearchStrategy ?? 0);

            IEnumerable<TidalSearchResponse.Album> matchedAlbums = allAlbums;
            if (strategy != TidalSearchStrategy.Comprehensive && criteria is AlbumSearchCriteria albumCriteria && !string.IsNullOrEmpty(albumCriteria.AlbumTitle))
            {
                // Artist was already matched by exact Tidal ID; filter discography to the requested album.
                // Returning empty when nothing matches lets Lidarr advance to the global search fallback tier.
                matchedAlbums = allAlbums.Where(a => MatchAlbum(albumCriteria.AlbumTitle, a.Title));
            }

            foreach (var album in matchedAlbums)
            {
                torrentInfos.AddRange(ProcessAlbumResult(album));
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

            // Deduplicate Tidal results
            var allAlbums = (jsonResponse.AlbumResults?.Items ?? Array.Empty<TidalSearchResponse.Album>())
                .Where(a => a != null)
                .GroupBy(a => a.Id)
                .Select(g => g.First())
                .ToArray();

            var strategy = (TidalSearchStrategy)(Settings?.SearchStrategy ?? 0);

            var searchArtist = criteria.Artist.Name;
            string searchAlbumTitle = null;
            if (criteria is AlbumSearchCriteria albumCriteria)
            {
                searchAlbumTitle = albumCriteria.AlbumTitle;
            }

            _logger.Trace($"Tidal search '{searchArtist}' (album: {searchAlbumTitle ?? "(none)"}): {allAlbums.Length} albums fetched, strategy: {strategy}");

            IEnumerable<TidalSearchResponse.Album> matchedAlbums;
            if (strategy == TidalSearchStrategy.Comprehensive)
            {
                matchedAlbums = allAlbums;
            }
            else if (searchAlbumTitle != null)
            {
                matchedAlbums = allAlbums.Where(a =>
                    MatchArtist(searchArtist, a)
                    && MatchAlbum(searchAlbumTitle, a.Title));
            }
            else
            {
                matchedAlbums = allAlbums.Where(a => MatchArtist(searchArtist, a));
            }

            // Fast mode: if there are zero good matches, hand over the top 50 raw results
            var matchedArray = matchedAlbums.ToArray();
            if (matchedArray.Length == 0 && strategy != TidalSearchStrategy.Comprehensive)
            {
                _logger.Trace("No matches found, falling back to top 50 raw results");
                matchedArray = allAlbums.Take(50).ToArray();
            }

            foreach (var album in matchedArray)
            {
                torrentInfos.AddRange(ProcessAlbumResult(album));
            }

            var processedAlbumIds = new HashSet<string>(matchedArray.Select(a => a.Id), StringComparer.Ordinal);
            var trackLimit = strategy == TidalSearchStrategy.Comprehensive ? 300 : 10;
            var trackItems = jsonResponse.TrackResults?.Items ?? Array.Empty<TidalSearchResponse.Track>();

            foreach (var track in trackItems.Take(trackLimit))
            {
                if (track?.Album?.Id != null && processedAlbumIds.Add(track.Album.Id))
                {
                    var processTrackTask = ProcessTrackAlbumResultAsync(track, strategy);
                    processTrackTask.Wait();
                    if (processTrackTask.Result != null)
                    {
                        torrentInfos.AddRange(processTrackTask.Result);
                    }
                }
            }
        }

        // Returns true if *any of the artists* of an album are a match for the search artist
        private bool MatchArtist(string searchArtist, TidalSearchResponse.Album album)
        {
            if (album?.Artists == null || album.Artists.Length == 0)
            {
                return false;
            }

            var normalizedSearch = NormalizeForMatch(searchArtist);
            return album.Artists.Any(a =>
                NormalizeForMatch(a?.Name).FuzzyMatch(normalizedSearch) >= 0.7);
        }

        // Returns true if the album title string is a >= 70% fuzzy match
        private bool MatchAlbum(string searchAlbum, string tidalTitle)
        {
            var score = NormalizeForMatch(searchAlbum).FuzzyMatch(NormalizeForMatch(tidalTitle));

            if (score >= 0.7)
            {
                _logger.Trace($"Album match: {tidalTitle} (score {score:P2})");
                return true;
            }

            _logger.Trace($"Album mismatch: {tidalTitle} (score {score:P2})");
            return false;
        }

        private IEnumerable<ReleaseInfo> ProcessAlbumResult(TidalSearchResponse.Album result)
        {
            if (result == null)
            {
                return Enumerable.Empty<ReleaseInfo>();
            }

            // determine available audio qualities
            List<AudioQuality> qualityList = new() { AudioQuality.LOW, AudioQuality.HIGH };

            var tags = result.MediaMetadata?.Tags;
            if (tags != null)
            {
                if (tags.Contains("HIRES_LOSSLESS"))
                {
                    qualityList.Add(AudioQuality.LOSSLESS);
                    qualityList.Add(AudioQuality.HI_RES_LOSSLESS);
                }
                else if (tags.Contains("LOSSLESS"))
                {
                    qualityList.Add(AudioQuality.LOSSLESS);
                }
            }

            return qualityList.Select(q => ToReleaseInfo(result, q));
        }

        private async Task<IEnumerable<ReleaseInfo>> ProcessTrackAlbumResultAsync(TidalSearchResponse.Track result, TidalSearchStrategy strategy)
        {
            try
            {
                var album = (await TidalAPI.Instance.Client.API.GetAlbum(result.Album.Id)).ToObject<TidalSearchResponse.Album>();

                if (strategy != TidalSearchStrategy.Comprehensive)
                {
                    var criteria = TidalRequestGenerator.Criteria;
                    if (criteria != null)
                    {
                        if (!MatchArtist(criteria.Artist.Name, album))
                        {
                            return null;
                        }

                        if (criteria is AlbumSearchCriteria albumCriteria && !MatchAlbum(albumCriteria.AlbumTitle, album.Title))
                        {
                            return null;
                        }
                    }
                }

                return ProcessAlbumResult(album);
            }
            catch (ResourceNotFoundException)
            {
                return null;
            }
        }

        private static ReleaseInfo ToReleaseInfo(TidalSearchResponse.Album x, AudioQuality bitrate)
        {
            var publishDate = DateTime.UtcNow;
            var year = 0;
            if (DateTime.TryParse(x.ReleaseDate, out var digitalReleaseDate))
            {
                publishDate = digitalReleaseDate;
                year = publishDate.Year;
            }
            else if (DateTime.TryParse(x.StreamStartDate, out var startStreamDate))
            {
                publishDate = startStreamDate;
                year = publishDate.Year;
            }

            var artistName = x.Artists?.FirstOrDefault()?.Name ?? "Unknown Artist";
            var url = x.Url;

            var result = new ReleaseInfo
            {
                Guid = $"Tidal-{x.Id}-{bitrate}",
                Artist = artistName,
                Album = x.Title,
                DownloadUrl = url,
                InfoUrl = url,
                PublishDate = publishDate,
                DownloadProtocol = nameof(TidalDownloadProtocol)
            };

            string format;
            switch (bitrate)
            {
                case AudioQuality.LOW:
                    result.Codec = "AAC";
                    result.Container = "96";
                    format = "AAC (M4A) 96kbps";
                    break;
                case AudioQuality.HIGH:
                    result.Codec = "AAC";
                    result.Container = "320";
                    format = "AAC (M4A) 320kbps";
                    break;
                case AudioQuality.LOSSLESS:
                    result.Codec = "FLAC";
                    result.Container = "Lossless";
                    format = "FLAC (M4A) Lossless";
                    break;
                case AudioQuality.HI_RES_LOSSLESS:
                    result.Codec = "FLAC";
                    result.Container = "24bit Lossless";
                    format = "FLAC (M4A) 24bit Lossless";
                    break;
                default:
                    throw new NotImplementedException();
            }

            // estimated sizing as tidal doesn't provide exact sizes in its api
            var bps = bitrate switch
            {
                AudioQuality.HI_RES_LOSSLESS => 1152000,
                AudioQuality.LOSSLESS => 176400,
                AudioQuality.HIGH => 40000,
                AudioQuality.LOW => 12000,
                _ => 40000
            };
            var size = x.Duration * bps;

            result.Size = size;
            result.Title = $"{artistName} - {x.Title}";

            if (year > 0)
            {
                result.Title += $" ({year})";
            }

            if (x.Explicit)
            {
                result.Title += " [Explicit]";
            }

            result.Title += $" [{format}] [WEB]";

            return result;
        }
    }
}

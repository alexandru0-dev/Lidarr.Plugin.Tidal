using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;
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
        private static readonly AsyncLocal<bool> LastPageHasMore = new();
        private readonly Logger _logger;

        internal static bool HasMorePages => LastPageHasMore.Value;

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
                    // Direct album lookup by Tidal metadata ID — accept directly and normalize names if needed for Lidarr
                    var album = json.ToObject<TidalSearchResponse.Album>();
                    if (album != null)
                    {
                        var criteria = TidalRequestGenerator.Criteria;
                        var artistOverride = GetArtistOverrideIfNeeded(criteria, album);
                        var albumOverride = criteria is AlbumSearchCriteria albumCriteria
                            ? GetAlbumOverrideIfNeeded(albumCriteria.AlbumTitle, album.Title)
                            : null;
                        torrentInfos.AddRange(ProcessAlbumResult(album, artistOverride, albumOverride));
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
                var candidateTitles = GetCandidateAlbumTitles(criteria);
                var matchedAny = false;

                var combinedAdded = TryAddCombinedSplitAlbumReleases(criteria, albumCriteria, allAlbums, torrentInfos);

                foreach (var tidalAlbum in allAlbums)
                {
                    var titleMatch = candidateTitles.Count > 0 && MatchAlbumTitles(candidateTitles, tidalAlbum.Title);
                    var metadataMatch = !titleMatch ? MatchAlbumByMetadata(criteria, tidalAlbum) : null;

                    if (titleMatch || metadataMatch != null)
                    {
                        matchedAny = true;
                    }

                    if (strategy == TidalSearchStrategy.Comprehensive || titleMatch || metadataMatch != null)
                    {
                        var artistOverride = GetArtistOverrideIfNeeded(criteria, tidalAlbum);
                        string albumOverride = null;
                        if (!combinedAdded && (titleMatch || metadataMatch != null))
                        {
                            albumOverride = GetAlbumOverrideIfNeeded(metadataMatch?.Title ?? albumCriteria.AlbumTitle, tidalAlbum.Title);
                        }

                        torrentInfos.AddRange(ProcessAlbumResult(tidalAlbum, artistOverride, albumOverride));
                    }
                }

                // Stop paging early if we already found a matching album in Fast mode
                LastPageHasMore.Value = hasMore && !(matchedAny && strategy != TidalSearchStrategy.Comprehensive);
                return;
            }

            // Artist search: we already matched the exact Tidal artist ID
            LastPageHasMore.Value = hasMore;
            foreach (var tidalAlbum in allAlbums)
            {
                var artistOverride = GetArtistOverrideIfNeeded(criteria, tidalAlbum);
                var metadataMatch = MatchAlbumByMetadata(criteria, tidalAlbum);
                var albumOverride = metadataMatch != null
                    ? GetAlbumOverrideIfNeeded(metadataMatch.Title, tidalAlbum.Title)
                    : null;

                torrentInfos.AddRange(ProcessAlbumResult(tidalAlbum, artistOverride, albumOverride));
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

            var candidateArtists = GetCandidateArtistNames(criteria);
            var candidateAlbums = GetCandidateAlbumTitles(criteria);
            var albumCriteria = criteria as AlbumSearchCriteria;

            _logger.Trace($"Tidal search '{criteria.Artist.Name}' (album: {albumCriteria?.AlbumTitle ?? "(none)"}): {allAlbums.Length} albums fetched, strategy: {strategy}");

            var matchedEntries = new List<(TidalSearchResponse.Album Album, Album MetadataMatch, bool IsVerifiedMatch)>();

            if (strategy == TidalSearchStrategy.Comprehensive)
            {
                foreach (var album in allAlbums)
                {
                    var isArtistMatch = MatchArtistNames(candidateArtists, album);
                    var metadataMatch = isArtistMatch ? MatchAlbumByMetadata(criteria, album) : null;
                    matchedEntries.Add((album, metadataMatch, isArtistMatch));
                }
            }
            else if (albumCriteria != null)
            {
                foreach (var album in allAlbums)
                {
                    if (!MatchArtistNames(candidateArtists, album))
                    {
                        continue;
                    }

                    if (MatchAlbumTitles(candidateAlbums, album.Title))
                    {
                        matchedEntries.Add((album, null, true));
                    }
                    else
                    {
                        var metadataMatch = MatchAlbumByMetadata(criteria, album);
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
                    if (MatchArtistNames(candidateArtists, album))
                    {
                        var metadataMatch = MatchAlbumByMetadata(criteria, album);
                        matchedEntries.Add((album, metadataMatch, true));
                    }
                }
            }

            // Fast mode: if there are zero exact artist+album matches, prefer artist-matched albums
            // before falling back to a small slice of raw results (avoids dumping unrelated artists).
            if (matchedEntries.Count == 0 && strategy != TidalSearchStrategy.Comprehensive)
            {
                var artistMatched = allAlbums.Where(a => MatchArtistNames(candidateArtists, a)).Take(50).ToArray();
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

            var combinedAdded = albumCriteria != null &&
                                TryAddCombinedSplitAlbumReleases(
                                    criteria,
                                    albumCriteria,
                                    allAlbums.Where(a => MatchArtistNames(candidateArtists, a)).ToArray(),
                                    torrentInfos);

            foreach (var entry in matchedEntries)
            {
                string artistOverride = null;
                string albumOverride = null;

                if (entry.IsVerifiedMatch)
                {
                    artistOverride = GetArtistOverrideIfNeeded(criteria, entry.Album);
                    if (entry.MetadataMatch != null)
                    {
                        albumOverride = GetAlbumOverrideIfNeeded(entry.MetadataMatch.Title, entry.Album.Title);
                    }
                    else if (!combinedAdded && albumCriteria != null && MatchAlbumTitles(candidateAlbums, entry.Album.Title))
                    {
                        albumOverride = GetAlbumOverrideIfNeeded(albumCriteria.AlbumTitle, entry.Album.Title);
                    }
                }

                torrentInfos.AddRange(ProcessAlbumResult(entry.Album, artistOverride, albumOverride));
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
        }

        private static List<string> GetCandidateArtistNames(SearchCriteriaBase criteria)
        {
            var names = new List<string>();
            if (criteria?.Artist == null)
            {
                return names;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(criteria.Artist.Name) && seen.Add(criteria.Artist.Name))
            {
                names.Add(criteria.Artist.Name);
            }

            var aliases = criteria.Artist.Metadata?.Value?.Aliases;
            if (aliases != null)
            {
                foreach (var alias in aliases)
                {
                    if (!string.IsNullOrWhiteSpace(alias) && seen.Add(alias))
                    {
                        names.Add(alias);
                    }
                }
            }

            return names;
        }

        private static List<string> GetCandidateAlbumTitles(SearchCriteriaBase criteria)
        {
            var titles = new List<string>();
            if (criteria == null)
            {
                return titles;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddTitle(string title)
            {
                if (string.IsNullOrWhiteSpace(title))
                {
                    return;
                }

                if (seen.Add(title))
                {
                    titles.Add(title);
                }

                // Support double-A-side singles like "IRIS OUT / JANE DOE"
                if (title.Contains(" / ", StringComparison.Ordinal))
                {
                    foreach (var part in title.Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (part.Length >= 3 && seen.Add(part))
                        {
                            titles.Add(part);
                        }
                    }
                }
            }

            if (criteria is AlbumSearchCriteria albumCriteria)
            {
                AddTitle(albumCriteria.AlbumTitle);
            }

            if (criteria.Albums != null)
            {
                foreach (var album in criteria.Albums)
                {
                    if (album == null)
                    {
                        continue;
                    }

                    AddTitle(album.Title);

                    var releases = album.AlbumReleases?.Value;
                    if (releases != null)
                    {
                        foreach (var release in releases)
                        {
                            AddTitle(release?.Title);
                        }
                    }
                }
            }

            return titles;
        }

        private static bool MatchArtistNames(IEnumerable<string> candidateArtists, TidalSearchResponse.Album album)
        {
            if (album?.Artists == null || album.Artists.Length == 0)
            {
                return false;
            }

            var normalizedCandidates = candidateArtists
                .Select(NormalizeForMatch)
                .Where(s => !string.IsNullOrEmpty(s))
                .ToArray();

            if (normalizedCandidates.Length == 0)
            {
                return false;
            }

            foreach (var artist in album.Artists)
            {
                var normalizedTidal = NormalizeForMatch(artist?.Name);
                if (string.IsNullOrEmpty(normalizedTidal))
                {
                    continue;
                }

                if (normalizedCandidates.Any(c => normalizedTidal.FuzzyMatch(c) >= 0.7))
                {
                    return true;
                }
            }

            return false;
        }

        private bool MatchAlbumTitles(IEnumerable<string> candidateTitles, string tidalTitle)
        {
            var normalizedTidal = NormalizeForMatch(tidalTitle);
            if (string.IsNullOrEmpty(normalizedTidal))
            {
                return false;
            }

            foreach (var candidate in candidateTitles)
            {
                var normalizedCandidate = NormalizeForMatch(candidate);
                if (string.IsNullOrEmpty(normalizedCandidate))
                {
                    continue;
                }

                var score = Math.Max(
                    normalizedCandidate.FuzzyMatch(normalizedTidal),
                    normalizedTidal.FuzzyContains(normalizedCandidate));

                if (score >= 0.7)
                {
                    _logger.Trace($"Album match: '{tidalTitle}' ~ '{candidate}' (score {score:P2})");
                    return true;
                }
            }

            _logger.Trace($"Album mismatch: '{tidalTitle}'");
            return false;
        }

        // Script-agnostic match using release date (±2 days) + track count or duration
        private Album MatchAlbumByMetadata(SearchCriteriaBase criteria, TidalSearchResponse.Album tidalAlbum)
        {
            if (criteria?.Albums == null || criteria.Albums.Count == 0 || tidalAlbum == null)
            {
                return null;
            }

            if (!TryParseTidalReleaseDate(tidalAlbum, out var tidalDate))
            {
                return null;
            }

            foreach (var lidarrAlbum in criteria.Albums)
            {
                if (lidarrAlbum == null)
                {
                    continue;
                }

                var candidateDates = new List<DateTime>();
                var candidateTrackCounts = new HashSet<long>();
                var candidateDurationsSeconds = new List<long>();

                if (lidarrAlbum.ReleaseDate.HasValue)
                {
                    candidateDates.Add(lidarrAlbum.ReleaseDate.Value);
                }

                var releases = lidarrAlbum.AlbumReleases?.Value;
                if (releases != null)
                {
                    foreach (var release in releases)
                    {
                        if (release == null)
                        {
                            continue;
                        }

                        if (release.ReleaseDate.HasValue)
                        {
                            candidateDates.Add(release.ReleaseDate.Value);
                        }

                        if (release.TrackCount > 0)
                        {
                            candidateTrackCounts.Add(release.TrackCount);
                        }

                        if (release.Duration > 0)
                        {
                            candidateDurationsSeconds.Add(release.Duration / 1000);
                        }
                    }
                }

                if (criteria.Tracks != null && criteria.Tracks.Count > 0 && criteria.Albums.Count == 1)
                {
                    candidateTrackCounts.Add(criteria.Tracks.Count);
                }

                var dateMatches = candidateDates.Any(d => Math.Abs((tidalDate.Date - d.Date).TotalDays) <= 2);
                if (!dateMatches)
                {
                    continue;
                }

                var trackCountMatches = tidalAlbum.NumberOfTracks > 0 && candidateTrackCounts.Contains(tidalAlbum.NumberOfTracks);
                var durationMatches = tidalAlbum.Duration > 0 && candidateDurationsSeconds.Any(d =>
                    Math.Abs(tidalAlbum.Duration - d) <= Math.Max(15, d * 0.05));

                if (trackCountMatches || durationMatches)
                {
                    _logger.Trace($"Metadata match: Tidal '{tidalAlbum.Title}' ({tidalDate:yyyy-MM-dd}, {tidalAlbum.NumberOfTracks} tracks) -> Lidarr '{lidarrAlbum.Title}'");
                    return lidarrAlbum;
                }
            }

            return null;
        }

        private static bool TryParseTidalReleaseDate(TidalSearchResponse.Album album, out DateTime date)
        {
            if (DateTime.TryParse(album.ReleaseDate, out date))
            {
                return true;
            }

            if (DateTime.TryParse(album.StreamStartDate, out date))
            {
                return true;
            }

            date = default;
            return false;
        }

        private static string GetArtistOverrideIfNeeded(SearchCriteriaBase criteria, TidalSearchResponse.Album album)
        {
            var lidarrArtistName = criteria?.Artist?.Name;
            if (string.IsNullOrWhiteSpace(lidarrArtistName))
            {
                return null;
            }

            var tidalArtistName = album?.Artists?.FirstOrDefault()?.Name;
            if (string.IsNullOrWhiteSpace(tidalArtistName))
            {
                return lidarrArtistName;
            }

            var score = NormalizeForMatch(tidalArtistName).FuzzyMatch(NormalizeForMatch(lidarrArtistName));
            return score >= 0.7 ? null : lidarrArtistName;
        }

        private static string GetAlbumOverrideIfNeeded(string lidarrAlbumTitle, string tidalAlbumTitle)
        {
            if (string.IsNullOrWhiteSpace(lidarrAlbumTitle))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(tidalAlbumTitle))
            {
                return lidarrAlbumTitle;
            }

            var normLidarr = NormalizeForMatch(lidarrAlbumTitle);
            var normTidal = NormalizeForMatch(tidalAlbumTitle);
            var score = Math.Max(normLidarr.FuzzyMatch(normTidal), normTidal.FuzzyContains(normLidarr));
            return score >= 0.7 ? null : lidarrAlbumTitle;
        }

        private bool TryAddCombinedSplitAlbumReleases(
            SearchCriteriaBase criteria,
            AlbumSearchCriteria albumCriteria,
            TidalSearchResponse.Album[] artistAlbums,
            List<ReleaseInfo> torrentInfos)
        {
            if (albumCriteria == null ||
                string.IsNullOrWhiteSpace(albumCriteria.AlbumTitle) ||
                !albumCriteria.AlbumTitle.Contains(" / ", StringComparison.Ordinal) ||
                artistAlbums == null ||
                artistAlbums.Length < 2)
            {
                return false;
            }

            var parts = albumCriteria.AlbumTitle
                .Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => p.Length >= 3)
                .ToArray();

            if (parts.Length < 2)
            {
                return false;
            }

            // If Tidal already has a single album matching the full combined title, no need to synthesize one
            if (artistAlbums.Any(a => MatchAlbumTitles(new[] { albumCriteria.AlbumTitle }, a.Title)))
            {
                return false;
            }

            var selectedAlbums = new List<TidalSearchResponse.Album>();
            var usedIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var part in parts)
            {
                var match = artistAlbums
                    .Where(a => a != null && !usedIds.Contains(a.Id) && MatchAlbumTitles(new[] { part }, a.Title))
                    .OrderByDescending(a => a.MediaMetadata?.Tags?.Contains("HIRES_LOSSLESS") == true ? 2 :
                                            a.MediaMetadata?.Tags?.Contains("LOSSLESS") == true ? 1 : 0)
                    .ThenByDescending(a => a.Duration)
                    .FirstOrDefault();

                if (match == null)
                {
                    return false;
                }

                usedIds.Add(match.Id);
                selectedAlbums.Add(match);
            }

            var commonQualities = new List<AudioQuality> { AudioQuality.LOW, AudioQuality.HIGH };
            var allHiRes = selectedAlbums.All(a => a.MediaMetadata?.Tags?.Contains("HIRES_LOSSLESS") == true);
            var allLossless = selectedAlbums.All(a =>
                a.MediaMetadata?.Tags?.Contains("HIRES_LOSSLESS") == true ||
                a.MediaMetadata?.Tags?.Contains("LOSSLESS") == true);
            var anyMqa = selectedAlbums.Any(a =>
                a.MediaMetadata?.Tags?.Contains("MQA") == true &&
                a.MediaMetadata?.Tags?.Contains("HIRES_LOSSLESS") != true);

            if (allHiRes)
            {
                commonQualities.Add(AudioQuality.LOSSLESS);
                commonQualities.Add(AudioQuality.HI_RES_LOSSLESS);
            }
            else if (allLossless && (!anyMqa || !(Settings?.ExcludeMqa ?? false)))
            {
                commonQualities.Add(AudioQuality.LOSSLESS);
            }

            var artistName = !string.IsNullOrWhiteSpace(criteria?.Artist?.Name)
                ? criteria.Artist.Name
                : (selectedAlbums[0].Artists?.FirstOrDefault()?.Name ?? "Unknown Artist");

            var publishDate = DateTime.UtcNow;
            var year = 0;
            foreach (var a in selectedAlbums)
            {
                if (TryParseTidalReleaseDate(a, out var d))
                {
                    publishDate = d;
                    year = d.Year;
                    break;
                }
            }

            var combinedDownloadUrl = string.Join("|", selectedAlbums.Select(a => a.Url));
            var combinedIds = string.Join("-", selectedAlbums.Select(a => a.Id));
            var totalDuration = selectedAlbums.Sum(a => a.Duration);
            var anyExplicit = selectedAlbums.Any(a => a.Explicit);

            foreach (var bitrate in commonQualities)
            {
                var synthetic = new TidalSearchResponse.Album
                {
                    Id = $"combo-{combinedIds}",
                    Title = albumCriteria.AlbumTitle,
                    Duration = totalDuration,
                    Explicit = anyExplicit,
                    Url = combinedDownloadUrl,
                    ReleaseDate = year > 0 ? publishDate.ToString("yyyy-MM-dd") : null,
                    Artists = selectedAlbums[0].Artists
                };

                var release = ToReleaseInfo(synthetic, bitrate, artistName, albumCriteria.AlbumTitle, anyMqa && bitrate == AudioQuality.LOSSLESS);
                release.InfoUrl = selectedAlbums[0].Url;
                torrentInfos.Add(release);
            }

            _logger.Trace($"Synthesized combined release for '{albumCriteria.AlbumTitle}' from {selectedAlbums.Count} Tidal singles ({combinedIds})");
            return true;
        }

        private IEnumerable<ReleaseInfo> ProcessAlbumResult(TidalSearchResponse.Album result, string artistOverride = null, string albumOverride = null)
        {
            if (result == null)
            {
                return Enumerable.Empty<ReleaseInfo>();
            }

            // determine available audio qualities
            List<AudioQuality> qualityList = new() { AudioQuality.LOW, AudioQuality.HIGH };

            var tags = result.MediaMetadata?.Tags;
            var isMqa = tags != null && tags.Contains("MQA") && !tags.Contains("HIRES_LOSSLESS");
            if (tags != null)
            {
                if (tags.Contains("HIRES_LOSSLESS"))
                {
                    qualityList.Add(AudioQuality.LOSSLESS);
                    qualityList.Add(AudioQuality.HI_RES_LOSSLESS);
                }
                else if (tags.Contains("LOSSLESS"))
                {
                    if (!isMqa || !(Settings?.ExcludeMqa ?? false))
                    {
                        qualityList.Add(AudioQuality.LOSSLESS);
                    }
                }
            }

            return qualityList.Select(q => ToReleaseInfo(result, q, artistOverride, albumOverride, isMqa && q == AudioQuality.LOSSLESS));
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
                    if (!MatchArtistNames(candidateArtists, album))
                    {
                        return null;
                    }

                    artistOverride = GetArtistOverrideIfNeeded(criteria, album);

                    if (criteria is AlbumSearchCriteria albumCriteria)
                    {
                        var titleMatch = MatchAlbumTitles(candidateAlbums, album.Title);
                        var metadataMatch = !titleMatch ? MatchAlbumByMetadata(criteria, album) : null;

                        if (!titleMatch && metadataMatch == null)
                        {
                            return null;
                        }

                        albumOverride = GetAlbumOverrideIfNeeded(metadataMatch?.Title ?? albumCriteria.AlbumTitle, album.Title);
                    }
                }

                return ProcessAlbumResult(album, artistOverride, albumOverride);
            }
            catch (ResourceNotFoundException)
            {
                return null;
            }
        }

        private static ReleaseInfo ToReleaseInfo(TidalSearchResponse.Album x, AudioQuality bitrate, string artistOverride = null, string albumOverride = null, bool isMqa = false)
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

            var artistName = !string.IsNullOrWhiteSpace(artistOverride)
                ? artistOverride
                : (x.Artists?.FirstOrDefault()?.Name ?? "Unknown Artist");
            var albumTitle = !string.IsNullOrWhiteSpace(albumOverride)
                ? albumOverride
                : x.Title;
            var url = x.Url;

            var result = new ReleaseInfo
            {
                Guid = $"Tidal-{x.Id}-{bitrate}",
                Artist = artistName,
                Album = albumTitle,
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
            result.Title = $"{artistName} - {albumTitle}";

            if (year > 0)
            {
                result.Title += $" ({year})";
            }

            if (x.Explicit)
            {
                result.Title += " [Explicit]";
            }

            result.Title += $" [{format}]";

            if (isMqa)
            {
                result.Title += " [MQA]";
            }

            result.Title += " [WEB]";

            return result;
        }
    }
}

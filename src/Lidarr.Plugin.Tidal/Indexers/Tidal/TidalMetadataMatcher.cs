using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;

namespace NzbDrone.Core.Indexers.Tidal
{
    internal static class TidalMetadataMatcher
    {
        private static readonly Regex BeginningThe = new Regex(@"^the\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex StandardizeSingleQuotes = new Regex(@"[\u0060\u00B4\u2018\u2019]", RegexOptions.Compiled);
        private static readonly Regex RepeatingSpaces = new Regex(@"\s{2,}", RegexOptions.Compiled);
        private static readonly Regex TrailingBrackets = new Regex(@"\s*[\(\[{].*[\)\]}]\s*$", RegexOptions.Compiled);

        public static string NormalizeForMatch(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return "";
            }

            text = BeginningThe.Replace(text, "");
            text = StandardizeSingleQuotes.Replace(text, "'");
            text = RepeatingSpaces.Replace(text, " ").Trim();
            text = text.RemoveAccent();
            text = TrailingBrackets.Replace(text, "");

            return text.ToLowerInvariant();
        }

        public static List<string> GetCandidateArtistNames(SearchCriteriaBase criteria)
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

        public static List<string> GetCandidateAlbumTitles(SearchCriteriaBase criteria)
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

        public static bool MatchArtistNames(IEnumerable<string> candidateArtists, TidalSearchResponse.Album album)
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

        public static bool MatchAlbumTitles(IEnumerable<string> candidateTitles, string tidalTitle, Logger logger = null)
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
                    logger?.Trace($"Album match: '{tidalTitle}' ~ '{candidate}' (score {score:P2})");
                    return true;
                }
            }

            logger?.Trace($"Album mismatch: '{tidalTitle}'");
            return false;
        }

        // Script-agnostic match using release date (±2 days) + track count or duration
        public static Album MatchAlbumByMetadata(SearchCriteriaBase criteria, TidalSearchResponse.Album tidalAlbum, Logger logger = null)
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
                    logger?.Trace($"Metadata match: Tidal '{tidalAlbum.Title}' ({tidalDate:yyyy-MM-dd}, {tidalAlbum.NumberOfTracks} tracks) -> Lidarr '{lidarrAlbum.Title}'");
                    return lidarrAlbum;
                }
            }

            return null;
        }

        public static bool TryParseTidalReleaseDate(TidalSearchResponse.Album album, out DateTime date)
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

        public static string GetArtistOverrideIfNeeded(SearchCriteriaBase criteria, TidalSearchResponse.Album album)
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

        public static string GetAlbumOverrideIfNeeded(string lidarrAlbumTitle, string tidalAlbumTitle)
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
    }
}

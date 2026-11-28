using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;

namespace NzbDrone.Core.Indexers.Tidal
{
    internal static class TidalMetadataLinkExtractor
    {
        private const int MaxAliasFallbackQueries = 2;

        private static readonly Regex TidalUrlRegex = new Regex(
            @"(?:https?://)?(?:(?:listen|www)\.)?tidal\.com/(?:browse/)?(?<type>artist|album)/(?<id>\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<string> CollectTidalAlbumIds(SearchCriteriaBase searchCriteria)
        {
            var links = searchCriteria.Albums?
                .Where(a => a?.Links != null)
                .SelectMany(a => a.Links);

            return ExtractTidalIds(links, "album").ToList();
        }

        public static List<string> CollectTidalArtistIds(SearchCriteriaBase searchCriteria)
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

        public static List<string> CollectAlternateScriptQueries(SearchCriteriaBase searchCriteria, string albumQuery)
        {
            var queries = new List<string>();
            var aliases = searchCriteria.Artist?.Metadata?.Value?.Aliases;
            if (aliases == null || aliases.Count == 0)
            {
                return queries;
            }

            var primaryArtist = searchCriteria.ArtistQuery ?? "";
            var primaryIsNonLatin = HasNonLatinScript(primaryArtist);

            var alternateAlbumTitle = searchCriteria.Albums?
                .Where(a => a?.AlbumReleases?.Value != null)
                .SelectMany(a => a.AlbumReleases.Value)
                .Select(r => r?.Title)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && HasNonLatinScript(t) != primaryIsNonLatin);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var alias in aliases)
            {
                if (string.IsNullOrWhiteSpace(alias) ||
                    string.Equals(alias, primaryArtist, StringComparison.OrdinalIgnoreCase) ||
                    HasNonLatinScript(alias) == primaryIsNonLatin)
                {
                    continue;
                }

                var query = string.IsNullOrWhiteSpace(albumQuery)
                    ? alias
                    : $"{alias} {alternateAlbumTitle ?? albumQuery}";

                if (seen.Add(query))
                {
                    queries.Add(query);
                    if (queries.Count >= MaxAliasFallbackQueries)
                    {
                        break;
                    }
                }
            }

            return queries;
        }

        public static (bool IncludeAlbums, bool IncludeEpsAndSingles) DetermineArtistAlbumFilters(AlbumSearchCriteria searchCriteria)
        {
            var types = searchCriteria.Albums?
                .Select(a => a?.AlbumType)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (types == null || types.Count == 0)
            {
                return (true, true);
            }

            var includeAlbums = types.Any(t =>
                string.Equals(t, "Album", StringComparison.OrdinalIgnoreCase) ||
                (!string.Equals(t, "EP", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(t, "Single", StringComparison.OrdinalIgnoreCase)));

            var includeEpsAndSingles = types.Any(t =>
                string.Equals(t, "EP", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "Single", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(t, "Album", StringComparison.OrdinalIgnoreCase));

            return (includeAlbums, includeEpsAndSingles);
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

        private static bool HasNonLatinScript(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            foreach (var ch in text)
            {
                if (ch > 0x024F && char.IsLetter(ch))
                {
                    return true;
                }
            }

            return false;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser.Model;
using TidalSharp.Data;

namespace NzbDrone.Core.Indexers.Tidal
{
    internal static class TidalReleaseBuilder
    {
        public static IEnumerable<ReleaseInfo> ProcessAlbumResult(
            TidalSearchResponse.Album result,
            TidalIndexerSettings settings,
            string artistOverride = null,
            string albumOverride = null)
        {
            if (result == null)
            {
                return Enumerable.Empty<ReleaseInfo>();
            }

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
                    if (!isMqa || !(settings?.ExcludeMqa ?? false))
                    {
                        qualityList.Add(AudioQuality.LOSSLESS);
                    }
                }
            }

            return qualityList.Select(q => ToReleaseInfo(result, q, artistOverride, albumOverride, isMqa && q == AudioQuality.LOSSLESS));
        }

        public static bool TryAddCombinedSplitAlbumReleases(
            SearchCriteriaBase criteria,
            AlbumSearchCriteria albumCriteria,
            TidalSearchResponse.Album[] artistAlbums,
            TidalIndexerSettings settings,
            List<ReleaseInfo> torrentInfos,
            Logger logger = null)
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
            if (artistAlbums.Any(a => TidalMetadataMatcher.MatchAlbumTitles(new[] { albumCriteria.AlbumTitle }, a.Title)))
            {
                return false;
            }

            var selectedAlbums = new List<TidalSearchResponse.Album>();
            var usedIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var part in parts)
            {
                var match = artistAlbums
                    .Where(a => a != null && !usedIds.Contains(a.Id) && TidalMetadataMatcher.MatchAlbumTitles(new[] { part }, a.Title))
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
            else if (allLossless && (!anyMqa || !(settings?.ExcludeMqa ?? false)))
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
                if (TidalMetadataMatcher.TryParseTidalReleaseDate(a, out var d))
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
            var searchInfoUrl = $"https://listen.tidal.com/search?q={Uri.EscapeDataString($"{artistName} {albumCriteria.AlbumTitle}")}";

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
                release.InfoUrl = searchInfoUrl;
                release.Title = release.Title.Replace(" [WEB]", $" [{selectedAlbums.Count} Releases] [WEB]", StringComparison.Ordinal);
                torrentInfos.Add(release);
            }

            logger?.Trace($"Synthesized combined release for '{albumCriteria.AlbumTitle}' from {selectedAlbums.Count} Tidal singles ({combinedIds})");
            return true;
        }

        public static ReleaseInfo ToReleaseInfo(
            TidalSearchResponse.Album x,
            AudioQuality bitrate,
            string artistOverride = null,
            string albumOverride = null,
            bool isMqa = false)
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

            // estimated sizing as tidal doesn't provide exact sizes in its api (compressed FLAC averages)
            var bps = bitrate switch
            {
                AudioQuality.HI_RES_LOSSLESS => 240000,
                AudioQuality.LOSSLESS => 105000,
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

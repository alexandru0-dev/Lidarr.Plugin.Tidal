using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NLog;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Plugins;
using NzbDrone.Plugin.Tidal;
using TidalSharp;
using TidalSharp.Data;

namespace NzbDrone.Core.Download.Clients.Tidal.Queue
{
    public class DownloadItem
    {
        public static async Task<DownloadItem> From(RemoteAlbum remoteAlbum)
        {
            var url = remoteAlbum.Release.DownloadUrl.Trim();
            var quality = remoteAlbum.Release.Container switch
            {
                "96" => AudioQuality.LOW,
                "320" => AudioQuality.HIGH,
                "Lossless" => AudioQuality.LOSSLESS,
                "24bit Lossless" => AudioQuality.HI_RES_LOSSLESS,
                _ => AudioQuality.HIGH,
            };

            DownloadItem item = null;
            if (url.Contains("tidal", StringComparison.CurrentCultureIgnoreCase))
            {
                var parsedUrls = new List<TidalURL>();
                foreach (var part in url.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (TidalURL.TryParse(part, out var tidalUrl))
                    {
                        parsedUrls.Add(tidalUrl);
                    }
                }

                if (parsedUrls.Count > 0)
                {
                    item = new()
                    {
                        ID = Guid.NewGuid().ToString(),
                        Status = DownloadItemStatus.Queued,
                        Bitrate = quality,
                        RemoteAlbum = remoteAlbum,
                        _tidalUrls = parsedUrls,
                    };

                    await item.SetTidalData();
                }
            }

            return item;
        }

        public string ID { get; private set; }

        public string Title { get; private set; }
        public string Artist { get; private set; }
        public bool Explicit { get; private set; }

        public RemoteAlbum RemoteAlbum {  get; private set; }

        public string DownloadFolder { get; private set; }

        public AudioQuality Bitrate { get; private set; }
        public DownloadItemStatus Status { get; set; }

        public float Progress { get => DownloadedSize / (float)Math.Max(TotalSize, 1); }
        public long DownloadedSize { get; private set; }
        public long TotalSize { get; private set; }

        public int FailedTracks { get; private set; }
        public bool MqaDetected { get; private set; }
        public string Message { get; private set; }

        private (string id, int chunks)[] _tracks;
        private List<TidalURL> _tidalUrls;
        private JObject _tidalAlbum;

        public async Task DoDownload(TidalSettings settings, Logger logger, CancellationToken cancellation = default)
        {
            List<Task> tasks = new();
            using SemaphoreSlim semaphore = new(3, 3);
            var isCombined = _tidalUrls.Count > 1;
            for (var index = 0; index < _tracks.Length; index++)
            {
                var (trackId, trackSize) = _tracks[index];
                var combinedTrackNumber = isCombined ? index + 1 : (int?)null;
                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(cancellation);
                    try
                    {
                        await DoTrackDownload(trackId, settings, logger, combinedTrackNumber, cancellation);
                        if (settings.DownloadDelay)
                        {
                            var delay = (float)Random.Shared.NextDouble() * (settings.DownloadDelayMax - settings.DownloadDelayMin) + settings.DownloadDelayMin;
                            await Task.Delay((int)(delay * 1000));
                        }
                    }
                    catch (TaskCanceledException) { }
                    catch (Exception ex)
                    {
                        logger.Error("Error while downloading Tidal track " + trackId);
                        logger.Error(ex.ToString());
                        FailedTracks++;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, cancellation));
            }

            await Task.WhenAll(tasks);
            var mqaMode = (MqaDetectionMode)settings.MqaDetection;
            if (FailedTracks > 0)
            {
                Status = DownloadItemStatus.Failed;
            }
            else if (MqaDetected && mqaMode == MqaDetectionMode.Fail)
            {
                Status = DownloadItemStatus.Failed;
                Message = "MQA-encoded audio detected";
            }
            else if (MqaDetected && mqaMode == MqaDetectionMode.Warn)
            {
                Status = DownloadItemStatus.Warning;
                Message = "MQA-encoded audio detected";
            }
            else
            {
                Status = DownloadItemStatus.Completed;
            }
        }

        private async Task DoTrackDownload(string track, TidalSettings settings, Logger logger, int? combinedTrackNumber = null, CancellationToken cancellation = default)
        {
            var page = await TidalAPI.Instance.Client.API.GetTrack(track, cancellation);
            if (combinedTrackNumber.HasValue)
            {
                page = (JObject)page.DeepClone();
                page["trackNumber"] = combinedTrackNumber.Value;
                page["volumeNumber"] = 1;
            }

            var songTitle = API.CompleteTitleFromPage(page);
            var artistName = page["artist"]!["name"]!.ToString();
            var albumTitle = page["album"]!["title"]!.ToString();
            var duration = page["duration"]!.Value<int>();

            var ext = (await TidalAPI.Instance.Client.Downloader.GetExtensionForTrack(track, Bitrate)).TrimStart('.');
            var shortId = ID.Length >= 8 ? ID[..8] : ID;
            var albumRelDir = MetadataUtilities.GetFilledTemplate("%albumartist%/%album%", ext, page, _tidalAlbum).TrimEnd('/', '\\');
            var outDir = Path.Combine(settings.DownloadPath, $"{albumRelDir} [{shortId}]");
            var outPath = Path.Combine(outDir, MetadataUtilities.GetFilledTemplate("%volume% - %track% - %title%.%ext%", ext, page, _tidalAlbum));

            DownloadFolder = outDir;
            if (!Directory.Exists(outDir))
                Directory.CreateDirectory(outDir);

            await TidalAPI.Instance.Client.Downloader.WriteRawTrackToFile(track, Bitrate, outPath, (i) => DownloadedSize++, cancellation);
            outPath = HandleAudioConversion(outPath, settings);

            if (!MqaDetected &&
                (MqaDetectionMode)settings.MqaDetection != MqaDetectionMode.Off &&
                (Bitrate == AudioQuality.LOSSLESS || Bitrate == AudioQuality.HI_RES_LOSSLESS) &&
                FFMPEG.DetectMqa(outPath))
            {
                MqaDetected = true;
                logger.Warn($"MQA-encoded audio detected in '{Artist} - {Title}' ({Path.GetFileName(outPath)})");
            }

            var plainLyrics = string.Empty;
            string syncLyrics = null;

            var lyrics = await TidalAPI.Instance.Client.Downloader.FetchLyricsFromTidal(track, cancellation);
            if (lyrics.HasValue)
            {
                plainLyrics = lyrics.Value.plainLyrics;

                if (settings.SaveSyncedLyrics)
                    syncLyrics = lyrics.Value.syncLyrics;
            }

            if (settings.UseLRCLIB && (string.IsNullOrWhiteSpace(plainLyrics) || (settings.SaveSyncedLyrics && !(syncLyrics?.Any() ?? false))))
            {
                lyrics = await TidalAPI.Instance.Client.Downloader.FetchLyricsFromLRCLIB("lrclib.net", songTitle, artistName, albumTitle, duration, cancellation);
                if (lyrics.HasValue)
                {
                    if (string.IsNullOrWhiteSpace(plainLyrics))
                        plainLyrics = lyrics.Value.plainLyrics;
                    if (settings.SaveSyncedLyrics && !(syncLyrics?.Any() ?? false))
                        syncLyrics = lyrics.Value.syncLyrics;
                }
            }

            await TidalAPI.Instance.Client.Downloader.ApplyMetadataToFile(track, outPath, MediaResolution.s640, plainLyrics, token: cancellation);

            var lidarrArtistName = RemoteAlbum?.Artist?.Name;
            var lidarrAlbumTitle = RemoteAlbum?.Albums?.FirstOrDefault()?.Title;
            var lidarrArtistMbId = RemoteAlbum?.Artist?.Metadata?.Value?.ForeignArtistId;
            var lidarrAlbumGroupMbId = RemoteAlbum?.Albums?.FirstOrDefault()?.ForeignAlbumId;
            var needsArtistTagSync = !string.IsNullOrWhiteSpace(lidarrArtistName) &&
                                     !string.Equals(Artist, lidarrArtistName, StringComparison.OrdinalIgnoreCase);
            var needsAlbumTagSync = !string.IsNullOrWhiteSpace(lidarrAlbumTitle) &&
                                    !string.Equals(Title, lidarrAlbumTitle, StringComparison.OrdinalIgnoreCase);
            var hasMbIds = !string.IsNullOrWhiteSpace(lidarrArtistMbId) || !string.IsNullOrWhiteSpace(lidarrAlbumGroupMbId);

            if (combinedTrackNumber.HasValue || needsArtistTagSync || needsAlbumTagSync || hasMbIds)
            {
                using var tagFile = TagLib.File.Create(outPath);

                if (combinedTrackNumber.HasValue)
                {
                    tagFile.Tag.Track = (uint)combinedTrackNumber.Value;
                    tagFile.Tag.TrackCount = (uint)_tracks.Length;
                    tagFile.Tag.Disc = 1;
                    tagFile.Tag.DiscCount = 1;
                    tagFile.Tag.Album = Title;
                }

                if (needsAlbumTagSync)
                {
                    tagFile.Tag.Album = lidarrAlbumTitle;
                }

                if (needsArtistTagSync)
                {
                    tagFile.Tag.AlbumArtists = new[] { lidarrArtistName };
                }

                if (!string.IsNullOrWhiteSpace(lidarrArtistMbId))
                {
                    tagFile.Tag.MusicBrainzReleaseArtistId = lidarrArtistMbId;
                }

                if (!string.IsNullOrWhiteSpace(lidarrAlbumGroupMbId))
                {
                    tagFile.Tag.MusicBrainzReleaseGroupId = lidarrAlbumGroupMbId;
                }

                tagFile.Save();
            }

            if (syncLyrics != null)
                await CreateLrcFile(Path.Combine(outDir, MetadataUtilities.GetFilledTemplate("%volume% - %track% - %title%.%ext%", "lrc", page, _tidalAlbum)), syncLyrics);

            // TODO: this is currently a waste of resources, if this pr ever gets merged, it can be reenabled
            // https://github.com/Lidarr/Lidarr/pull/4370
            /* try
            {
                string artOut = Path.Combine(outDir, "folder.jpg");
                if (!File.Exists(artOut))
                {
                    byte[] bigArt = await TidalAPI.Instance.Client.Downloader.GetArtBytes(page["DATA"]!["ALB_PICTURE"]!.ToString(), 1024, cancellation);
                    await File.WriteAllBytesAsync(artOut, bigArt, cancellation);
                }
            }
            catch (UnavailableArtException) { } */
        }

        private string HandleAudioConversion(string filePath, TidalSettings settings)
        {
            if (!settings.ExtractFlac && !settings.ReEncodeAAC)
                return filePath;

            var codecs = FFMPEG.ProbeCodecs(filePath);
            if (codecs.Contains("flac") && settings.ExtractFlac)
            {
                var newFilePath = Path.ChangeExtension(filePath, "flac");
                try
                {
                    FFMPEG.ConvertWithoutReencode(filePath, newFilePath);
                    if (File.Exists(filePath))
                        File.Delete(filePath);
                    return newFilePath;
                }
                catch (FFMPEGException)
                {
                    if (File.Exists(newFilePath))
                        File.Delete(newFilePath);
                    return filePath;
                }
            }

            if (codecs.Contains("aac") && settings.ReEncodeAAC)
            {
                var newFilePath = Path.ChangeExtension(filePath, "mp3");
                try
                {
                    var tagFile = TagLib.File.Create(filePath);
                    var bitrate = tagFile.Properties.AudioBitrate;
                    tagFile.Dispose();

                    FFMPEG.Reencode(filePath, newFilePath, bitrate);
                    if (File.Exists(filePath))
                        File.Delete(filePath);
                    return newFilePath;
                }
                catch (FFMPEGException)
                {
                    if (File.Exists(newFilePath))
                        File.Delete(newFilePath);
                    return filePath;
                }
            }

            return filePath;
        }

        private async Task SetTidalData(CancellationToken cancellation = default)
        {
            if (_tidalUrls == null || _tidalUrls.Count == 0 || _tidalUrls.Any(u => u.EntityType != EntityType.Album))
                throw new InvalidOperationException();

            var combinedTracks = new List<(string id, int chunks)>();
            var seenTrackIds = new HashSet<string>(StringComparer.Ordinal);
            JObject firstAlbum = null;
            var albumTitles = new List<string>();
            var anyExplicit = false;

            foreach (var tidalUrl in _tidalUrls)
            {
                var album = await TidalAPI.Instance.Client.API.GetAlbum(tidalUrl.Id, cancellation);
                var albumTracks = await TidalAPI.Instance.Client.API.GetAlbumTracks(tidalUrl.Id, cancellation);

                firstAlbum ??= (JObject)album.DeepClone();
                var title = album["title"]?.ToString();
                if (!string.IsNullOrWhiteSpace(title))
                {
                    albumTitles.Add(title);
                }

                if (album["explicit"]?.Value<bool>() == true)
                {
                    anyExplicit = true;
                }

                var tracksTasks = albumTracks["items"]!
                    .Select(t => t["id"]!.ToString())
                    .Where(id => seenTrackIds.Add(id))
                    .Select(async id =>
                    {
                        var chunks = await TidalAPI.Instance.Client.Downloader.GetChunksInTrack(id, Bitrate, cancellation);
                        return (id, chunks);
                    }).ToArray();

                combinedTracks.AddRange(await Task.WhenAll(tracksTasks));
            }

            _tracks ??= combinedTracks.ToArray();
            _tidalAlbum = firstAlbum!;

            if (_tidalUrls.Count > 1)
            {
                var combinedTitle = !string.IsNullOrWhiteSpace(RemoteAlbum?.Release?.Album)
                    ? RemoteAlbum.Release.Album
                    : string.Join(" / ", albumTitles);
                _tidalAlbum["title"] = combinedTitle;
            }

            Title = _tidalAlbum["title"]!.ToString();
            Artist = _tidalAlbum["artist"]!["name"]!.ToString();
            Explicit = anyExplicit;
            TotalSize = _tracks.Sum(t => t.chunks);
        }

        private static async Task CreateLrcFile(string lrcFilePath, string syncLyrics)
        {
            await File.WriteAllTextAsync(lrcFilePath, syncLyrics);
        }
    }
}

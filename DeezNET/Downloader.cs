using DeezNET.Data;
using DeezNET.Exceptions;
using DeezNET.Metadata;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace DeezNET;

public class Downloader
{
    internal Downloader(HttpClient client, GWApi gw, PublicApi publicApi)
    {
        _client = client;
        _gw = gw;
        _publicApi = publicApi;
    }

    private readonly HttpClient _client;
    private readonly GWApi _gw;
    private readonly PublicApi _publicApi;

    internal const string CDN_TEMPLATE = "https://e-cdn-images.dzcdn.net/images/cover/{0}/{1}x{1}-000000-80-0-0.jpg";
    private readonly byte[] FLAC_MAGIC = "fLaC"u8.ToArray();

    /// <summary>
    /// How long a track download can go without receiving data before it fails with a <see cref="TimeoutException"/>.
    /// This limits stalls, not the length of the download. Null waits indefinitely.
    /// </summary>
    public TimeSpan? ReadTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long tagging waits for an album's genres from Deezer's public API before it tags the track without them.
    /// Null, a negative value, or one longer than about 24 days waits for as long as the HTTP client does.
    /// </summary>
    public TimeSpan? GenreLookupTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Downloads and decrypts track data for a given ID and bitrate.
    /// </summary>
    /// <param name="trackId">The track ID to download.</param>
    /// <param name="bitrate">The preferred bitrate to download.</param>
    /// <param name="fallback">The secondary bitrate choice if the preferred is unavailable. When that is unavailable too, the bitrates below it are tried.</param>
    /// <param name="token">Cancels the operation.</param>
    /// <returns>The raw track data as a stream.</returns>
    public async Task<Stream> GetRawTrackStream(long trackId, Bitrate bitrate, Bitrate? fallback = null, CancellationToken token = default)
    {
        MemoryStream outStream = new();

        var (stream, blowfishKey, isCrypted, contentLength) = await GetEncryptedTrackData(trackId, bitrate, fallback, token);
        using (stream)
        {
            long received = await Decryption.DecodeTrackStreamAsync(stream, outStream, isCrypted, blowfishKey, ReadTimeout, token);
            Decryption.EnsureComplete(received, contentLength, trackId);
        }

        outStream.Seek(0, SeekOrigin.Begin);
        return outStream;
    }

    /// <summary>
    /// Downloads and decrypts track data for a given ID and bitrate.
    /// </summary>
    /// <param name="trackId">The track ID to download.</param>
    /// <param name="bitrate">The preferred bitrate to download.</param>
    /// <param name="fallback">The secondary bitrate choice if the preferred is unavailable. When that is unavailable too, the bitrates below it are tried.</param>
    /// <param name="token">Cancels the operation.</param>
    /// <returns>The raw track data.</returns>
    public async Task<byte[]> GetRawTrackBytes(long trackId, Bitrate bitrate, Bitrate? fallback = null, CancellationToken token = default)
    {
        using MemoryStream stream = (MemoryStream)await GetRawTrackStream(trackId, bitrate, fallback, token);
        return stream.ToArray();
    }

    /// <summary>
    /// Downloads and decrypts track data for a given ID and bitrate to the given file path.
    /// </summary>
    /// <param name="trackId">The track ID to download.</param>
    /// <param name="trackPath">The path to write the track to.</param>
    /// <param name="bitrate">The preferred bitrate to download.</param>
    /// <param name="fallback">The secondary bitrate choice if the preferred is unavailable. When that is unavailable too, the bitrates below it are tried.</param>
    /// <param name="token">Cancels the operation.</param>
    public async Task WriteRawTrackToFile(long trackId, string trackPath, Bitrate bitrate, Bitrate? fallback = null, CancellationToken token = default)
    {
        // fetch first so a failed request doesn't leave an empty file behind
        var (stream, blowfishKey, isCrypted, contentLength) = await GetEncryptedTrackData(trackId, bitrate, fallback, token);

        using (stream)
        {
            using FileStream fileStream = new(trackPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            long received = await Decryption.DecodeTrackStreamAsync(stream, fileStream, isCrypted, blowfishKey, ReadTimeout, token);
            Decryption.EnsureComplete(received, contentLength, trackId);
        }
    }

    /// <summary>
    /// Applies ID3 metadata to the given stream.
    /// </summary>
    /// <param name="trackId">The track ID to base metadata on.</param>
    /// <param name="trackStream">The track stream to apply the metadata to. Must be seekable.</param>
    /// <param name="coverResolution">The width and height in pixels of the embedded cover art.</param>
    /// <param name="lyrics">Plain lyrics to embed. Leave empty to embed none.</param>
    /// <param name="token">Cancels the operation.</param>
    public async Task ApplyMetadataToTrackStream(long trackId, Stream trackStream, int coverResolution = 512, string lyrics = "", CancellationToken token = default)
    {
        // a single read can return fewer than 4 bytes, which would misdetect a FLAC as an MP3
        byte[] magicBuffer = new byte[4];
        int magicRead = 0;
        int read;
        while (magicRead < magicBuffer.Length && (read = await trackStream.ReadAsync(magicBuffer.AsMemory(magicRead), token)) > 0)
            magicRead += read;
        string ext = Enumerable.SequenceEqual(magicBuffer, FLAC_MAGIC) ? ".flac" : ".mp3";

        trackStream.Seek(0, SeekOrigin.Begin);

        StreamAbstraction abstraction = new("track" + ext, trackStream);
        using TagLib.File file = TagLib.File.Create(abstraction);
        await ApplyMetadataToTagLibFile(file, trackId, coverResolution, lyrics, null, token);

        trackStream.Seek(0, SeekOrigin.Begin);
    }

    /// <summary>
    /// Applies ID3 metadata to the given byte array.
    /// </summary>
    /// <param name="trackId">The track ID to base metadata on.</param>
    /// <param name="trackData">The track byte data to apply the metadata to.</param>
    /// <param name="coverResolution">The width and height in pixels of the embedded cover art.</param>
    /// <param name="lyrics">Plain lyrics to embed. Leave empty to embed none.</param>
    /// <param name="token">Cancels the operation.</param>
    /// <returns>The modified track data</returns>
    public async Task<byte[]> ApplyMetadataToTrackBytes(long trackId, byte[] trackData, int coverResolution = 512, string lyrics = "", CancellationToken token = default)
    {
        string ext = Enumerable.SequenceEqual(trackData[0..4], FLAC_MAGIC) ? ".flac" : ".mp3";

        FileBytesAbstraction abstraction = new("track" + ext, trackData);
        using TagLib.File file = TagLib.File.Create(abstraction);
        await ApplyMetadataToTagLibFile(file, trackId, coverResolution, lyrics, null, token);

        byte[] finalData = abstraction.MemoryStream.ToArray();
        await abstraction.MemoryStream.DisposeAsync();
        return finalData;
    }

    /// <summary>
    /// Applies ID3 metadata to the given file.
    /// </summary>
    /// <param name="trackId">The track ID to base metadata on.</param>
    /// <param name="trackPath">The track path to apply the metadata to.</param>
    /// <param name="coverResolution">The width and height in pixels of the embedded cover art.</param>
    /// <param name="lyrics">Plain lyrics to embed. Leave empty to embed none.</param>
    /// <param name="mbids">MusicBrainz IDs to write. Pass null to look them up on MusicBrainz, or an empty set to write none.</param>
    /// <param name="token">Cancels the operation.</param>
    /// <returns>The modified track data</returns>
    public async Task ApplyMetadataToFile(long trackId, string trackPath, int coverResolution = 512, string lyrics = "", MusicBrainzIds? mbids = null, CancellationToken token = default)
    {
        using TagLib.File file = TagLib.File.Create(trackPath);
        await ApplyMetadataToTagLibFile(file, trackId, coverResolution, lyrics, mbids, token);
    }

    /// <summary>
    /// Fetches lyrics from Deezer.
    /// </summary>
    /// <param name="trackId">The track ID to get lyrics for.</param>
    /// <param name="token">Cancels the operation.</param>
    /// <returns>A tuple containing plain lyrics and synchronized lyrics.</returns>
    public async Task<(string plainLyrics, List<SyncLyrics>? syncLyrics)?> FetchLyricsFromDeezer(long trackId, CancellationToken token = default)
    {
        try
        {
            JToken lyricsPage = await _gw.GetTrackLyrics(trackId, token);
            if (lyricsPage != null)
                return (lyricsPage["LYRICS_TEXT"]?.ToString() ?? string.Empty, lyricsPage["LYRICS_SYNC_JSON"]?.ToObject<List<SyncLyrics>>());
        }
        catch (Exception) { }

        return null;
    }

    /// <summary>
    /// Fetches lyrics from LRCLIB.
    /// </summary>
    /// <param name="instance">The LRCLIB host name, such as lrclib.net.</param>
    /// <param name="trackName">The title of the track.</param>
    /// <param name="artistName">The name of the artist.</param>
    /// <param name="albumName">The name of the album.</param>
    /// <param name="duration">The duration of the track in seconds.</param>
    /// <param name="token">Cancels the operation.</param>
    /// <returns>A tuple containing plain lyrics and synchronized lyrics.</returns>
    public async Task<(string plainLyrics, List<SyncLyrics>? syncLyrics)?> FetchLyricsFromLRCLIB(string instance, string trackName, string artistName, string albumName, int duration, CancellationToken token = default)
    {
        var requestUrl = $"https://{instance}/api/get?artist_name={Uri.EscapeDataString(artistName)}&track_name={Uri.EscapeDataString(trackName)}&album_name={Uri.EscapeDataString(albumName)}&duration={duration}";
        using var response = await _client.GetAsync(requestUrl, token);

        if (response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync();
            var json = JObject.Parse(content);
            return (json["plainLyrics"]?.ToString() ?? string.Empty, ParseSyncedLyrics(json["syncedLyrics"]?.ToString() ?? string.Empty)); ;
        }

        return null;
    }

    /// <summary>
    /// Retrieves the art data for the given ID and resolution.
    /// </summary>
    /// <param name="id">The art ID.</param>
    /// <param name="resolution">The resolution for the image. Unavailable sizes will throw an UnavailableArtException.</param>
    /// <param name="token">Cancels the operation.</param>
    /// <returns>The byte data of the art.</returns>
    /// <exception cref="UnavailableArtException">Occurs when the given art ID or resolution is unavailable.</exception>
    public async Task<byte[]> GetArtBytes(string id, int resolution, CancellationToken token = default)
    {
        // tracks without art have an empty picture ID, which would request a malformed CDN path
        if (string.IsNullOrWhiteSpace(id))
            throw new UnavailableArtException("No art ID was provided.");

        HttpRequestMessage message = new(HttpMethod.Get, GetCDNUrl(id, resolution));
        using HttpResponseMessage response = await _client.SendAsync(message, token);

        // the CDN answers a missing size with 401 or 403 and other failures with an error page; any of those would
        // otherwise be embedded in the track as its cover
        if (!response.IsSuccessStatusCode)
        {
            throw new UnavailableArtException($"The art with {id} with resolution {resolution} is unavailable. The CDN returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        return await response.Content.ReadAsByteArrayAsync(token);
    }

    /// <summary>
    /// Returns a different bitrate to act as a fallback.
    /// </summary>
    /// <param name="bitrate">The preferred bitrate.</param>
    /// <returns>The recommended fallback.</returns>
    public static Bitrate GetLowerFallbackBitrate(Bitrate bitrate)
    {
        return bitrate switch
        {
            Bitrate.FLAC => Bitrate.MP3_320,
            Bitrate.MP3_320 => Bitrate.MP3_128,
            Bitrate.MP3_128 => Bitrate.MP3_320,
            _ => throw new NotImplementedException()
        };
    }

    /// <summary>
    /// Gets the CDN url for a given art ID.
    /// </summary>
    /// <param name="id">The art ID.</param>
    /// <param name="resolution">The resolution for the image. Unavailable sizes will return a 403 on request.</param>
    /// <returns>The CDN url.</returns>
    public static string GetCDNUrl(string id, int resolution)
    {
        return string.Format(CDN_TEMPLATE, id, resolution);
    }

    private async Task<(Stream stream, string blowfishKey, bool isCrypted, long? contentLength)> GetEncryptedTrackData(long trackId, Bitrate bitrate, Bitrate? fallback = null, CancellationToken token = default, TrackLookups? lookups = null)
    {
        // each bitrate looks at the same track pages, so one download reads each of them once
        lookups ??= new(bitrate, fallback);
        Dictionary<long, JToken> pages = lookups.Pages;
        if (!pages.TryGetValue(trackId, out JToken? page))
            pages[trackId] = page = await _gw.GetTrackPage(trackId, token);

        // a track Deezer lists no file for at this bitrate has no source either, so the request for one is skipped
        // The second time through the bitrates only the alternatives are asked: the track and its fallbacks are
        // already known to have nothing.
        TrackUrls.Datum? data = null;
        bool skipped = HasNoFile(page["DATA"], bitrate);
        if (!skipped && !lookups.UseAlternatives)
        {
            TrackUrls urls = await GetTrackUrl(page["DATA"]!["TRACK_TOKEN"]!.ToString(), bitrate, token);
            data = urls.Data?.FirstOrDefault();
        }

        Uri? encryptedUri = data?.Media?.FirstOrDefault()?.Sources?.FirstOrDefault()?.Url;

        // The ID the audio is served under, which is also the one its Blowfish key is made from. It is the page's own ID,
        // because the gateway can answer a request for a replaced track with the page of its replacement.
        long sourceId = GetServedId(page["DATA"], trackId);

        // Deezer points a track it no longer serves at the same recording under another ID, usually after a label
        // delivered the release again. The app plays that one instead. A fallback can have a fallback of its own.
        HashSet<long> tried = [trackId];
        JToken? current = page["DATA"];
        string? fallbackError = null;
        while (encryptedUri == null && !lookups.UseAlternatives && tried.Count <= MAX_TRACK_FALLBACKS && GetFallbackId(current) is { } fallbackId && tried.Add(fallbackId))
        {
            try
            {
                if (!pages.TryGetValue(fallbackId, out JToken? fallbackPage))
                    pages[fallbackId] = fallbackPage = await _gw.GetTrackPage(fallbackId, token);

                current = (fallbackPage as JObject)?["DATA"] as JObject;
                string? fallbackToken = current?["TRACK_TOKEN"]?.ToString();
                if (string.IsNullOrEmpty(fallbackToken))
                    break;

                // nothing to ask for at this bitrate, but its own fallback may have a file
                if (HasNoFile(current, bitrate))
                    continue;

                TrackUrls fallbackUrls = await GetTrackUrl(fallbackToken, bitrate, token);
                TrackUrls.Datum? fallbackData = fallbackUrls.Data?.FirstOrDefault();
                encryptedUri = fallbackData?.Media?.FirstOrDefault()?.Sources?.FirstOrDefault()?.Url;
                sourceId = GetServedId(current, fallbackId);

                // a refusal comes back as an error on the track, not as an exception
                if (encryptedUri == null && fallbackData?.Errors?.FirstOrDefault() is { } refusal)
                    fallbackError = $"Deezer returned error {refusal.Code}: {refusal.Message}";
            }
            catch (Exception e) when (e is APIException or InvalidIDException or JsonException)
            {
                fallbackError = e.Message;

                // A fallback Deezer can't show or serve, or answers for with an error page, is the same as none: report
                // the original track's error, after the lower bitrate has had its turn. A rejected ARL and a
                // cancellation still propagate.
                break;
            }
        }

        // The same recording is often on another release of the album, such as a reissue or a deluxe edition. Deezer
        // lists those albums with the track, and the track on one of them with the same ISRC is the same audio. They
        // are only looked at once every bitrate has failed, so a track that is merely missing at the requested
        // bitrate costs no more requests than before.
        long? alternativeUsed = null;
        if (lookups.UseAlternatives)
        {
            foreach (long alternativeId in await GetAlternativeIds(trackId, page, lookups, token))
            {
                // one that already had nothing at this bitrate, or that the CDN refused, is not asked again
                if (!tried.Add(alternativeId) || lookups.Spent.Contains((alternativeId, bitrate)))
                    continue;

                try
                {
                    if (!pages.TryGetValue(alternativeId, out JToken? alternativePage))
                        pages[alternativeId] = alternativePage = await _gw.GetTrackPage(alternativeId, token);

                    JObject? alternative = (alternativePage as JObject)?["DATA"] as JObject;
                    string? alternativeToken = alternative?["TRACK_TOKEN"]?.ToString();
                    if (string.IsNullOrEmpty(alternativeToken) || HasNoFile(alternative, bitrate) || !IsSameLength(page["DATA"], alternative))
                        continue;

                    // two albums can list the track under IDs that are served as the same file
                    long servedId = GetServedId(alternative, alternativeId);
                    if (lookups.Refused.Contains((servedId, bitrate)))
                        continue;

                    TrackUrls alternativeUrls = await GetTrackUrl(alternativeToken, bitrate, token);
                    encryptedUri = alternativeUrls.Data?.FirstOrDefault()?.Media?.FirstOrDefault()?.Sources?.FirstOrDefault()?.Url;
                    if (encryptedUri != null)
                    {
                        sourceId = servedId;
                        alternativeUsed = alternativeId;
                        break;
                    }

                    lookups.Spent.Add((alternativeId, bitrate));
                }
                catch (Exception e) when (e is APIException or InvalidIDException or JsonException)
                {
                    // one alternative Deezer can't show or serve leaves the others, and the lower bitrate, their turn
                    fallbackError ??= e.Message;
                    lookups.Spent.Add((alternativeId, bitrate));
                }
            }
        }

        if (encryptedUri == null)
        {
            if (fallback != null)
                return await GetEncryptedTrackData(trackId, fallback.Value, GetNextFallback(bitrate, fallback.Value), token, lookups);

            // deezer explains why a track has no sources (rights, region) in a per-track error
            TrackUrls.Error? error = data?.Errors?.FirstOrDefault();
            string reason = error != null ? $" Deezer returned error {error.Code}: {error.Message}"
                : skipped ? " Deezer lists no file for it at this bitrate." : "";

            // with the track's own request skipped, a failing fallback is the only thing Deezer was asked
            if (skipped && fallbackError != null)
                reason += $" A replacement for it failed: {fallbackError}";

            // a file the CDN would not hand over on the way down says more than the bitrates below it having nothing
            Exception failure = (Exception?)lookups.CdnFailure
                ?? new NoSourcesAvailableException($"Track ID {trackId} has no available media sources for bitrate {bitrate}.{reason}");
            if (lookups.UseAlternatives)
                throw lookups.CdnFailure ?? lookups.Failure ?? failure;

            // nothing at any bitrate: go through them once more for the same recording on another album
            if (GetAlternativeAlbumIds(page).Any())
            {
                lookups.Failure = failure;
                lookups.UseAlternatives = true;
                return await GetEncryptedTrackData(trackId, lookups.Bitrate, lookups.Fallback, token, lookups);
            }

            throw failure;
        }

        // stream the body instead of buffering it; with the default option HttpClient.Timeout (100 seconds) covers the
        // whole download, so large FLACs on slow connections time out, and the track is held in memory twice.
        // Stalls are caught by ReadTimeout while decoding instead.
        HttpRequestMessage message = new(HttpMethod.Get, encryptedUri);
        HttpResponseMessage response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);

        // an error page from the CDN would otherwise be "decrypted" and saved as audio
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();

            string served = sourceId != trackId ? $" (served as track ID {sourceId})" : "";
            APIException cdnFailure = new($"The Deezer CDN returned {(int)response.StatusCode} {response.ReasonPhrase} for track ID {trackId}{served} at bitrate {bitrate}.");
            lookups.CdnFailure ??= cdnFailure;

            // The track's own file, once the download is already below the bitrate that was asked for and the CDN says
            // the file is not there to be had. A server error or a rate limit is not that: the file may be served on
            // the next try, so it stays an error. So does a refusal at the requested bitrate.
            bool refused = response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone;
            bool refusedBelow = bitrate != lookups.Bitrate && refused;

            // a refused file is not asked for again when another album lists the track under an ID served as the same file
            if (refused)
                lookups.Refused.Add((sourceId, bitrate));

            // the same recording on the next album gets its turn at this bitrate before the bitrate below does
            if (alternativeUsed != null && refused)
            {
                lookups.Spent.Add((alternativeUsed.Value, bitrate));
                return await GetEncryptedTrackData(trackId, bitrate, fallback, token, lookups);
            }

            // a replacement the CDN refuses is no better than one with no source, so the lower bitrate still gets its turn
            if (((sourceId != trackId && refused) || refusedBelow) && fallback != null)
                return await GetEncryptedTrackData(trackId, fallback.Value, GetNextFallback(bitrate, fallback.Value), token, lookups);

            // refused at the last bitrate: the same recording on another album still gets its turn
            if (refusedBelow && !lookups.UseAlternatives && GetAlternativeAlbumIds(page).Any())
            {
                lookups.Failure = lookups.CdnFailure;
                lookups.UseAlternatives = true;
                return await GetEncryptedTrackData(trackId, lookups.Bitrate, lookups.Fallback, token, lookups);
            }

            throw cdnFailure;
        }

        Stream stream = await response.Content.ReadAsStreamAsync(token);

        string blowfishKey = Decryption.GenerateBlowfishKey(sourceId.ToString());
        bool isCrypted = encryptedUri.ToString().Contains("/mobile/") || encryptedUri.ToString().Contains("/media/");

        // null when the CDN sends no Content-Length (a chunked response), which skips the completeness check
        return (stream, blowfishKey, isCrypted, response.Content.Headers.ContentLength);
    }

    // How many replacement tracks to try for one track. Each costs a request for its page and one for its source at
    // each bitrate, because a track can have a source at one bitrate and not at another.
    private const int MAX_TRACK_FALLBACKS = 3;

    // How many of a track's alternative albums to look through for the same recording. Each costs a request for the
    // album, once for the download, and its track is then asked for like a fallback.
    private const int MAX_ALTERNATIVE_ALBUMS = 3;

    // what one download has read from Deezer, kept so the lower bitrates don't ask for it again
    private sealed class TrackLookups(Bitrate bitrate, Bitrate? fallback)
    {
        // what the download was asked for, to start again from for the alternatives
        public Bitrate Bitrate { get; } = bitrate;
        public Bitrate? Fallback { get; } = fallback;

        public Dictionary<long, JToken> Pages { get; } = [];
        public List<long>? Alternatives { get; set; }

        // set once the track and its fallbacks have nothing at any bitrate; Failure is what that ended with
        public bool UseAlternatives { get; set; }
        public Exception? Failure { get; set; }

        // alternatives that are not asked again at a bitrate: no source, a page that failed, or a refused file
        public HashSet<(long id, Bitrate bitrate)> Spent { get; } = [];

        // The files the CDN refused, by the ID they are served as. Kept apart from Spent: an alternative whose page
        // failed says nothing about the file another album serves under that same ID.
        public HashSet<(long id, Bitrate bitrate)> Refused { get; } = [];

        // the first file the CDN answered for with an error status
        public APIException? CdnFailure { get; set; }
    }

    // Labels reuse an ISRC for a different edit of a recording now and then. A track whose length is more than two
    // seconds off is not the same audio; one without a readable length is given the benefit of the doubt.
    internal static bool IsSameLength(JToken? data, JToken? alternative)
    {
        return !long.TryParse((data as JObject)?["DURATION"]?.ToString(), out long length)
            || !long.TryParse((alternative as JObject)?["DURATION"]?.ToString(), out long other)
            || Math.Abs(length - other) <= 2;
    }

    // The IDs of the same recording on the track's alternative albums: the tracks there with the track's ISRC. Empty
    // when the track has no ISRC or Deezer lists no other album it can be played from.
    private async Task<List<long>> GetAlternativeIds(long trackId, JToken page, TrackLookups lookups, CancellationToken token)
    {
        if (lookups.Alternatives != null)
            return lookups.Alternatives;

        List<long> ids = [];
        foreach (long albumId in GetAlternativeAlbumIds(page).Take(MAX_ALTERNATIVE_ALBUMS))
        {
            try
            {
                if (FindTrackByIsrc(await _gw.GetAlbumPage(albumId, token), page["DATA"]?["ISRC"]?.ToString(), trackId) is { } id && !ids.Contains(id))
                    ids.Add(id);
            }
            catch (Exception e) when (e is APIException or InvalidIDException or JsonException)
            {
                // an album Deezer can't show is the same as one without the track
            }
        }

        return lookups.Alternatives = ids;
    }

    // The albums a track page lists under ISRC that the account can play, without the track's own album.
    internal static IEnumerable<long> GetAlternativeAlbumIds(JToken? page)
    {
        if (((page as JObject)?["ISRC"] as JObject)?["data"] is not JArray albums)
            yield break;

        string? ownAlbum = ((page as JObject)?["DATA"] as JObject)?["ALB_ID"]?.ToString();
        HashSet<long> seen = [];
        foreach (JToken album in albums)
        {
            JObject? rights = (album as JObject)?["RIGHTS"] as JObject;
            if (!IsSet(rights?["STREAM_ADS_AVAILABLE"]) && !IsSet(rights?["STREAM_SUB_AVAILABLE"]))
                continue;

            string? id = (album as JObject)?["ALB_ID"]?.ToString();
            if (id != ownAlbum && long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long value) && value > 0 && seen.Add(value))
                yield return value;
        }
    }

    // the ID of the track on an album page with this ISRC, other than the track that was asked for
    internal static long? FindTrackByIsrc(JToken? albumPage, string? isrc, long trackId)
    {
        if (string.IsNullOrWhiteSpace(isrc) || ((albumPage as JObject)?["SONGS"] as JObject)?["data"] is not JArray songs)
            return null;

        foreach (JToken song in songs)
        {
            if (!string.Equals((song as JObject)?["ISRC"]?.ToString(), isrc, StringComparison.OrdinalIgnoreCase))
                continue;

            if (long.TryParse((song as JObject)?["SNG_ID"]?.ToString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long id) && id > 0 && id != trackId)
                return id;
        }

        return null;
    }

    // Deezer writes a flag as true, 1 or "1"
    private static bool IsSet(JToken? flag)
    {
        return flag?.Type switch
        {
            JTokenType.Boolean => flag.Value<bool>(),
            JTokenType.Integer => flag.Value<long>() != 0,
            JTokenType.String => flag.ToString() is "1" or "true",
            _ => false
        };
    }

    // What to try when the fallback bitrate has nothing either: the bitrates below it, so a FLAC download that falls
    // back to MP3 320 goes on to MP3 128. Null when nothing lower is left, or when the next one down was tried first.
    internal static Bitrate? GetNextFallback(Bitrate tried, Bitrate fallback)
    {
        return fallback == Bitrate.MP3_320 && tried != Bitrate.MP3_128 ? Bitrate.MP3_128 : null;
    }

    // True only when a track page's DATA gives the size of the file at this bitrate and it is 0. A page without the
    // field, or with one that can't be read, says nothing about the file.
    internal static bool HasNoFile(JToken? data, Bitrate bitrate)
    {
        string? size = (data as JObject)?[$"FILESIZE_{bitrate}"]?.ToString();
        return long.TryParse(size, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long value) && value == 0;
    }

    // the track ID a track page's DATA is for, or the one that was asked for when the page doesn't say
    internal static long GetServedId(JToken? data, long asked)
    {
        string? id = (data as JObject)?["SNG_ID"]?.ToString();
        return long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long value) && value > 0 ? value : asked;
    }

    // the ID of the track Deezer serves in place of this one, from a track page's DATA; null when there is none
    internal static long? GetFallbackId(JToken? data)
    {
        // FALLBACK is an object when set, and can be an empty array when not
        string? id = ((data as JObject)?["FALLBACK"] as JObject)?["SNG_ID"]?.ToString();
        return long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long value) && value > 0 ? value : null;
    }

    private async Task<TrackUrls> GetTrackUrl(string token, Bitrate bitrate, CancellationToken cancelToken = default, bool isRetry = false)
    {
        // with the order of this being called, this should never really be needed, but it ensures safety
        if (_gw.ActiveUserData == null)
            await _gw.SetToken(cancelToken);

        // SetToken does nothing without an ARL, which used to surface as a NullReferenceException below
        JToken userData = _gw.ActiveUserData ?? throw new InvalidARLException("Downloading requires an ARL. Call DeezerClient.SetARL first.");
        long tokenVersion = _gw.TokenVersion;

        GetUrlRequestBody reqData = new()
        {
            LicenseToken = userData["USER"]!["OPTIONS"]!["license_token"]!.ToString(),
            TrackTokens = [token],
            Media =
            [
                new()
                {
                    Type = "FULL",
                    Formats = [
                        new()
                        {
                            Cipher = "BF_CBC_STRIPE",
                            FormatFormat = bitrate.ToString()
                        }
                    ]
                }
            ]
        };

        string reqDataSerialized = JsonConvert.SerializeObject(reqData);
        StringContent stringContent = new(reqDataSerialized);

        HttpRequestMessage request = new(HttpMethod.Post, "https://media.deezer.com/v1/get_url")
        {
            Content = stringContent
        };

        request.Headers.Add("Cookie", "arl=" + _gw._arl);

        using HttpResponseMessage response = await _client.SendAsync(request, cancelToken);

        string resp = await response.Content.ReadAsStringAsync(cancelToken);
        JObject json = JObject.Parse(resp);

        JToken? errors = json["errors"];
        if (errors != null && errors.Any())
        {
            // the license token lives in the user data and expires; refresh it once before giving up
            if (!isRetry)
            {
                await _gw.SetToken(cancelToken, staleVersion: tokenVersion);
                return await GetTrackUrl(token, bitrate, cancelToken, true);
            }

            throw new APIException($"Deezer media request failed with error {errors[0]!["code"]}: {errors[0]!["message"]}");
        }

        return json.ToObject<TrackUrls>()!;
    }

    // The public API is only needed for genres, so nothing it does should fail the tag write or hold it up for long.
    // A lookup that times out throws OperationCanceledException like a cancelled one does, so only the caller's own
    // token decides whether to stop.
    internal async Task<string[]?> GetGenres(long albumId, CancellationToken token = default)
    {
        using CancellationTokenSource lookup = CancellationTokenSource.CreateLinkedTokenSource(token);
        // a limit the timer cannot hold (negative, or longer than about 24 days) means no limit rather than a failed tag write
        if (GenreLookupTimeout is { } limit && limit >= TimeSpan.Zero && limit.TotalMilliseconds <= int.MaxValue)
            lookup.CancelAfter(limit);

        try
        {
            JToken publicAlbum = await _publicApi.GetAlbum(albumId, token: lookup.Token);
            return (publicAlbum["genres"]?["data"] as JArray)?
                .Select(a => a["name"]?.ToString())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .OfType<string>()
                .ToArray();
        }
        catch (Exception)
        {
            // a caller who cancelled gets a cancellation, whatever the lookup happened to fail with
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async Task ApplyMetadataToTagLibFile(TagLib.File track, long trackId, int coverResolution = 512, string lyrics = "", MusicBrainzIds? mbids = null, CancellationToken token = default)
    {
        JToken page = await _gw.GetTrackPage(trackId, token);
        long albumId = long.Parse(page["DATA"]!["ALB_ID"]!.ToString());
        JToken albumPage = await _gw.GetAlbumPage(albumId, token);

        string[]? genres = await GetGenres(albumId, token);

        byte[]? albumArt = null;
        try { albumArt = await GetArtBytes(page["DATA"]!["ALB_PICTURE"]!.ToString(), coverResolution, token); } catch (UnavailableArtException) { }

        track.Tag.Title = TrackTitle(page["DATA"]!);
        track.Tag.Album = page["DATA"]!["ALB_TITLE"]!.ToString();
        track.Tag.Performers = page["DATA"]!["ARTISTS"]!.Select(a => a["ART_NAME"]!.ToString()).ToArray();
        track.Tag.AlbumArtists = albumPage["DATA"]!["ARTISTS"]!.Select(a => a["ART_NAME"]!.ToString()).ToArray();
        // deezer sends 0000-00-00 for some releases; skip the year rather than fail the whole tag write
        uint? year = ParseYear(page["DATA"]?["PHYSICAL_RELEASE_DATE"])
            ?? ParseYear(albumPage["DATA"]?["PHYSICAL_RELEASE_DATE"])
            ?? ParseYear(albumPage["DATA"]?["ORIGINAL_RELEASE_DATE"]);
        if (year != null)
            track.Tag.Year = year.Value;

        // TRACK_NUMBER restarts on each disc, so without the disc number tracks on different discs get identical tags
        track.Tag.Track = uint.Parse(page["DATA"]!["TRACK_NUMBER"]!.ToString());
        uint disc = ParsePositive(page["DATA"]?["DISK_NUMBER"]) ?? 1;
        track.Tag.Disc = disc;

        uint albumTrackCount = uint.Parse(albumPage["SONGS"]!["total"]!.ToString());
        uint[]? songDiscs = (albumPage["SONGS"]?["data"] as JArray)?.Select(s => ParsePositive(s["DISK_NUMBER"]) ?? 1).ToArray();
        uint discTrackCount = songDiscs != null && songDiscs.Length == albumTrackCount ? (uint)songDiscs.Count(d => d == disc) : 0;
        if (discTrackCount > 0)
        {
            track.Tag.TrackCount = discTrackCount;
            track.Tag.DiscCount = songDiscs!.Max();
        }
        else
        {
            // the song list is incomplete or has no disc numbers, so per-disc counts can't be trusted; keep the album total
            track.Tag.TrackCount = albumTrackCount;
        }
        if (genres != null)
            track.Tag.Genres = genres;

        if (albumArt != null)
            track.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(albumArt))];

        track.Tag.Lyrics = lyrics;

        ApplyReleaseTags(track, page["DATA"], albumPage["DATA"]);

        // MusicBrainz tagging for Lidarr import compatibility.
        // Strategy: use pre-supplied MBIDs from Lidarr's matched album (zero ambiguity),
        // then fall back to MusicBrainz API lookup for standalone downloads.
        try
        {
            var trackNumber = (int)track.Tag.Track;
            var tagged = false;

            // Prefer MBIDs supplied by the caller (from Lidarr's RemoteAlbum — already matched)
            if (mbids != null)
            {
                if (!string.IsNullOrEmpty(mbids.ReleaseId))
                {
                    track.Tag.MusicBrainzReleaseId = mbids.ReleaseId;
                    tagged = true;
                }

                if (!string.IsNullOrEmpty(mbids.ReleaseGroupId))
                {
                    track.Tag.MusicBrainzReleaseGroupId = mbids.ReleaseGroupId;
                    tagged = true;
                }

                if (!string.IsNullOrEmpty(mbids.ArtistId))
                {
                    track.Tag.MusicBrainzArtistId = mbids.ArtistId;
                }

                if (!string.IsNullOrEmpty(mbids.ReleaseArtistId))
                {
                    track.Tag.MusicBrainzReleaseArtistId = mbids.ReleaseArtistId;
                }

                // a recording ID matched by the caller wins; TrackRecordingIds is keyed by the tag's per-disc number,
                // which is ambiguous on multi-disc releases
                if (!string.IsNullOrEmpty(mbids.RecordingId))
                {
                    track.Tag.MusicBrainzTrackId = mbids.RecordingId;
                    tagged = true;
                }
                else if (mbids.TrackRecordingIds != null && trackNumber > 0 &&
                    mbids.TrackRecordingIds.TryGetValue(trackNumber, out var recordingId) &&
                    !string.IsNullOrEmpty(recordingId))
                {
                    track.Tag.MusicBrainzTrackId = recordingId;
                    tagged = true;
                }
            }

            // Fallback: blind MusicBrainz API lookup (for standalone use outside Lidarr).
            // Only when the caller supplied nothing; passing an empty MusicBrainzIds opts out, because a guessed
            // release ID is worse than none for tools like Lidarr that trust these tags.
            if (mbids == null && !tagged)
            {
                var mb = new MusicBrainzLookup(_client);
                var artistName = track.Tag.AlbumArtists.FirstOrDefault() ?? track.Tag.Performers.FirstOrDefault() ?? "";
                var albumName = track.Tag.Album ?? "";
                var releaseYear = track.Tag.Year > 0 ? (int?)track.Tag.Year : null;

                if (!string.IsNullOrEmpty(artistName) && !string.IsNullOrEmpty(albumName))
                {
                    var mbRelease = await mb.LookupReleaseAsync(artistName, albumName, releaseYear, token);
                    if (mbRelease != null)
                    {
                        track.Tag.MusicBrainzReleaseId = mbRelease.ReleaseId;
                        track.Tag.MusicBrainzReleaseGroupId = mbRelease.ReleaseGroupId;

                        if (!string.IsNullOrEmpty(mbRelease.ArtistId))
                        {
                            track.Tag.MusicBrainzArtistId = mbRelease.ArtistId;
                            track.Tag.MusicBrainzReleaseArtistId = mbRelease.ArtistId;
                        }

                        if (mbRelease.Tracks != null && trackNumber > 0)
                        {
                            var matchedTrack = mbRelease.Tracks.FirstOrDefault(t => t.Position == trackNumber);
                            if (matchedTrack != null && !string.IsNullOrEmpty(matchedTrack.RecordingId))
                            {
                                track.Tag.MusicBrainzTrackId = matchedTrack.RecordingId;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // MusicBrainz lookup is best-effort; don't fail the download if it doesn't work
        }

        track.Save();
    }

    // The identifiers and credits Deezer has beyond the basic tags: ISRC, barcode, label, copyright and composers.
    // Each is written only when Deezer has a value for it.
    internal static void ApplyReleaseTags(TagLib.File track, JToken? trackData, JToken? albumData)
    {
        if (Text(trackData, "ISRC") is { } isrc)
            track.Tag.ISRC = isrc;

        // In a FLAC, TagLib writes Publisher as ORGANIZATION, and Lidarr and MusicBrainz Picard read LABEL
        if (Text(albumData, "LABEL_NAME") is { } label)
        {
            if (track.GetTag(TagLib.TagTypes.Xiph, track is TagLib.Flac.File) is TagLib.Ogg.XiphComment comment)
                comment.SetField("LABEL", label);
            else
                track.Tag.Publisher = label;
        }

        if ((Text(trackData, "COPYRIGHT") ?? Text(albumData, "COPYRIGHT")) is { } copyright)
            track.Tag.Copyright = copyright;

        // SNG_CONTRIBUTORS is an object of roles when set, and an empty array when not
        string[]? composers = (((trackData as JObject)?["SNG_CONTRIBUTORS"] as JObject)?["composer"] as JArray)?
            .Select(c => c.Type == JTokenType.String ? c.ToString().Trim() : "")
            .Where(c => c.Length > 0)
            .Distinct()
            .ToArray();
        if (composers is { Length: > 0 })
            track.Tag.Composers = composers;

        // TagLib has no barcode property; BARCODE is the field name MusicBrainz Picard uses in both formats
        if (Text(albumData, "UPC") is { } barcode)
        {
            if (track.GetTag(TagLib.TagTypes.Xiph, track is TagLib.Flac.File) is TagLib.Ogg.XiphComment xiph)
                xiph.SetField("BARCODE", barcode);
            else if (track.GetTag(TagLib.TagTypes.Id3v2, true) is TagLib.Id3v2.Tag id3)
                TagLib.Id3v2.UserTextInformationFrame.Get(id3, "BARCODE", true).Text = [barcode];
        }
    }

    private static string? Text(JToken? data, string field)
    {
        JToken? value = (data as JObject)?[field];
        if (value == null || value.Type is not (JTokenType.String or JTokenType.Integer))
            return null;

        string text = value.ToString().Trim();
        return text.Length > 0 ? text : null;
    }

    // Deezer keeps a track's mix or edit apart from its title: SNG_TITLE "Watch The Sunrise", VERSION "(Axwell Remode)".
    // Without the version every track of a remix release is tagged with the same title, and Lidarr, which matches
    // tracks by title, can only tell them apart by length.
    internal static string TrackTitle(JToken data)
    {
        string title = data["SNG_TITLE"]!.ToString();
        string? version = data["VERSION"]?.ToString().Trim();

        return string.IsNullOrEmpty(version) ? title : $"{title} {version}";
    }

    // reads the year from a yyyy-MM-dd date, treating 0000 and anything unparseable as missing
    internal static uint? ParseYear(JToken? date)
    {
        string? value = date?.ToString();
        if (value == null || value.Length < 4)
            return null;

        return uint.TryParse(value.AsSpan(0, 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint year) && year > 0 ? year : null;
    }

    private static uint? ParsePositive(JToken? number)
    {
        return uint.TryParse(number?.ToString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint value) && value > 0 ? value : null;
    }

    private List<SyncLyrics> ParseSyncedLyrics(string syncedLyrics)
    {
        var lyrics = new List<SyncLyrics>();
        var lines = syncedLyrics.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            var match = Regex.Match(line, @"\[(\d{2}:\d{2}\.\d{2})\](.*)");
            if (match.Success)
            {
                var timestamp = match.Groups[1].Value;
                var text = match.Groups[2].Value.Trim();
                var milliseconds = TimeSpan.ParseExact(timestamp, "mm\\:ss\\.ff", null).TotalMilliseconds;
                lyrics.Add(new SyncLyrics { LrcTimestamp = $"[{timestamp}]", Line = text, Milliseconds = milliseconds.ToString() });
            }
        }

        return lyrics;
    }
}
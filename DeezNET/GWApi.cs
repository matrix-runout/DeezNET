using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Text;

namespace DeezNET;

public class GWApi
{
    internal GWApi(HttpClient client, string arl)
    {
        _client = client;
        _arl = arl;
        _apiToken = "null"; // this doesn't necessarily need to be null; used for deezer.getUserData
    }

    public JToken? ActiveUserData { get => _activeUserData; }

    internal string _arl;
    internal string _apiToken;
    private readonly HttpClient _client;
    private JToken? _activeUserData;

    private const string USER_DATA_METHOD = "deezer.getUserData";
    private const int MAX_TOKEN_RETRIES = 1;
    private static readonly TimeSpan TOKEN_RETRY_DELAY = TimeSpan.FromSeconds(2);
    private const int MAX_NETWORK_RETRIES = 2;

    // the wait before a request that failed on the network is sent again; the second wait is twice as long
    internal TimeSpan NetworkRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    // one refresh at a time; concurrent downloads that all hit an expired session would otherwise each call
    // deezer.getUserData at once, which is the kind of burst that gets an ARL flagged
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private long _tokenVersion;

    // incremented after each successful refresh, so callers can tell whether their token is still the current one
    internal long TokenVersion => Interlocked.Read(ref _tokenVersion);

    /// <summary>
    /// Refreshes the API token and user data.
    /// </summary>
    /// <param name="token">Cancels the operation.</param>
    /// <param name="force">Refresh even if another caller already refreshed, such as after the ARL changes.</param>
    /// <param name="staleVersion">The <see cref="TokenVersion"/> the caller's failed request used. Defaults to the current version.</param>
    internal async Task SetToken(CancellationToken token = default, bool force = false, long? staleVersion = null)
    {
        if (string.IsNullOrEmpty(_arl))
            return;

        long versionSeen = staleVersion ?? TokenVersion;
        await _tokenLock.WaitAsync(token);
        try
        {
            // a caller refreshing a stale token can reuse a refresh that finished after its request was sent
            if (!force && TokenVersion != versionSeen)
                return;

            JToken userData = await GetUserData(token);
            _activeUserData = userData;
            _apiToken = userData["checkForm"]!.ToString();
            Interlocked.Increment(ref _tokenVersion);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<JToken> GetUserData(CancellationToken token = default) => await Call(USER_DATA_METHOD, needsArl: true, token: token);

    public async Task<JToken> GetUserProfilePage(long userId, string tab, int limit = 10, CancellationToken token = default) => await Call("deezer.pageProfile", new()
    {
        ["USER_ID"] = userId,
        ["tab"] = tab,
        ["nb"] = limit
    }, token: token);

    public async Task<JToken> GetUserFavoriteIds(int limit = 10000, int start = 0, string? checksum = null, CancellationToken token = default) => await Call("song.getFavoriteIds", new()
    {
        ["start"] = start,
        ["checksum"] = checksum,
        ["nb"] = limit
    }, token: token);

    public async Task<JToken> GetChildAccounts(CancellationToken token = default) => await Call("deezer.getChildAccounts", token: token);

    public async Task<JToken> GetTrackPage(long songId, CancellationToken token = default) => (await Call("deezer.pageTrack", new() { ["SNG_ID"] = songId }, token: token));

    public async Task<JToken> GetTrack(long songId, CancellationToken token = default) => await Call("song.getData", new()
    {
        ["SNG_ID"] = songId
    }, token: token);

    public async Task<JToken> GetTracks(long[] songIds, CancellationToken token = default) => await Call("song.getListData", new()
    {
        ["SNG_IDS"] = new JArray(songIds)
    }, token: token);

    public async Task<JToken> GetTrackLyrics(long songId, CancellationToken token = default) => await Call("song.getLyrics", new()
    {
        ["SNG_ID"] = songId
    }, token: token);

    // 'us' is not a language, i know, but it is what deezer sends to the endpoint apparently
    // it doesn't seem to change much anyway, the Accept-Language header seems to be used instead
    public async Task<JToken> GetAlbumPage(long albumId, CancellationToken token = default) => (await Call("deezer.pageAlbum", new() { ["ALB_ID"] = albumId, ["LANG"] = "us" }, token: token));

    public async Task<JToken> GetAlbum(long albId, CancellationToken token = default) => await Call("album.getData", new()
    {
        ["ALB_ID"] = albId
    }, token: token);

    public async Task<JToken> GetAlbumTracks(long albId, CancellationToken token = default) => await Call("song.getListByAlbum", new()
    {
        ["ALB_ID"] = albId,
        ["nb"] = -1,
    }, token: token);

    public async Task<JToken> GetArtistPage(long artistId, CancellationToken token = default) => (await Call("deezer.pageArtist", new() { ["ART_ID"] = artistId, ["LANG"] = "us" }, token: token));

    public async Task<JToken> GetArtist(long artId, CancellationToken token = default) => await Call("artist.getData", new()
    {
        ["ART_ID"] = artId
    }, token: token);

    public async Task<JToken> GetArtistTopTracks(long artId, int limit = 100, CancellationToken token = default) => await Call("artist.getTopTrack", new()
    {
        ["ART_ID"] = artId,
        ["nb"] = limit
    }, token: token);

    public async Task<JToken> GetArtistDiscography(long artId, int index = 0, int limit = 25, CancellationToken token = default) => await Call("artist.getDiscography", new()
    {
        ["ART_ID"] = artId,
        ["discography_mode"] = "all",
        ["nb"] = limit,
        ["nb_songs"] = 0,
        ["start"] = index,
    }, token: token);

    public async Task<JToken> GetPlaylistPage(long playlistId, CancellationToken token = default) => await Call("deezer.pagePlaylist", new()
    {
        ["PLAYLIST_ID"] = playlistId,
        ["lang"] = "en"
    }, token: token);

    public async Task<JToken> GetPlaylistTracks(long playlistId, CancellationToken token = default) => await Call("playlist.getSongs", new()
    {
        ["PLAYLIST_ID"] = playlistId,
        ["nb"] = -1
    }, token: token);

    public async Task<JToken> CreatePlaylist(string title, string description, long[] trackIds, PlaylistStatus status = PlaylistStatus.PUBLIC, CancellationToken token = default) => await Call("playlist.create", new()
    {
        ["title"] = title,
        ["description"] = description,
        ["status"] = (int)status,
        ["songs"] = new JArray(trackIds.Select(t => new JArray(t.ToString(), 0)))
    }, token: token);

    public async Task<JToken> EditPlaylist(long playlistId, string title, PlaylistStatus status, string description, long[] trackIds, CancellationToken token = default) => await Call("playlist.update", new()
    {
        ["PLAYLIST_ID"] = playlistId,
        ["title"] = title,
        ["description"] = description,
        ["status"] = (int)status,
        ["songs"] = new JArray(trackIds.Select(t => new JArray(t.ToString(), 0)))
    }, token: token);

    public async Task<JToken> AddSongsToPlaylist(long playlistId, long[] trackIds, int offset = -1, CancellationToken token = default) => await Call("playlist.addSongs", new()
    {
        ["PLAYLIST_ID"] = playlistId,
        ["songs"] = new JArray(trackIds.Select(t => new JArray(t.ToString(), 0))),
        ["offset"] = offset
    }, token: token);

    public async Task<JToken> AddSongToPlaylist(long playlistId, long trackId, int offset = -1, CancellationToken token = default) => await AddSongsToPlaylist(playlistId, [trackId], offset, token);

    public async Task<JToken> RemoveSongsFromPlaylist(long playlistId, long[] trackIds, CancellationToken token = default) => await Call("playlist.deleteSongs", new()
    {
        ["PLAYLIST_ID"] = playlistId,
        ["songs"] = new JArray(trackIds.Select(t => new JArray(t.ToString(), 0))),
    }, token: token);

    public async Task<JToken> RemoveSongFromPlaylist(long playlistId, long trackId, CancellationToken token = default) => await RemoveSongsFromPlaylist(playlistId, [trackId], token);

    public async Task<JToken> DeletePlaylist(long playlistId, CancellationToken token = default) => await Call("playlist.delete", new()
    {
        ["PLAYLIST_ID"] = playlistId
    }, token: token);

    public async Task<JToken> AddSongToFavorites(long songId, CancellationToken token = default) => await Call("favorite_song.add", new()
    {
        ["SNG_ID"] = songId
    }, token: token);

    public async Task<JToken> RemoveSongToFavorites(long songId, CancellationToken token = default) => await Call("favorite_song.remove", new()
    {
        ["SNG_ID"] = songId
    }, token: token);

    public async Task<JToken> AddAlbumToFavorites(long albumId, CancellationToken token = default) => await Call("album.addFavorite", new()
    {
        ["ALB_ID"] = albumId
    }, token: token);

    public async Task<JToken> RemoveAlbumToFavorites(long albumId, CancellationToken token = default) => await Call("album.deleteFavorite", new()
    {
        ["ALB_ID"] = albumId
    }, token: token);

    public async Task<JToken> AddArtistToFavorites(long artistId, CancellationToken token = default) => await Call("artist.addFavorite", new()
    {
        ["ART_ID"] = artistId
    }, token: token);

    public async Task<JToken> RemoveArtistToFavorites(long artistId, CancellationToken token = default) => await Call("artist.deleteFavorite", new()
    {
        ["ART_ID"] = artistId
    }, token: token);

    public async Task<JToken> AddPlaylistToFavorites(long playlistId, CancellationToken token = default) => await Call("playlist.addFavorite", new()
    {
        ["PARENT_PLAYLIST_ID"] = playlistId
    }, token: token);

    public async Task<JToken> RemovePlaylistToFavorites(long playlistId, CancellationToken token = default) => await Call("playlist.deleteFavorite", new()
    {
        ["PLAYLIST_ID"] = playlistId
    }, token: token);

    public async Task<JToken> GetPage(string page, CancellationToken token = default) => await Call("page.get", parameters: new()
    {
        { "gateway_input", new JObject()
            {
                ["PAGE"] = page,
                ["VERSION"] = "2.3",
                ["SUPPORT"] = new JObject()
                {
                    ["grid"] = new JArray()
                    {
                        "channel",
                        "album"
                    },
                    ["horizontal-grid"] = new JArray()
                    {
                        "album"
                    }
                },
                ["LANG"] = "us"
            }.ToString()
        }
    }, token: token);

    public async Task<JToken> Search(string query, int index = 0, int limit = 10, bool suggest = true, bool artistSuggest = true, bool topTracks = true, CancellationToken token = default) => await Call("deezer.pageSearch", new()
    {
        ["query"] = query,
        ["start"] = index,
        ["nb"] = limit,
        ["suggest"] = suggest,
        ["artist_suggest"] = artistSuggest,
        ["top_tracks"] = topTracks,
    }, token: token);

    public async Task<JToken> SearchMusic(string query, string type, int index = 0, int limit = 10, CancellationToken token = default) => await Call("search.music", new()
    {
        ["query"] = query,
        ["start"] = index,
        ["nb"] = limit,
        ["output"] = type,
        ["filter"] = "ALL"
    }, token: token);

    private async Task<JToken> Call(string method, JObject? args = null, Dictionary<string, string>? parameters = null, bool needsArl = false, CancellationToken token = default, int tokenRetries = 0, int networkRetries = 0, bool redirected = false)
    {
        if (string.IsNullOrEmpty(_arl))
            throw new InvalidARLException("A GWApi method is attempting to be called without being provided an ARL.");

        parameters ??= [];
        long tokenVersion = TokenVersion;
        parameters["api_version"] = "1.0";
        parameters["api_token"] = _apiToken;
        parameters["input"] = "3";
        parameters["method"] = method;

        string body = args?.ToString() ?? "";
        StringContent stringContent = new(body);

        StringBuilder stringBuilder = new("https://www.deezer.com/ajax/gw-light.php");
        for (int i = 0; i < parameters.Count; i++)
        {
            string start = i == 0 ? "?" : "&";
            string key = WebUtility.UrlEncode(parameters.ElementAt(i).Key);
            string value = WebUtility.UrlEncode(parameters.ElementAt(i).Value);
            stringBuilder.Append(start + key + "=" + value);
        }

        string url = stringBuilder.ToString();

        HttpRequestMessage request = new(HttpMethod.Post, url)
        {
            Content = stringContent
        };

        if (needsArl)
            request.Headers.Add("Cookie", "arl=" + _arl);

        // A dropped connection or a failing gateway is usually gone a moment later. Only requests that read are sent
        // again: one that changes a playlist or a favourite may have gone through before the connection failed.
        bool canRetry = IsRead(method) && networkRetries < MAX_NETWORK_RETRIES;
        string resp;
        try
        {
            using HttpResponseMessage response = await _client.SendAsync(request, token);
            if (canRetry && (int)response.StatusCode >= 500)
                throw new HttpRequestException($"The Deezer gateway returned {(int)response.StatusCode} {response.ReasonPhrase} for {method}.");

            resp = await response.Content.ReadAsStringAsync(token);
        }
        catch (Exception e) when (canRetry && e is HttpRequestException or IOException)
        {
            await Task.Delay(NetworkRetryDelay * (networkRetries + 1), token);
            return await Call(method, args, parameters, needsArl, token, tokenRetries, networkRetries + 1, redirected);
        }

        JObject json = JObject.Parse(resp);

        JToken? error = json["error"];
        if (error != null && error.Any())
        {
            if (error["VALID_TOKEN_REQUIRED"] != null || error["GATEWAY_ERROR"] != null)
            {
                // retrying without a limit hammers Deezer when the ARL is dead, which is a quick way to get it flagged
                if (tokenRetries >= MAX_TOKEN_RETRIES)
                    throw new InvalidARLException($"Deezer rejected the session for {method} after refreshing the API token. The ARL may be invalid or expired. Response: {error}");

                await Task.Delay(TOKEN_RETRY_DELAY, token);

                // SetToken calls deezer.getUserData, so refreshing from inside that call would recurse (and deadlock on
                // the token lock); other calls reuse a refresh that another caller made after this request was sent
                if (method != USER_DATA_METHOD)
                    await SetToken(token, staleVersion: tokenVersion);

                return await Call(method, args, parameters, needsArl, token, tokenRetries + 1, networkRetries, redirected);
            }

            // Deezer answers a request for something it has replaced with an error and the arguments to ask with
            // instead, such as the ID a track now has. One redirect only, and only for requests that read.
            if (!redirected && args != null && IsRead(method) && (json["payload"] as JObject)?["FALLBACK"] is JObject replacement && replacement.HasValues)
            {
                JObject redirectedArgs = (JObject)args.DeepClone();
                foreach (JProperty argument in replacement.Properties())
                    redirectedArgs[argument.Name] = argument.Value.DeepClone();

                return await Call(method, redirectedArgs, parameters, needsArl, token, tokenRetries, networkRetries, true);
            }

            if (error["DATA_ERROR"] != null)
                throw new InvalidIDException("The given ID is not valid. It either does not exist or is not for the requested content type.");

            throw new APIException(error.ToString());
        }

        return json["results"]!;
    }

    // whether a gateway method only reads: the pages, the get methods and the searches
    internal static bool IsRead(string method)
    {
        return method.Contains(".page", StringComparison.Ordinal) || method.Contains(".get", StringComparison.Ordinal) || method.StartsWith("search.", StringComparison.Ordinal);
    }
}
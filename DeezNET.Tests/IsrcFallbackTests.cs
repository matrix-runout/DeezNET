using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Shouldly;

namespace DeezNET.Tests
{
    // a track with no source and no fallback is looked for by ISRC on the other albums Deezer lists it under
    public class IsrcFallbackTests
    {
        private static Downloader DownloaderFor(FakeDeezer deezer)
        {
            HttpClient client = new(deezer);
            return new Downloader(client, new GWApi(client, "arl"), new PublicApi(client));
        }

        [Fact]
        public async Task ATrackWithNoSourceDownloadsTheSameRecordingFromAnotherAlbum()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", alternativeAlbums: [20]);
            deezer.AddTrack(2, isrc: "GBABC2400001", audio: "reissue");
            deezer.AddAlbum(20, (5, "GBABC2400009"), (2, "GBABC2400001"));

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("reissue");
            deezer.AlbumCalls.ShouldBe([20]);
        }

        [Fact]
        public async Task ATrackWithASourceDoesNotLookAtOtherAlbums()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", audio: "original", alternativeAlbums: [20]);
            deezer.AddAlbum(20, (2, "GBABC2400001"));

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("original");
            deezer.AlbumCalls.ShouldBeEmpty();
        }

        [Fact]
        public async Task TheTracksOwnFallbackIsTriedBeforeOtherAlbums()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", fallback: 3, alternativeAlbums: [20]);
            deezer.AddTrack(3, audio: "fallback");
            deezer.AddAlbum(20, (2, "GBABC2400001"));

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("fallback");
            deezer.AlbumCalls.ShouldBeEmpty();
        }

        [Fact]
        public async Task AnAlbumWithoutTheRecordingIsPassedOver()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", alternativeAlbums: [20, 21]);
            deezer.AddTrack(2, isrc: "GBABC2400001", audio: "second album");
            deezer.AddAlbum(20, (5, "GBABC2400009"));
            deezer.AddAlbum(21, (2, "gbabc2400001"));

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("second album");
        }

        [Fact]
        public async Task AnAlbumDeezerCannotShowIsPassedOver()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", alternativeAlbums: [99, 21]);
            deezer.AddTrack(2, isrc: "GBABC2400001", audio: "second album");
            deezer.AddAlbum(21, (2, "GBABC2400001"));

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("second album");
        }

        [Fact]
        public async Task OnlyTheFirstThreeAlbumsAreRead()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", alternativeAlbums: [20, 21, 22, 23, 24]);
            for (int album = 20; album <= 24; album++)
                deezer.AddAlbum(album, (5, "GBABC2400009"));

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            deezer.AlbumCalls.ShouldBe([20, 21, 22]);
        }

        [Fact]
        public async Task TheAlbumsAreReadOnceForAllBitrates()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", alternativeAlbums: [20]);
            deezer.AddTrack(2, isrc: "GBABC2400001", audio: "lower", onlyAt: Bitrate.MP3_128);
            deezer.AddAlbum(20, (2, "GBABC2400001"));

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("lower");
            deezer.AlbumCalls.ShouldBe([20]);
            deezer.PageCalls.ShouldBe([1, 2]);
        }

        [Fact]
        public async Task OtherAlbumsAreOnlyReadOnceEveryBitrateHasFailed()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", audio: "lower", alternativeAlbums: [20], onlyAt: Bitrate.MP3_128);
            deezer.AddTrack(2, isrc: "GBABC2400001", audio: "reissue");
            deezer.AddAlbum(20, (2, "GBABC2400001"));

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("lower");
            deezer.AlbumCalls.ShouldBeEmpty();
            deezer.PageCalls.ShouldBe([1]);
        }

        [Fact]
        public async Task TheAlternativeIsAskedForAtTheRequestedBitrateFirst()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", alternativeAlbums: [20]);
            deezer.AddTrack(2, isrc: "GBABC2400001", audio: "reissue");
            deezer.AddAlbum(20, (2, "GBABC2400001"));

            await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            deezer.MediaCalls.ShouldBe([(1, "FLAC"), (1, "MP3_320"), (1, "MP3_128"), (2, "FLAC")]);
        }

        [Fact]
        public async Task AnAlternativeOfADifferentLengthIsNotTheSameRecording()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", alternativeAlbums: [20]);
            deezer.AddTrack(2, isrc: "GBABC2400001", audio: "radio edit");
            deezer.AddAlbum(20, (2, "GBABC2400001"));
            deezer.Durations[1] = 240;
            deezer.Durations[2] = 195;

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            deezer.MediaCalls.ShouldBe([(1, "MP3_320")]);
        }

        [Theory]
        [InlineData("240", "240", true)]
        [InlineData("240", "242", true)]
        [InlineData("240", "238", true)]
        [InlineData("240", "243", false)]
        [InlineData("240", "195", false)]
        [InlineData("240", null, true)]
        [InlineData(null, "240", true)]
        [InlineData("soon", "240", true)]
        public void ALengthWithinTwoSecondsIsTheSameRecording(string? length, string? other, bool expected)
        {
            Downloader.IsSameLength(new JObject { ["DURATION"] = length }, new JObject { ["DURATION"] = other }).ShouldBe(expected);
        }

        [Fact]
        public async Task ATrackWithoutAnIsrcDoesNotLookAtOtherAlbums()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, alternativeAlbums: [20]);
            deezer.AddAlbum(20, (2, ""));

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            error.Message.ShouldContain("Track ID 1 ");
            deezer.PageCalls.ShouldBe([1]);
        }

        [Fact]
        public async Task AnAlternativeWithNoSourceEitherReportsTheRequestedTrack()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", alternativeAlbums: [20]);
            deezer.AddTrack(2, isrc: "GBABC2400001");
            deezer.AddAlbum(20, (2, "GBABC2400001"));

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            error.Message.ShouldContain("Track ID 1 ");
            error.Message.ShouldContain("2002");
        }

        [Fact]
        public void OnlyAlbumsTheAccountCanPlayAreAlternatives()
        {
            JObject page = JObject.Parse("""
                {
                    "DATA": { "ALB_ID": "10" },
                    "ISRC": { "data": [
                        { "ALB_ID": "10", "RIGHTS": { "STREAM_ADS_AVAILABLE": true } },
                        { "ALB_ID": "20", "RIGHTS": { "STREAM_ADS_AVAILABLE": true } },
                        { "ALB_ID": "21", "RIGHTS": { "STREAM_SUB_AVAILABLE": 1 } },
                        { "ALB_ID": "22", "RIGHTS": { "STREAM_ADS_AVAILABLE": false, "STREAM_SUB_AVAILABLE": "0" } },
                        { "ALB_ID": "23", "RIGHTS": [] },
                        { "ALB_ID": "24" },
                        { "ALB_ID": "20", "RIGHTS": { "STREAM_SUB_AVAILABLE": true } },
                        { "ALB_ID": "x", "RIGHTS": { "STREAM_SUB_AVAILABLE": true } },
                        "odd"
                    ] }
                }
                """);

            Downloader.GetAlternativeAlbumIds(page).ShouldBe([20L, 21L]);
        }

        [Theory]
        [InlineData("""{}""")]
        [InlineData("""{"ISRC":[]}""")]
        [InlineData("""{"ISRC":{"data":null}}""")]
        [InlineData("""{"ISRC":"GBABC2400001"}""")]
        public void APageWithoutAListOfAlbumsHasNoAlternatives(string page)
        {
            Downloader.GetAlternativeAlbumIds(JObject.Parse(page)).ShouldBeEmpty();
        }

        [Fact]
        public void TheTrackItselfIsNotItsOwnAlternative()
        {
            JObject album = JObject.Parse("""{"SONGS":{"data":[{"SNG_ID":"1","ISRC":"GBABC2400001"},{"SNG_ID":"2","ISRC":"GBABC2400001"}]}}""");

            Downloader.FindTrackByIsrc(album, "GBABC2400001", 1).ShouldBe(2);
            Downloader.FindTrackByIsrc(album, "GBABC2400001", 2).ShouldBe(1);
            Downloader.FindTrackByIsrc(album, "", 1).ShouldBeNull();
            Downloader.FindTrackByIsrc(new JObject(), "GBABC2400001", 1).ShouldBeNull();
        }

        // the gateway, the media endpoint and the CDN; a track's token is "token" followed by its ID
        private sealed class FakeDeezer : HttpMessageHandler
        {
            private readonly Dictionary<long, (string? audio, string? isrc, long? fallback, long[] albums, Bitrate? onlyAt)> _tracks = [];
            private readonly Dictionary<long, (long id, string isrc)[]> _albums = [];

            public List<long> PageCalls { get; } = [];
            public List<long> AlbumCalls { get; } = [];
            public List<(long id, string format)> MediaCalls { get; } = [];
            public Dictionary<long, int> Durations { get; } = [];

            public void AddTrack(long id, string? isrc = null, string? audio = null, long? fallback = null, long[]? alternativeAlbums = null, Bitrate? onlyAt = null) => _tracks[id] = (audio, isrc, fallback, alternativeAlbums ?? [], onlyAt);

            public void AddAlbum(long id, params (long id, string isrc)[] songs) => _albums[id] = songs;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Uri uri = request.RequestUri!;

                if (uri.Host == "cdn.test")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_tracks[long.Parse(uri.Segments[^1])].audio!) };

                string requestBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

                if (uri.Host == "media.deezer.com")
                {
                    JObject media = JObject.Parse(requestBody);
                    long id = long.Parse(media["track_tokens"]![0]!.ToString()["token".Length..]);
                    string format = media["media"]![0]!["formats"]![0]!["format"]!.ToString();
                    var track = _tracks[id];
                    MediaCalls.Add((id, format));

                    return track.audio != null && (track.onlyAt == null || track.onlyAt.ToString() == format)
                        ? Json($$"""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/{{id}}"}]}]}]}""")
                        : Json("""{"data":[{"errors":[{"code":2002,"message":"Track token has no sufficient rights on requested media"}]}]}""");
                }

                string? method = HttpUtility.ParseQueryString(uri.Query)["method"];
                if (method == "deezer.getUserData")
                    return Json("""{"error":[],"results":{"checkForm":"fresh","USER":{"USER_ID":1,"OPTIONS":{"license_token":"license"}}}}""");

                if (method == "deezer.pageTrack")
                {
                    long id = JObject.Parse(requestBody)["SNG_ID"]!.Value<long>();
                    PageCalls.Add(id);
                    var track = _tracks[id];

                    JObject data = new()
                    {
                        ["SNG_ID"] = id.ToString(),
                        ["ALB_ID"] = "10",
                        ["TRACK_TOKEN"] = $"token{id}",
                        ["FALLBACK"] = track.fallback != null ? new JObject { ["SNG_ID"] = track.fallback.ToString() } : new JArray(),
                    };
                    if (track.isrc != null)
                        data["ISRC"] = track.isrc;
                    if (Durations.TryGetValue(id, out int duration))
                        data["DURATION"] = duration.ToString();

                    JObject results = new()
                    {
                        ["DATA"] = data,
                        ["ISRC"] = new JObject { ["data"] = new JArray(track.albums.Select(a => new JObject { ["ALB_ID"] = a.ToString(), ["RIGHTS"] = new JObject { ["STREAM_SUB_AVAILABLE"] = true } })) },
                    };

                    return Json(new JObject { ["error"] = new JArray(), ["results"] = results }.ToString());
                }

                if (method == "deezer.pageAlbum")
                {
                    long id = JObject.Parse(requestBody)["ALB_ID"]!.Value<long>();
                    AlbumCalls.Add(id);

                    if (!_albums.TryGetValue(id, out var songs))
                        return Json("""{"error":{"DATA_ERROR":"Album not found"},"results":{}}""");

                    JArray list = new(songs.Select(s => new JObject { ["SNG_ID"] = s.id.ToString(), ["ISRC"] = s.isrc }));
                    return Json(new JObject { ["error"] = new JArray(), ["results"] = new JObject { ["DATA"] = new JObject { ["ALB_ID"] = id.ToString() }, ["SONGS"] = new JObject { ["data"] = list } } }.ToString());
                }

                throw new InvalidOperationException($"Unexpected request to {uri}");
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}

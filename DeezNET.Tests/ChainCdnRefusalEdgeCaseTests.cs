using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Shouldly;

namespace DeezNET.Tests
{
    // what a download does when the CDN answers for a file with an error status partway down the bitrates
    public class ChainCdnRefusalEdgeCaseTests
    {
        private static Downloader DownloaderFor(FakeDeezer deezer)
        {
            HttpClient client = new(deezer);
            return new Downloader(client, new GWApi(client, "arl"), new PublicApi(client));
        }

        // FLAC has no source, the CDN refuses MP3 320, MP3 128 has no source. The only file Deezer offered was the one
        // the CDN refused, so the error should still say so.
        [Fact]
        public async Task ACdnRefusalFollowedByNoSourceIsStillReported()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, Bitrate.MP3_320);
            deezer.CdnStatus["1/MP3_320"] = HttpStatusCode.Forbidden;

            Exception error = await Should.ThrowAsync<Exception>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            deezer.MediaCalls.ShouldBe([(1, "FLAC"), (1, "MP3_320"), (1, "MP3_128")]);
            error.Message.ShouldContain("403");
        }

        // A 503 is the CDN being unavailable, not the CDN refusing the file. A retry would have got MP3 320.
        [Theory]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData(HttpStatusCode.TooManyRequests)]
        public async Task ATransientCdnErrorBelowTheRequestedBitrateDoesNotDowngrade(HttpStatusCode status)
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, Bitrate.MP3_320, Bitrate.MP3_128);
            deezer.CdnStatus["1/MP3_320"] = status;

            await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));
        }

        // a refusal at the last bitrate leaves the same recording on another album its turn
        [Fact]
        public async Task ACdnRefusalAtTheLastBitrateStillLooksAtOtherAlbums()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", albums: [20], available: [Bitrate.MP3_128]);
            deezer.AddTrack(2, isrc: "GBABC2400001", available: [Bitrate.FLAC]);
            deezer.AddAlbum(20, (2, "GBABC2400001"));
            deezer.CdnStatus["1/MP3_128"] = HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("2 FLAC");
        }

        // the CDN refuses the first other album's copy: the next album's copy is tried at the same bitrate
        [Fact]
        public async Task ARefusedAlternativeLeavesTheNextOneItsTurn()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", albums: [20, 21]);
            deezer.AddTrack(2, isrc: "GBABC2400001", available: [Bitrate.FLAC]);
            deezer.AddTrack(3, isrc: "GBABC2400001", available: [Bitrate.FLAC]);
            deezer.AddAlbum(20, (2, "GBABC2400001"));
            deezer.AddAlbum(21, (3, "GBABC2400001"));
            deezer.CdnStatus["2/FLAC"] = HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("3 FLAC");
            deezer.CdnCalls.ShouldBe(["2/FLAC", "3/FLAC"]);
            deezer.MediaCalls.Count(c => c == (2, "FLAC")).ShouldBe(1);
        }

        // a server error for an alternative is not a refusal, so it is reported and the next album is not asked
        [Fact]
        public async Task AServerErrorForAnAlternativeDoesNotMoveToTheNextOne()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", albums: [20, 21]);
            deezer.AddTrack(2, isrc: "GBABC2400001", available: [Bitrate.FLAC]);
            deezer.AddTrack(3, isrc: "GBABC2400001", available: [Bitrate.FLAC]);
            deezer.AddAlbum(20, (2, "GBABC2400001"));
            deezer.AddAlbum(21, (3, "GBABC2400001"));
            deezer.CdnStatus["2/FLAC"] = HttpStatusCode.ServiceUnavailable;

            await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC));

            deezer.CdnCalls.ShouldBe(["2/FLAC"]);
        }

        // After a refusal below the requested bitrate the second pass asks only the alternative, and each refused file
        // is requested from the CDN once. The error is the first refusal.
        [Fact]
        public async Task TheSecondPassDoesNotAskForTheRefusedFileAgain()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", albums: [20], available: [Bitrate.MP3_320]);
            deezer.AddTrack(2, isrc: "GBABC2400001", available: [Bitrate.MP3_320]);
            deezer.AddAlbum(20, (2, "GBABC2400001"));
            deezer.CdnStatus["1/MP3_320"] = HttpStatusCode.Forbidden;
            deezer.CdnStatus["2/MP3_320"] = HttpStatusCode.Forbidden;

            APIException error = await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            deezer.MediaCalls.ShouldBe([(1, "FLAC"), (1, "MP3_320"), (1, "MP3_128"), (2, "FLAC"), (2, "MP3_320"), (2, "MP3_128")]);
            deezer.CdnCalls.ShouldBe(["1/MP3_320", "2/MP3_320"]);
            deezer.PageCalls.ShouldBe([1, 2]);
            deezer.AlbumCalls.ShouldBe([20]);
            error.Message.ShouldContain("403 Forbidden for track ID 1 at bitrate MP3_320");
        }

        // a refusal below the requested bitrate, nothing lower, and the alternative has the file.
        [Fact]
        public async Task ARefusalBelowTheRequestedBitrateStillReachesTheAlternative()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", albums: [20], available: [Bitrate.MP3_320]);
            deezer.AddTrack(2, isrc: "GBABC2400001", available: [Bitrate.MP3_320]);
            deezer.AddAlbum(20, (2, "GBABC2400001"));
            deezer.CdnStatus["1/MP3_320"] = HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("2 MP3_320");
            deezer.CdnCalls.ShouldBe(["1/MP3_320", "2/MP3_320"]);
        }

        // the track's files refused at every bitrate below the requested one: the other album has it
        [Fact]
        public async Task EveryLowerBitrateRefusedDownloadsFromTheOtherAlbum()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: "GBABC2400001", albums: [20], available: [Bitrate.MP3_320, Bitrate.MP3_128]);
            deezer.AddTrack(2, isrc: "GBABC2400001", available: [Bitrate.FLAC, Bitrate.MP3_320, Bitrate.MP3_128]);
            deezer.AddAlbum(20, (2, "GBABC2400001"));
            deezer.CdnStatus["1/MP3_320"] = HttpStatusCode.Forbidden;
            deezer.CdnStatus["1/MP3_128"] = HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("2 FLAC");
            deezer.CdnCalls.ShouldBe(["1/MP3_320", "1/MP3_128", "2/FLAC"]);
        }

        // an upward fallback (MP3 128 falling back to MP3 320) refused by the CDN does not come back down.
        [Fact]
        public async Task ARefusedUpwardFallbackIsAnError()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, Bitrate.MP3_320);
            deezer.CdnStatus["1/MP3_320"] = HttpStatusCode.Forbidden;

            APIException error = await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_128, Bitrate.MP3_320));

            deezer.MediaCalls.ShouldBe([(1, "MP3_128"), (1, "MP3_320")]);
            error.Message.ShouldContain("MP3_320");
        }

        // the refusal recorded for one replacement does not outlive the bitrate it was for.
        [Fact]
        public async Task AReplacementsRefusalIsNotCarriedToTheNextBitrate()
        {
            FakeDeezer deezer = new() { ListSizes = true };
            deezer.AddTrack(1, fallback: 2);
            deezer.AddTrack(2, available: [Bitrate.FLAC]);
            deezer.NoRights.Add((2, "FLAC"));

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            error.Message.ShouldContain("MP3_128");
            error.Message.ShouldNotContain("A replacement for it failed");
        }

        // a later replacement that works leaves no trace of the earlier one's refusal.
        [Fact]
        public async Task ARefusedReplacementFollowedByAWorkingOneDownloads()
        {
            FakeDeezer deezer = new() { ListSizes = true };
            deezer.AddTrack(1, fallback: 2);
            deezer.AddTrack(2, fallback: 3, available: [Bitrate.FLAC]);
            deezer.AddTrack(3, available: [Bitrate.FLAC]);
            deezer.NoRights.Add((2, "FLAC"));

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC);

            Encoding.UTF8.GetString(audio).ShouldBe("3 FLAC");
        }

        // the gateway, the media endpoint and the CDN; a track's token is "token" followed by its ID, and its audio is
        // its ID followed by the bitrate it was served at
        private sealed class FakeDeezer : HttpMessageHandler
        {
            private readonly Dictionary<long, (Bitrate[] available, long? fallback, string? isrc, long[] albums)> _tracks = [];
            private readonly Dictionary<long, (long id, string isrc)[]> _albums = [];

            public bool ListSizes { get; init; }
            public List<(long id, string format)> MediaCalls { get; } = [];
            public List<string> CdnCalls { get; } = [];
            public List<long> PageCalls { get; } = [];
            public List<long> AlbumCalls { get; } = [];
            public Dictionary<string, HttpStatusCode> CdnStatus { get; } = [];
            public HashSet<(long id, string format)> NoRights { get; } = [];

            public void AddTrack(long id, params Bitrate[] available) => _tracks[id] = (available, null, null, []);

            public void AddTrack(long id, long? fallback = null, string? isrc = null, long[]? albums = null, Bitrate[]? available = null) => _tracks[id] = (available ?? [], fallback, isrc, albums ?? []);

            public void AddAlbum(long id, params (long id, string isrc)[] songs) => _albums[id] = songs;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Uri uri = request.RequestUri!;

                if (uri.Host == "cdn.test")
                {
                    string path = uri.AbsolutePath.TrimStart('/');
                    CdnCalls.Add(path);
                    return CdnStatus.TryGetValue(path, out HttpStatusCode status)
                        ? new HttpResponseMessage(status)
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(path.Replace('/', ' ')) };
                }

                string requestBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

                if (uri.Host == "media.deezer.com")
                {
                    JObject media = JObject.Parse(requestBody);
                    long id = long.Parse(media["track_tokens"]![0]!.ToString()["token".Length..]);
                    string format = media["media"]![0]!["formats"]![0]!["format"]!.ToString();
                    MediaCalls.Add((id, format));

                    return _tracks[id].available.Any(b => b.ToString() == format) && !NoRights.Contains((id, format))
                        ? Json($$"""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/{{id}}/{{format}}"}]}]}]}""")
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

                    if (ListSizes)
                    {
                        foreach (Bitrate bitrate in Enum.GetValues<Bitrate>())
                            data[$"FILESIZE_{bitrate}"] = track.available.Contains(bitrate) ? "4096" : "0";
                    }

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
                    JArray list = new(_albums[id].Select(s => new JObject { ["SNG_ID"] = s.id.ToString(), ["ISRC"] = s.isrc }));
                    return Json(new JObject { ["error"] = new JArray(), ["results"] = new JObject { ["DATA"] = new JObject { ["ALB_ID"] = id.ToString() }, ["SONGS"] = new JObject { ["data"] = list } } }.ToString());
                }

                throw new InvalidOperationException($"Unexpected request to {uri}");
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}

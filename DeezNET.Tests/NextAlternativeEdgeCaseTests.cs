using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Shouldly;

namespace DeezNET.Tests
{
    // what a download does when the CDN refuses the same recording on another album
    public class NextAlternativeEdgeCaseTests
    {
        private const string Isrc = "GBABC2400001";

        private static Downloader DownloaderFor(FakeDeezer deezer)
        {
            HttpClient client = new(deezer);
            return new Downloader(client, new GWApi(client, "arl"), new PublicApi(client));
        }

        private static FakeDeezer WithAlternatives(params long[] alternatives)
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, isrc: Isrc, albums: alternatives.Select(a => a + 100).ToArray());
            foreach (long id in alternatives)
            {
                deezer.AddTrack(id, isrc: Isrc, available: [Bitrate.FLAC, Bitrate.MP3_320, Bitrate.MP3_128]);
                deezer.AddAlbum(id + 100, (id, Isrc));
            }

            return deezer;
        }

        // the only file Deezer offered was refused by the CDN, single bitrate. The error should be the refusal.
        [Fact]
        public async Task RefusedOnlyAlternative_NoFallback_ErrorIsTheCdnRefusal()
        {
            FakeDeezer deezer = WithAlternatives(2);
            deezer.CdnStatus["2/FLAC"] = HttpStatusCode.Forbidden;

            Exception error = await Should.ThrowAsync<Exception>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC));

            deezer.CdnCalls.ShouldBe(["2/FLAC"]);
            error.Message.ShouldContain("403");
        }

        // the full chain: every alternative file refused at every bitrate.
        [Fact]
        public async Task EveryAlternativeRefusedAtEveryBitrate_ErrorIsTheCdnRefusal()
        {
            FakeDeezer deezer = WithAlternatives(2, 3);
            foreach (long id in new long[] { 2, 3 })
                foreach (string b in new[] { "FLAC", "MP3_320", "MP3_128" })
                    deezer.CdnStatus[$"{id}/{b}"] = HttpStatusCode.Forbidden;

            Exception error = await Should.ThrowAsync<Exception>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            // termination and one CDN request per file
            deezer.CdnCalls.ShouldBe(["2/FLAC", "3/FLAC", "2/MP3_320", "3/MP3_320", "2/MP3_128", "3/MP3_128"]);
            error.Message.ShouldContain("403");
        }

        // an alternative whose media request failed is not asked again after a later alternative is refused
        [Fact]
        public async Task AnAlternativeWhoseMediaRequestFailedIsNotAskedAgain()
        {
            FakeDeezer deezer = WithAlternatives(2, 3, 4);
            deezer.MediaErrors.Add(2);
            deezer.CdnStatus["3/FLAC"] = HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC);

            Encoding.UTF8.GetString(audio).ShouldBe("4 FLAC");
            // GetTrackUrl sends a failing request twice (token refresh), so one visit is 2 calls
            deezer.MediaCalls.Count(c => c == (2, "FLAC")).ShouldBe(2);
        }

        // an alternative whose page cannot be read is not requested again at the same bitrate
        [Fact]
        public async Task AnAlternativeWhosePageFailedIsNotRequestedAgainAtTheSameBitrate()
        {
            FakeDeezer deezer = WithAlternatives(2, 3, 4);
            deezer.PageErrors.Add(2);
            deezer.CdnStatus["3/FLAC"] = HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC);

            Encoding.UTF8.GetString(audio).ShouldBe("4 FLAC");
            deezer.PageCalls.Count(c => c == 2).ShouldBe(1);
        }

        // a 503 for an alternative is still an error when there is a fallback bitrate, so a retry can get the file
        [Fact]
        public async Task AServerErrorForAnAlternativeWithAFallbackIsStillAnError()
        {
            FakeDeezer deezer = WithAlternatives(2, 3);
            deezer.CdnStatus["2/FLAC"] = HttpStatusCode.ServiceUnavailable;

            byte[]? audio = null;
            Exception? error = await Record(async () => audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            string got = audio != null ? Encoding.UTF8.GetString(audio) : "(threw)";
            got.ShouldBe("(threw)", $"CDN calls: {string.Join(", ", deezer.CdnCalls)}");
            error.ShouldBeOfType<APIException>();
        }

        // two albums whose track pages resolve to the same served file: the refused file is requested once.
        [Fact]
        public async Task TwoAlternativesServedAsTheSameFileAreRequestedFromTheCdnOnce()
        {
            FakeDeezer deezer = WithAlternatives(2, 3, 4);
            deezer.ServedAs[3] = 2;
            deezer.CdnStatus["2/FLAC"] = HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC);

            Encoding.UTF8.GetString(audio).ShouldBe("4 FLAC");
            deezer.CdnCalls.ShouldBe(["2/FLAC", "4/FLAC"]);
        }

        // another album lists the track under an ID served as the track's own file, which the CDN already refused
        [Fact]
        public async Task AnAlternativeServedAsTheTracksOwnRefusedFileIsNotRequestedAgain()
        {
            FakeDeezer deezer = WithAlternatives(2, 3);
            deezer.SetAvailable(1, Bitrate.MP3_320);
            deezer.SetAvailable(3, Bitrate.MP3_320);
            deezer.ServedAs[2] = 1;
            deezer.CdnStatus["1/MP3_320"] = HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("3 MP3_320");
            deezer.CdnCalls.ShouldBe(["1/MP3_320", "3/MP3_320"]);
        }

        // an alternative whose page fails says nothing about the file another album serves under that same ID
        [Fact]
        public async Task AnAlternativeServedUnderTheIdOfOneWhosePageFailedIsStillRequested()
        {
            FakeDeezer deezer = WithAlternatives(2, 3);
            deezer.PageErrors.Add(2);
            deezer.ServedAs[3] = 2;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC);

            Encoding.UTF8.GetString(audio).ShouldBe("2 FLAC");
            deezer.CdnCalls.ShouldBe(["2/FLAC"]);
        }

        // a refusal followed by a server error for the next alternative reports the server error
        [Fact]
        public async Task RefusalThenServerError_NoFallback_ReportsTheServerError()
        {
            FakeDeezer deezer = WithAlternatives(2, 3, 4);
            deezer.CdnStatus["2/FLAC"] = HttpStatusCode.Forbidden;
            deezer.CdnStatus["3/FLAC"] = HttpStatusCode.ServiceUnavailable;

            APIException error = await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC));

            deezer.CdnCalls.ShouldBe(["2/FLAC", "3/FLAC"]);
            error.Message.ShouldContain("503");
            error.Message.ShouldContain("served as track ID 3");
        }

        // three refused alternatives, the lower bitrate then serves the first one; every response is disposed
        [Fact]
        public async Task AllRefusedAtFlac_LowerBitrateStartsAgainFromTheFirstAlternative()
        {
            FakeDeezer deezer = WithAlternatives(2, 3, 4);
            foreach (long id in new long[] { 2, 3, 4 })
                deezer.CdnStatus[$"{id}/FLAC"] = id == 3 ? HttpStatusCode.NotFound : id == 4 ? HttpStatusCode.Gone : HttpStatusCode.Forbidden;

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("2 MP3_320");
            deezer.CdnCalls.ShouldBe(["2/FLAC", "3/FLAC", "4/FLAC", "2/MP3_320"]);
            deezer.MediaCalls.ShouldBe([(1, "FLAC"), (1, "MP3_320"), (1, "MP3_128"), (2, "FLAC"), (3, "FLAC"), (4, "FLAC"), (2, "MP3_320")]);
            deezer.PageCalls.ShouldBe([1, 2, 3, 4]);
            deezer.AlbumCalls.ShouldBe([102, 103, 104]);
            deezer.ErrorResponses.Count.ShouldBe(3);
            deezer.ErrorResponses.ShouldAllBe(r => r.Disposed);
        }

        // upward fallback (MP3 128 then MP3 320) with refused alternatives terminates
        [Fact]
        public async Task UpwardFallbackWithRefusedAlternativesTerminates()
        {
            FakeDeezer deezer = WithAlternatives(2, 3);
            foreach (long id in new long[] { 2, 3 })
                foreach (string b in new[] { "MP3_320", "MP3_128" })
                    deezer.CdnStatus[$"{id}/{b}"] = HttpStatusCode.Forbidden;

            await Should.ThrowAsync<Exception>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_128, Bitrate.MP3_320));

            deezer.CdnCalls.ShouldBe(["2/MP3_128", "3/MP3_128", "2/MP3_320", "3/MP3_320"]);
        }

        // the track's own refusal below the requested bitrate stays the reported error after refused alternatives
        [Fact]
        public async Task OwnRefusalStaysTheErrorAfterRefusedAlternatives()
        {
            FakeDeezer deezer = WithAlternatives(2, 3);
            deezer.SetAvailable(1, Bitrate.MP3_320);
            deezer.CdnStatus["1/MP3_320"] = HttpStatusCode.Forbidden;
            foreach (long id in new long[] { 2, 3 })
                foreach (string b in new[] { "FLAC", "MP3_320", "MP3_128" })
                    deezer.CdnStatus[$"{id}/{b}"] = HttpStatusCode.Forbidden;

            APIException error = await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            error.Message.ShouldContain("403 Forbidden for track ID 1 at bitrate MP3_320");
            deezer.CdnCalls.Count.ShouldBe(7);
        }

        private static async Task<Exception?> Record(Func<Task> action)
        {
            try
            {
                await action();
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        private sealed class TrackedResponse(HttpStatusCode status) : HttpResponseMessage(status)
        {
            public bool Disposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        private sealed class FakeDeezer : HttpMessageHandler
        {
            private readonly Dictionary<long, (Bitrate[] available, string? isrc, long[] albums)> _tracks = [];
            private readonly Dictionary<long, (long id, string isrc)[]> _albums = [];

            public List<(long id, string format)> MediaCalls { get; } = [];
            public List<string> CdnCalls { get; } = [];
            public List<long> PageCalls { get; } = [];
            public List<long> AlbumCalls { get; } = [];
            public Dictionary<string, HttpStatusCode> CdnStatus { get; } = [];
            public HashSet<long> MediaErrors { get; } = [];
            public HashSet<long> PageErrors { get; } = [];
            public Dictionary<long, long> ServedAs { get; } = [];
            public List<TrackedResponse> ErrorResponses { get; } = [];

            public void AddTrack(long id, string? isrc = null, long[]? albums = null, Bitrate[]? available = null) => _tracks[id] = (available ?? [], isrc, albums ?? []);

            public void SetAvailable(long id, params Bitrate[] available) => _tracks[id] = (available, _tracks[id].isrc, _tracks[id].albums);

            public void AddAlbum(long id, params (long id, string isrc)[] songs) => _albums[id] = songs;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Uri uri = request.RequestUri!;

                if (uri.Host == "cdn.test")
                {
                    string path = uri.AbsolutePath.TrimStart('/');
                    CdnCalls.Add(path);
                    if (CdnStatus.TryGetValue(path, out HttpStatusCode status))
                    {
                        TrackedResponse refusal = new(status);
                        ErrorResponses.Add(refusal);
                        return refusal;
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(path.Replace('/', ' ')) };
                }

                string requestBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

                if (uri.Host == "media.deezer.com")
                {
                    JObject media = JObject.Parse(requestBody);
                    long id = long.Parse(media["track_tokens"]![0]!.ToString()["token".Length..]);
                    string format = media["media"]![0]!["formats"]![0]!["format"]!.ToString();
                    MediaCalls.Add((id, format));

                    if (MediaErrors.Contains(id))
                        return Json("""{"errors":[{"code":1000,"message":"boom"}]}""");

                    return _tracks[id].available.Any(b => b.ToString() == format)
                        ? Json($$"""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/{{id}}/{{format}}"}]}]}]}""")
                        : Json("""{"data":[{"errors":[{"code":2002,"message":"Track token has no sufficient rights on requested media"}]}]}""");
                }

                string? method = HttpUtility.ParseQueryString(uri.Query)["method"];
                if (method == "deezer.getUserData")
                    return Json("""{"error":[],"results":{"checkForm":"fresh","USER":{"USER_ID":1,"OPTIONS":{"license_token":"license"}}}}""");

                if (method == "deezer.pageTrack")
                {
                    long asked = JObject.Parse(requestBody)["SNG_ID"]!.Value<long>();
                    PageCalls.Add(asked);
                    if (PageErrors.Contains(asked))
                        return Json("""{"error":{"DATA_ERROR":"no data"},"results":{}}""");

                    long id = ServedAs.TryGetValue(asked, out long served) ? served : asked;
                    var track = _tracks[id];

                    JObject data = new()
                    {
                        ["SNG_ID"] = id.ToString(),
                        ["ALB_ID"] = "10",
                        ["TRACK_TOKEN"] = $"token{id}",
                        ["FALLBACK"] = new JArray(),
                    };
                    if (track.isrc != null)
                        data["ISRC"] = track.isrc;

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

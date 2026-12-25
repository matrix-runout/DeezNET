using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Shouldly;

namespace DeezNET.Tests
{
    // the less likely paths of following a track fallback: encrypted audio, odd responses, errors and cancellation
    public class TrackFallbackEdgeCaseTests
    {
        private static Downloader DownloaderFor(ScriptedDeezer deezer)
        {
            HttpClient client = new(deezer);
            return new Downloader(client, new GWApi(client, "arl"), new PublicApi(client));
        }

        private const string NO_RIGHTS = """{"data":[{"errors":[{"code":2002,"message":"Track token has no sufficient rights on requested media"}]}]}""";

        private static string Page(long id, long? fallback = null) => new JObject
        {
            ["DATA"] = new JObject
            {
                ["SNG_ID"] = id.ToString(),
                ["TRACK_TOKEN"] = $"token{id}",
                ["FALLBACK"] = fallback != null ? new JObject { ["SNG_ID"] = fallback.ToString() } : new JArray(),
            }
        }.ToString();

        private static string Results(string results) => $$"""{"error":[],"results":{{results}}}""";

        private static string Source(string path) => $$"""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/{{path}}"}]}]}]}""";

        private static byte[] Encrypt(string trackId, byte[] plain)
        {
            byte[] result = (byte[])plain.Clone();
            for (int block = 0; block * 6144 + 2048 <= plain.Length; block++)
            {
                var cipher = new BufferedBlockCipher(new CbcBlockCipher(new BlowfishEngine()));
                var key = ParameterUtilities.CreateKeyParameter("Blowfish", Encoding.UTF8.GetBytes(Decryption.GenerateBlowfishKey(trackId)));
                cipher.Init(true, new ParametersWithIV(key, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }));
                byte[] chunk = cipher.DoFinal(plain, block * 6144, 2048);
                chunk.CopyTo(result, block * 6144);
            }

            return result;
        }

        // TrackFallbackTests serves unencrypted audio (no /media/ in the URL), so it passes whichever ID the key is made from.
        [Fact]
        public async Task EncryptedFallbackAudioIsDecryptedWithTheFallbacksKey()
        {
            byte[] plain = new byte[6144 * 2 + 100];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)(1 + i % 250);

            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => Results(Page(2));
            deezer.Media[1] = _ => NO_RIGHTS;
            deezer.Media[2] = _ => Source("media/2");
            deezer.Cdn["/media/2"] = Encrypt("2", plain);

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            audio.ShouldBe(plain);
        }

        // The original track's own encrypted audio still uses its own key when a fallback exists but is not needed.
        [Fact]
        public async Task EncryptedOriginalAudioStillUsesItsOwnKey()
        {
            byte[] plain = new byte[6144 + 5];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)(1 + i % 250);

            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Media[1] = _ => Source("media/1");
            deezer.Cdn["/media/1"] = Encrypt("1", plain);

            (await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320)).ShouldBe(plain);
        }

        // Lower-bitrate pass: the original (own key) is served at the lower bitrate after the fallback had nothing at either.
        [Fact]
        public async Task TheOriginalAtTheLowerBitrateUsesTheOriginalsKey()
        {
            byte[] plain = new byte[6144 + 5];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)(1 + i % 250);

            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => Results(Page(2));
            deezer.Media[1] = format => format == "MP3_128" ? Source("media/1") : NO_RIGHTS;
            deezer.Media[2] = _ => NO_RIGHTS;
            deezer.Cdn["/media/1"] = Encrypt("1", plain);

            (await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320, Bitrate.MP3_128)).ShouldBe(plain);
            deezer.PageCalls.ShouldBe([1, 2, 1]);
        }

        [Fact]
        public async Task ATrackWhoseFallbackIsItselfStops()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 1));
            deezer.Media[1] = _ => NO_RIGHTS;

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));
            deezer.PageCalls.ShouldBe([1]);
        }

        // How many requests one unavailable track with a full chain costs when a lower bitrate is allowed.
        [Fact]
        public async Task RequestCountForAFullChainWithABitrateFallback()
        {
            ScriptedDeezer deezer = new();
            for (int id = 1; id <= 10; id++)
            {
                int captured = id;
                deezer.Pages[id] = () => Results(Page(captured, fallback: captured + 1));
                deezer.Media[id] = _ => NO_RIGHTS;
            }

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            deezer.PageCalls.ShouldBe([1, 2, 3, 4, 1, 2, 3, 4]);
            deezer.MediaCalls.Count.ShouldBe(8);
        }

        // A fallback page in a shape the code does not expect should count as "no fallback", like a page Deezer can't show.
        [Theory]
        [InlineData("""{"DATA":null}""")]
        [InlineData("""{"DATA":[]}""")]
        [InlineData("""[]""")]
        [InlineData("""{}""")]
        public async Task AMalformedFallbackPageReportsTheOriginalTrack(string results)
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => Results(results);
            deezer.Media[1] = _ => NO_RIGHTS;

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));
            error.Message.ShouldContain("Track ID 1 ");
        }

        // The media endpoint rejecting the fallback's token outright should not stop the lower bitrate being tried for the original.
        [Fact]
        public async Task AMediaErrorForTheFallbackStillTriesTheLowerBitrate()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => Results(Page(2));
            deezer.Media[1] = format => format == "MP3_128" ? Source("1") : NO_RIGHTS;
            deezer.Media[2] = _ => """{"errors":[{"code":2001,"message":"Invalid track token"}]}""";
            deezer.Cdn["/1"] = Encoding.UTF8.GetBytes("lower");

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320, Bitrate.MP3_128);

            Encoding.UTF8.GetString(audio).ShouldBe("lower");
        }

        // A gateway error that is not about the ID (quota, maintenance) while reading the fallback: what does the caller see?
        [Fact]
        public async Task AGatewayErrorOnTheFallbackPageIsReportedAsNoSources()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => """{"error":{"QUOTA_ERROR":"Quota limit exceeded"},"results":{}}""";
            deezer.Media[1] = _ => NO_RIGHTS;

            // documents current behaviour: the transient gateway error is hidden behind the original's 2002
            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));
            error.Message.ShouldContain("2002");
        }

        [Fact]
        public async Task ARejectedSessionOnTheFallbackPagePropagates()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => """{"error":{"VALID_TOKEN_REQUIRED":"Invalid CSRF token"},"results":{}}""";
            deezer.Media[1] = _ => NO_RIGHTS;

            await Should.ThrowAsync<InvalidARLException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320, Bitrate.MP3_128));
        }

        [Fact]
        public async Task CancellationWhileReadingTheFallbackPagePropagates()
        {
            using CancellationTokenSource cts = new();
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };
            deezer.Media[1] = _ => NO_RIGHTS;

            await Should.ThrowAsync<OperationCanceledException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320, Bitrate.MP3_128, cts.Token));
            deezer.PageCalls.ShouldBe([1, 2]);
        }

        [Fact]
        public async Task CancellationWhileAskingForTheFallbacksSourcesPropagates()
        {
            using CancellationTokenSource cts = new();
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => Results(Page(2));
            deezer.Media[1] = _ => NO_RIGHTS;
            deezer.Media[2] = _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };

            await Should.ThrowAsync<OperationCanceledException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320, Bitrate.MP3_128, cts.Token));
            deezer.PageCalls.ShouldBe([1, 2]);
        }

        // The CDN refusing the fallback's file: the message names the requested track.
        [Fact]
        public async Task ACdnErrorForTheFallbackNamesTheRequestedTrack()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => Results(Page(2));
            deezer.Media[1] = _ => NO_RIGHTS;
            deezer.Media[2] = _ => Source("gone");

            APIException error = await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));
            error.Message.ShouldContain("track ID 1 ");
        }

        [Fact]
        public async Task ACdnErrorForTheFallbackStillTriesTheLowerBitrate()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => Results(Page(2));
            deezer.Media[1] = format => format == "MP3_128" ? Source("1") : NO_RIGHTS;
            deezer.Media[2] = format => format == "MP3_320" ? Source("gone") : NO_RIGHTS;
            deezer.Cdn["/1"] = Encoding.UTF8.GetBytes("lower");

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320, Bitrate.MP3_128);

            Encoding.UTF8.GetString(audio).ShouldBe("lower");
        }

        [Fact]
        public async Task AnErrorPageForTheFallbacksSourcesStillTriesTheLowerBitrate()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Results(Page(1, fallback: 2));
            deezer.Pages[2] = () => Results(Page(2));
            deezer.Media[1] = format => format == "MP3_128" ? Source("1") : NO_RIGHTS;
            deezer.Media[2] = _ => "<html>502 Bad Gateway</html>";
            deezer.Cdn["/1"] = Encoding.UTF8.GetBytes("lower");

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320, Bitrate.MP3_128);

            Encoding.UTF8.GetString(audio).ShouldBe("lower");
        }

        [Theory]
        [InlineData("""{"FALLBACK":{"SNG_ID":null}}""", null)]
        [InlineData("""{"FALLBACK":{"SNG_ID":""}}""", null)]
        [InlineData("""{"FALLBACK":{"SNG_ID":" 42"}}""", null)]
        [InlineData("""{"FALLBACK":{"SNG_ID":"abc"}}""", null)]
        [InlineData("""{"FALLBACK":{"SNG_ID":"99999999999999999999"}}""", null)]
        [InlineData("""{"FALLBACK":{"SNG_ID":"9223372036854775807"}}""", 9223372036854775807L)]
        [InlineData("""{"FALLBACK":{"SNG_ID":{"x":1}}}""", null)]
        [InlineData("""{"FALLBACK":"42"}""", null)]
        [InlineData("""{"FALLBACK":42}""", null)]
        [InlineData("""{"FALLBACK":[{"SNG_ID":"42"}]}""", null)]
        public void OddFallbackShapesAreRead(string data, long? expected)
        {
            Downloader.GetFallbackId(JObject.Parse(data)).ShouldBe(expected);
        }

        [Theory]
        [InlineData("null")]
        [InlineData("[]")]
        [InlineData("\"x\"")]
        public void DataThatIsNotAnObjectHasNoFallback(string data)
        {
            Downloader.GetFallbackId(JToken.Parse(data)).ShouldBeNull();
        }

        private sealed class ScriptedDeezer : HttpMessageHandler
        {
            public Dictionary<long, Func<string>> Pages { get; } = [];
            public Dictionary<long, Func<string, string>> Media { get; } = [];
            public Dictionary<string, byte[]> Cdn { get; } = [];
            public List<long> PageCalls { get; } = [];
            public List<(long id, string format)> MediaCalls { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Uri uri = request.RequestUri!;

                if (uri.Host == "cdn.test")
                {
                    return Cdn.TryGetValue(uri.AbsolutePath, out byte[]? body)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                string requestBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

                if (uri.Host == "media.deezer.com")
                {
                    JObject media = JObject.Parse(requestBody);
                    long id = long.Parse(media["track_tokens"]![0]!.ToString()["token".Length..]);
                    string format = media["media"]![0]!["formats"]![0]!["format"]!.ToString();
                    MediaCalls.Add((id, format));
                    return Json(Media[id](format));
                }

                string? method = HttpUtility.ParseQueryString(uri.Query)["method"];
                if (method == "deezer.getUserData")
                    return Json("""{"error":[],"results":{"checkForm":"fresh","USER":{"USER_ID":1,"OPTIONS":{"license_token":"license"}}}}""");

                if (method == "deezer.pageTrack")
                {
                    long id = JObject.Parse(requestBody)["SNG_ID"]!.Value<long>();
                    PageCalls.Add(id);
                    return Json(Pages[id]());
                }

                throw new InvalidOperationException($"Unexpected request to {uri}");
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}

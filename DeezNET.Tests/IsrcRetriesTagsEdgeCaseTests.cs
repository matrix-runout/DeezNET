using System.Diagnostics;
using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Shouldly;

namespace DeezNET.Tests
{
    // the alternative albums, the gateway retries and the extra tags, on the answers and files that are easy to get wrong
    public class IsrcRetriesTagsEdgeCaseTests
    {
        private const string USER = """{"error":[],"results":{"checkForm":"fresh","USER":{"USER_ID":1,"OPTIONS":{"license_token":"license"}}}}""";
        private const string NO_RIGHTS = """{"data":[{"errors":[{"code":2002,"message":"Track token has no sufficient rights on requested media"}]}]}""";
        private const string ISRC = "GBABC2400001";

        private static string Results(JToken results) => new JObject { ["error"] = new JArray(), ["results"] = results }.ToString();

        private static string Source(string path) => $$"""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/{{path}}"}]}]}]}""";

        private static JObject TrackPage(long id, long album = 10, string? isrc = ISRC, long[]? alternativeAlbums = null, string? flacSize = null, string albumTitle = "Album")
        {
            JObject data = new()
            {
                ["SNG_ID"] = id.ToString(),
                ["ALB_ID"] = album.ToString(),
                ["TRACK_TOKEN"] = $"token{id}",
                ["FALLBACK"] = new JArray(),
                ["ALB_PICTURE"] = "abc",
                ["SNG_TITLE"] = $"Song {id}",
                ["ALB_TITLE"] = albumTitle,
                ["ARTISTS"] = new JArray(new JObject { ["ART_NAME"] = "Artist" }),
                ["PHYSICAL_RELEASE_DATE"] = "2020-01-01",
                ["TRACK_NUMBER"] = "1",
                ["DISK_NUMBER"] = "1",
                ["SNG_CONTRIBUTORS"] = new JArray(),
            };
            if (isrc != null)
                data["ISRC"] = isrc;
            if (flacSize != null)
                data["FILESIZE_FLAC"] = flacSize;

            return new JObject
            {
                ["DATA"] = data,
                ["ISRC"] = new JObject { ["data"] = new JArray((alternativeAlbums ?? []).Select(a => new JObject { ["ALB_ID"] = a.ToString(), ["RIGHTS"] = new JObject { ["STREAM_SUB_AVAILABLE"] = true } })) },
            };
        }

        private static JObject AlbumPage(long id, params (long id, string isrc)[] songs) => new()
        {
            ["DATA"] = new JObject
            {
                ["ALB_ID"] = id.ToString(),
                ["ARTISTS"] = new JArray(new JObject { ["ART_NAME"] = "Artist" }),
                ["LABEL_NAME"] = "Example Records",
                ["UPC"] = "0811868319896",
            },
            ["SONGS"] = new JObject { ["total"] = Math.Max(songs.Length, 1), ["data"] = new JArray(songs.Select(s => new JObject { ["SNG_ID"] = s.id.ToString(), ["ISRC"] = s.isrc, ["DISK_NUMBER"] = "1" })) },
        };

        private static (Downloader downloader, GWApi gw) DownloaderFor(HttpMessageHandler deezer)
        {
            HttpClient client = new(deezer);
            GWApi gw = new(client, "arl") { NetworkRetryDelay = TimeSpan.Zero };
            return (new Downloader(client, gw, new PublicApi(client)), gw);
        }

        private static byte[] Plain(int length = 6144 * 2 + 100)
        {
            byte[] plain = new byte[length];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)(1 + i % 250);
            return plain;
        }

        // ---------------------------------------------------------------- the gateway: retries

        [Fact]
        public async Task ARealHttpClientTimeoutIsNotSentAgain()
        {
            int calls = 0;
            HttpClient client = new(new Handler(async (_, cancel) =>
            {
                calls++;
                await Task.Delay(Timeout.Infinite, cancel);
                return null!;
            }))
            { Timeout = TimeSpan.FromMilliseconds(150) };

            GWApi gw = new(client, "arl") { NetworkRetryDelay = TimeSpan.Zero };

            await Should.ThrowAsync<TaskCanceledException>(() => gw.GetTrackPage(1));
            calls.ShouldBe(1);
        }

        [Fact]
        public async Task ACancellationDuringTheWaitEndsTheCall()
        {
            int calls = 0;
            HttpClient client = new(new Handler((_, _) =>
            {
                calls++;
                throw new HttpRequestException("Connection reset");
            }));
            GWApi gw = new(client, "arl") { NetworkRetryDelay = TimeSpan.FromSeconds(30) };
            using CancellationTokenSource cancel = new(TimeSpan.FromMilliseconds(150));

            Stopwatch watch = Stopwatch.StartNew();
            await Should.ThrowAsync<OperationCanceledException>(() => gw.GetTrackPage(1, cancel.Token));
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
            calls.ShouldBe(1);
        }

        [Fact]
        public async Task AnIOExceptionFromAWriteIsNotSentAgain()
        {
            int calls = 0;
            (_, GWApi gw) = DownloaderFor(new Handler((_, _) =>
            {
                calls++;
                throw new IOException("The response ended prematurely.");
            }));

            // the filter is `canRetry && e is HttpRequestException or IOException`; this shows the `or` belongs to the pattern
            await Should.ThrowAsync<IOException>(() => gw.AddSongToFavorites(1));
            calls.ShouldBe(1);
        }

        [Fact]
        public async Task ARejectedSessionOnADeadConnectionStops()
        {
            int calls = 0;
            (_, GWApi gw) = DownloaderFor(new Handler((request, _) =>
            {
                calls++;
                string method = HttpUtility.ParseQueryString(request.RequestUri!.Query)["method"]!;
                if (method == "deezer.getUserData")
                    throw new HttpRequestException("Connection reset");

                return Task.FromResult(Ok("""{"error":{"VALID_TOKEN_REQUIRED":"Invalid CSRF token"},"results":{}}"""));
            }));

            await Should.ThrowAsync<HttpRequestException>(() => gw.GetTrackPage(1));

            // the track page once, then the refresh twice
            calls.ShouldBe(3);
        }

        // the caller is told about the 5xx, not that its error page is unreadable JSON
        [Fact]
        public async Task AGatewayThatKeeps5xxingIsReportedAsA5xx()
        {
            int calls = 0;
            (_, GWApi gw) = DownloaderFor(new Handler((_, _) =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>Bad Gateway</html>") });
            }));

            Exception error = await Should.ThrowAsync<Exception>(() => gw.GetTrackPage(1));

            calls.ShouldBe(2);
            error.Message.ShouldContain("502");
        }

        // ---------------------------------------------------------------- the alternative loop

        // IsrcFallbackTests serves unencrypted audio (no /media/ in the URL), so it passes whichever ID the key is made from
        [Fact]
        public async Task AnEncryptedAlternativeIsDecryptedWithItsOwnKey()
        {
            byte[] plain = Plain();
            Deezer deezer = new();
            deezer.Tracks[1] = TrackPage(1, alternativeAlbums: [20]);
            deezer.Tracks[2] = TrackPage(2, album: 20);
            deezer.Albums[20] = AlbumPage(20, (2, ISRC));
            deezer.Media = (token, _) => token == "token2" ? Source("media/2") : NO_RIGHTS;
            deezer.Cdn["/media/2"] = () => Bytes(TrackFallbackEdgeCaseTests.Encrypt("2", plain));

            (await DownloaderFor(deezer).downloader.GetRawTrackBytes(1, Bitrate.MP3_320)).ShouldBe(plain);
        }

        // ---------------------------------------------------------------- tagging

        // the whole tag write, through the real pages: SNG_CONTRIBUTORS as Deezer sends it for a track without credits
        [Theory]
        [InlineData("track.flac")]
        [InlineData("track.mp3")]
        public async Task TheWholeTagWriteWorksWithAnEmptyContributorsArray(string name)
        {
            Deezer deezer = new();
            deezer.Tracks[1] = TrackPage(1);
            deezer.Albums[10] = AlbumPage(10, (1, ISRC));

            byte[] audio = name.EndsWith(".flac") ? MinimalFlac() : MinimalMp3();
            byte[] tagged = await DownloaderFor(deezer).downloader.ApplyMetadataToTrackBytes(1, audio, 512, "", CancellationToken.None);

            using TagLib.File file = TagLib.File.Create(new Bytes_(name, tagged));
            file.Tag.Title.ShouldBe("Song 1");
            file.Tag.ISRC.ShouldBe(ISRC);
            (name.EndsWith(".flac") ? ((TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph, false)).GetFirstField("LABEL") : file.Tag.Publisher).ShouldBe("Example Records");
            file.Tag.Composers.ShouldBeEmpty();
            Barcode(file).ShouldBe("0811868319896");
        }

        [Theory]
        [InlineData("""[]""", """[]""")]
        [InlineData(""" "text" """, """ 5 """)]
        [InlineData("""{"ISRC":{"a":1},"COPYRIGHT":[1],"SNG_CONTRIBUTORS":"x"}""", """{"UPC":true,"LABEL_NAME":{"a":1}}""")]
        [InlineData("""{"ISRC":1.5,"SNG_CONTRIBUTORS":{"composer":"One Person"}}""", """{"UPC":1.5,"LABEL_NAME":null}""")]
        [InlineData("""{"SNG_CONTRIBUTORS":{"composer":[null,1,{"a":1},["x"],"  "]}}""", """{"UPC":[],"COPYRIGHT":{}}""")]
        [InlineData("""{"SNG_CONTRIBUTORS":{"composer":{"0":"x"}}}""", """{}""")]
        public void OddShapesWriteNothingAndDoNotThrow(string track, string album)
        {
            foreach (string name in new[] { "track.flac", "track.mp3" })
            {
                Bytes_ bytes = new(name, name.EndsWith(".flac") ? MinimalFlac() : MinimalMp3());
                using (TagLib.File file = TagLib.File.Create(bytes))
                {
                    Downloader.ApplyReleaseTags(file, JToken.Parse(track), JToken.Parse(album));
                    file.Save();
                }

                using TagLib.File saved = TagLib.File.Create(new Bytes_(name, bytes.ToArray()));
                saved.Tag.ISRC.ShouldBeNullOrEmpty();
                saved.Tag.Publisher.ShouldBeNullOrEmpty();
                saved.Tag.Composers.ShouldBeEmpty();
                Barcode(saved).ShouldBeNull();
            }
        }

        private static readonly JObject TRACK = JObject.Parse("""
            { "ISRC": "GBABC2400001", "COPYRIGHT": "℗ 2024 Björk レコード", "SNG_CONTRIBUTORS": { "composer": ["Sigur Rós", "坂本龍一"] } }
            """);

        private static readonly JObject ALBUM = JObject.Parse("""{ "LABEL_NAME": "Éditions Ünïcödé レコード", "UPC": "0811868319896" }""");

        // TagLib writes Publisher to a FLAC as ORGANIZATION; Lidarr and Picard read LABEL
        [Fact]
        public void TheLabelOfAFlacIsInTheFieldLidarrAndPicardRead()
        {
            Bytes_ bytes = new("track.flac", MinimalFlac());
            using (TagLib.File file = TagLib.File.Create(bytes))
            {
                Downloader.ApplyReleaseTags(file, TRACK, ALBUM);
                file.Save();
            }

            using TagLib.File saved = TagLib.File.Create(new Bytes_("track.flac", bytes.ToArray()));
            TagLib.Ogg.XiphComment xiph = (TagLib.Ogg.XiphComment)saved.GetTag(TagLib.TagTypes.Xiph, false);
            xiph.GetFirstField("ORGANIZATION").ShouldBeNull();
            xiph.GetFirstField("LABEL").ShouldBe("Éditions Ünïcödé レコード");
        }

        // the plugin runs the tag write again after a failed request, so the fields must not pile up
        [Theory]
        [InlineData("track.flac")]
        [InlineData("track.mp3")]
        public void TaggingTwiceLeavesOneOfEachField(string name)
        {
            Bytes_ bytes = new(name, name.EndsWith(".flac") ? MinimalFlac() : MinimalMp3());
            for (int round = 0; round < 2; round++)
            {
                using TagLib.File file = TagLib.File.Create(bytes);
                Downloader.ApplyReleaseTags(file, TRACK, ALBUM);
                file.Save();
            }

            using TagLib.File saved = TagLib.File.Create(new Bytes_(name, bytes.ToArray()));
            saved.Tag.Composers.ShouldBe(["Sigur Rós", "坂本龍一"]);
            if (saved.GetTag(TagLib.TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph)
                xiph.GetField("BARCODE").ShouldBe(["0811868319896"]);
            else
                ((TagLib.Id3v2.Tag)saved.GetTag(TagLib.TagTypes.Id3v2, false)).GetFrames<TagLib.Id3v2.UserTextInformationFrame>().Count(f => f.Description == "BARCODE").ShouldBe(1);
        }

        // ---------------------------------------------------------------- helpers

        private static string? Barcode(TagLib.File file)
        {
            if (file.GetTag(TagLib.TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph)
                return xiph.GetFirstField("BARCODE");

            return file.GetTag(TagLib.TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3
                ? TagLib.Id3v2.UserTextInformationFrame.Get(id3, "BARCODE", false)?.Text.FirstOrDefault()
                : null;
        }

        private static byte[] Id3v2(string title)
        {
            byte[] text = Encoding.Latin1.GetBytes(title);
            int frame = 10 + 1 + text.Length;
            return [.. "ID3"u8, 3, 0, 0, 0, 0, 0, (byte)frame, .. "TIT2"u8, 0, 0, 0, (byte)(1 + text.Length), 0, 0, 0, .. text];
        }

        private static byte[] Id3v1(string title)
        {
            byte[] tag = new byte[128];
            "TAG"u8.CopyTo(tag);
            Encoding.Latin1.GetBytes(title).CopyTo(tag, 3);
            tag[127] = 255;
            return tag;
        }

        private static byte[] MinimalFlac()
        {
            byte[] flac = new byte[4 + 4 + 34];
            "fLaC"u8.CopyTo(flac);
            flac[4] = 0x80;
            flac[7] = 34;
            flac[8] = 0x10; flac[10] = 0x10;
            flac[18] = 0x0A; flac[19] = 0xC4; flac[20] = 0x42; flac[21] = 0xF0;
            return flac;
        }

        private static byte[] MinimalMp3()
        {
            byte[] mp3 = new byte[417 * 8];
            for (int frame = 0; frame < 8; frame++)
                new byte[] { 0xFF, 0xFB, 0x90, 0x00 }.CopyTo(mp3, frame * 417);
            return mp3;
        }

        private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

        private static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
        }

        private sealed class Bytes_ : TagLib.File.IFileAbstraction
        {
            private readonly MemoryStream _stream = new();

            public Bytes_(string name, byte[] bytes)
            {
                Name = name;
                _stream.Write(bytes);
                _stream.Position = 0;
            }

            public string Name { get; }
            public Stream ReadStream => _stream;
            public Stream WriteStream => _stream;
            public void CloseStream(Stream stream) { }
            public byte[] ToArray() => _stream.ToArray();
        }

        // the gateway, the media endpoint, the CDN and the public API, with a log of what was asked
        private sealed class Deezer : HttpMessageHandler
        {
            public Dictionary<long, JObject> Tracks { get; } = [];
            public Dictionary<long, JObject> Albums { get; } = [];
            public Dictionary<string, Func<HttpResponseMessage>> Cdn { get; } = [];
            public Func<string, string, string> Media { get; set; } = (_, _) => NO_RIGHTS;
            public List<string> Log { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Uri uri = request.RequestUri!;

                if (uri.Host == "cdn.test")
                {
                    Log.Add($"cdn:{uri.AbsolutePath}");
                    return Cdn[uri.AbsolutePath]();
                }

                if (uri.Host == "api.deezer.com")
                    return Ok("""{"genres":{"data":[]}}""");

                if (uri.Host.Contains("dzcdn"))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                if (uri.Host.Contains("musicbrainz"))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") };

                string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

                if (uri.Host == "media.deezer.com")
                {
                    JObject media = JObject.Parse(body);
                    string token = media["track_tokens"]![0]!.ToString();
                    string format = media["media"]![0]!["formats"]![0]!["format"]!.ToString();
                    Log.Add($"media:{token}:{format}");
                    return Ok(Media(token, format));
                }

                string? method = HttpUtility.ParseQueryString(uri.Query)["method"];
                if (method == "deezer.getUserData")
                    return Ok(USER);

                if (method == "deezer.pageTrack")
                {
                    long id = JObject.Parse(body)["SNG_ID"]!.Value<long>();
                    Log.Add($"pageTrack:{id}");
                    return Ok(Tracks.TryGetValue(id, out JObject? page) ? Results(page) : """{"error":{"DATA_ERROR":"no track"},"results":{}}""");
                }

                if (method == "deezer.pageAlbum")
                {
                    long id = JObject.Parse(body)["ALB_ID"]!.Value<long>();
                    Log.Add($"pageAlbum:{id}");
                    return Ok(Albums.TryGetValue(id, out JObject? page) ? Results(page) : """{"error":{"DATA_ERROR":"no album"},"results":{}}""");
                }

                throw new InvalidOperationException($"Unexpected request to {uri}");
            }
        }
    }
}

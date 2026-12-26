using Newtonsoft.Json.Linq;
using Shouldly;

namespace DeezNET.Tests
{
    // the ISRC, barcode, label, copyright and composers written next to the basic tags
    public class ReleaseTagsTests : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("deeznet-tags").FullName;

        public void Dispose() => Directory.Delete(_folder, true);

        private static readonly JObject TRACK = JObject.Parse("""
            {
                "ISRC": "GBABC2400001",
                "COPYRIGHT": "(P) 2024 Example Records",
                "SNG_CONTRIBUTORS": { "composer": ["Ada Composer", " Ben Writer ", "Ada Composer", ""], "author": ["Someone Else"] }
            }
            """);

        private static readonly JObject ALBUM = JObject.Parse("""{ "LABEL_NAME": "Example Records", "UPC": "0811868319896", "COPYRIGHT": "(C) 2024 Album Owner" }""");

        [Theory]
        [InlineData("track.mp3")]
        [InlineData("track.flac")]
        public void TheReleaseTagsAreWrittenAndReadBack(string name)
        {
            string path = WriteAudio(name);

            using (TagLib.File file = TagLib.File.Create(path))
            {
                Downloader.ApplyReleaseTags(file, TRACK, ALBUM);
                file.Save();
            }

            using TagLib.File saved = TagLib.File.Create(path);
            saved.Tag.ISRC.ShouldBe("GBABC2400001");
            Label(saved).ShouldBe("Example Records");
            saved.Tag.Copyright.ShouldBe("(P) 2024 Example Records");
            saved.Tag.Composers.ShouldBe(["Ada Composer", "Ben Writer"]);
            Barcode(saved).ShouldBe("0811868319896");
        }

        [Theory]
        [InlineData("track.mp3")]
        [InlineData("track.flac")]
        public void ValuesDeezerDoesNotHaveAreLeftOut(string name)
        {
            string path = WriteAudio(name);

            using (TagLib.File file = TagLib.File.Create(path))
            {
                Downloader.ApplyReleaseTags(file, JObject.Parse("""{"ISRC":"","SNG_CONTRIBUTORS":[],"COPYRIGHT":null}"""), JObject.Parse("""{"LABEL_NAME":"  ","UPC":""}"""));
                Downloader.ApplyReleaseTags(file, null, new JArray());
                file.Save();
            }

            using TagLib.File saved = TagLib.File.Create(path);
            saved.Tag.ISRC.ShouldBeNullOrEmpty();
            Label(saved).ShouldBeNullOrEmpty();
            saved.Tag.Copyright.ShouldBeNullOrEmpty();
            saved.Tag.Composers.ShouldBeEmpty();
            Barcode(saved).ShouldBeNull();
        }

        [Fact]
        public void TheAlbumsCopyrightIsUsedWhenTheTrackHasNone()
        {
            string path = WriteAudio("track.flac");

            using (TagLib.File file = TagLib.File.Create(path))
            {
                Downloader.ApplyReleaseTags(file, new JObject(), ALBUM);
                file.Save();
            }

            using TagLib.File saved = TagLib.File.Create(path);
            saved.Tag.Copyright.ShouldBe("(C) 2024 Album Owner");
        }

        [Fact]
        public void ANumericBarcodeIsWritten()
        {
            string path = WriteAudio("track.mp3");

            using (TagLib.File file = TagLib.File.Create(path))
            {
                Downloader.ApplyReleaseTags(file, null, JObject.Parse("""{"UPC":811868319896}"""));
                file.Save();
            }

            using TagLib.File saved = TagLib.File.Create(path);
            Barcode(saved).ShouldBe("811868319896");
        }

        // a FLAC's label is in LABEL, which Lidarr and Picard read, not where TagLib's Publisher puts it
        private static string? Label(TagLib.File file)
        {
            return file.GetTag(TagLib.TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph ? xiph.GetFirstField("LABEL") : file.Tag.Publisher;
        }

        private static string? Barcode(TagLib.File file)
        {
            if (file.GetTag(TagLib.TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph)
                return xiph.GetFirstField("BARCODE");

            return file.GetTag(TagLib.TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3
                ? TagLib.Id3v2.UserTextInformationFrame.Get(id3, "BARCODE", false)?.Text.FirstOrDefault()
                : null;
        }

        // the smallest files TagLib reads: a FLAC with only its stream header, and an MP3 of silent frames
        private string WriteAudio(string name)
        {
            string path = Path.Combine(_folder, name);

            if (name.EndsWith(".flac"))
            {
                byte[] flac = new byte[4 + 4 + 34];
                "fLaC"u8.CopyTo(flac);
                flac[4] = 0x80; // last metadata block, type STREAMINFO
                flac[7] = 34;
                flac[8] = 0x10; flac[10] = 0x10; // block size 4096
                // 44100 Hz, 2 channels, 16 bits, 0 samples
                flac[18] = 0x0A; flac[19] = 0xC4; flac[20] = 0x42; flac[21] = 0xF0;
                File.WriteAllBytes(path, flac);
            }
            else
            {
                // MPEG-1 Layer III, 128 kbps, 44100 Hz: 417 bytes a frame
                byte[] mp3 = new byte[417 * 8];
                for (int frame = 0; frame < 8; frame++)
                    new byte[] { 0xFF, 0xFB, 0x90, 0x00 }.CopyTo(mp3, frame * 417);
                File.WriteAllBytes(path, mp3);
            }

            return path;
        }
    }
}

using System;
using System.IO;
using System.Linq;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>
    /// The sharing protocol against bytes made by UPS Tools 0.13.1 itself (its Announcement.Seal,
    /// code 7KQ2-M9XD-4FTB-R1WE): if these fail, this copy of the protocol is wrong, not the test.
    /// </summary>
    public sealed class UpsSharingTests
    {
        private const string Holding = "VVBTRAHbUCstHmtbTQAleyJJbnN0YW5jZSI6Imluc3RhbmNlLTEiLCJQYyI6IkRFU0sifbr7FV1vwT8/C6hRY+WhiIQUd2+mywAK5I5pn2dw3+ZQuPsZsDv+/5o5gJcYMTrtuBWRk6LLVCF+us3UIO74mC6hP3CqNNHwk5SQzq6dS7A00nraFbTtjo576q+aHe2zlVFc2fpgbP2NYQmS9yXXlkiuf9nDUBXCnmGeCxJkLjttDdzbWKFw669radeEAljAuI6sz/CJvNvOP5e9v8TKGYEOEMDhI6Pzxtgm1MhICIcGCZi/2K+mMCMymY+qaSRsIuI8Syrinkph/3CvojHIj+kzUoZf4PM2ftq/7Gpc+rZOSGBZPiXRFaFtnrzMQ1zkVJDzurbvv88BAr+pCBW7Gq2JsP4IgGKo5/715HqNyged";
        private const string Bye = "VVBTRAHbUCstHmtbTQAleyJJbnN0YW5jZSI6Imluc3RhbmNlLTEiLCJQYyI6IkRFU0sifU8E5GnuKRNuxK9gnP/rwpGUA40QsB/v0VkuY8XjW6iNf016i2rZhGcvjWA7Ye0ElkNeB/YB+eXFrpE6eR/3EOpGpzwYttyNP8l7LHyPjytSasQG6xtLu4Zda4ttq/dkOBc=";

        private static readonly DateTimeOffset Sent = DateTimeOffset.FromUnixTimeSeconds(1798000000);
        private static readonly UpsSharingKeys Keys = new("7KQ2M9XD4FTBR1WE");

        [Fact]
        public void Opens_an_announcement_that_ups_tools_made()
        {
            UpsAnnouncement? said = UpsAnnouncement.Open(Convert.FromBase64String(Holding), Keys, Sent, out bool otherCode);

            Assert.False(otherCode);
            Assert.NotNull(said);
            Assert.Equal(("instance-1", "DESK", 47870, false), (said.Instance, said.Pc, said.Port, said.Bye));
            AnnouncedUps ups = Assert.Single(said.Upses);
            Assert.Equal(("bluetti-ble/00:11:22:33:44:55", "Desk UPS", UpsRole.Holding, true), (ups.Key, ups.Title, ups.Role, ups.Online));
        }

        [Fact]
        public void Opens_a_goodbye_that_ups_tools_made() =>
            Assert.True(UpsAnnouncement.Open(Convert.FromBase64String(Bye), Keys, Sent, out _)!.Bye);

        [Fact]
        public void An_announcement_with_another_code_is_told_apart_and_not_opened()
        {
            Assert.Null(UpsAnnouncement.Open(Convert.FromBase64String(Holding), new UpsSharingKeys("0000000000000000"), Sent, out bool otherCode));
            Assert.True(otherCode);
        }

        [Fact]
        public void An_old_announcement_played_back_is_ignored()
        {
            byte[] datagram = Convert.FromBase64String(Holding);
            Assert.NotNull(UpsAnnouncement.Open(datagram, Keys, Sent.AddMinutes(9), out _));
            Assert.Null(UpsAnnouncement.Open(datagram, Keys, Sent.AddMinutes(11), out _));
        }

        [Fact]
        public void A_changed_or_cut_datagram_never_opens_and_never_throws()
        {
            byte[] datagram = Convert.FromBase64String(Holding);
            for (int i = 0; i < datagram.Length; i++)
            {
                byte[] changed = [.. datagram];
                changed[i] ^= 0x41;
                Assert.Null(UpsAnnouncement.Open(changed, Keys, Sent, out _));
                Assert.Null(UpsAnnouncement.Open(datagram[..i], Keys, Sent, out _));
            }
        }

        [Theory]
        [InlineData("7KQ2-M9XD-4FTB-R1WE", "7KQ2M9XD4FTBR1WE")]
        [InlineData(" 7kq2 m9xd 4ftb rlwe\n", "7KQ2M9XD4FTBR1WE")]
        [InlineData("OOOO-IIII-LLLL-0000", "0000111111110000")]
        [InlineData("7KQ2-M9XD-4FTB-R1W", null)]
        [InlineData("7KQ2-M9XD-4FTB-R1WEE", null)]
        [InlineData("7KQ2-M9XD-4FTB-R1WU", null)] // no U in the alphabet
        [InlineData("", null)]
        [InlineData(null, null)]
        public void A_code_is_read_as_ups_tools_reads_it(string? text, string? expected) =>
            Assert.Equal(expected, UpsSharingCode.Normalize(text));

        [Fact]
        public void The_code_is_stored_encrypted_and_read_back()
        {
            using var data = new TempDataScope();
            string file = Path.Combine(data.Root, "ups-code.dat");
            var store = new UpsCodeStore(file);
            Assert.Null(store.Load(out string? problem));
            Assert.Null(problem);

            store.Save("7KQ2M9XD4FTBR1WE");

            string saved = File.ReadAllText(file);
            Assert.DoesNotContain("7KQ2", saved, StringComparison.OrdinalIgnoreCase);
            Assert.False(Convert.FromBase64String(saved).AsSpan().IndexOf("7KQ2"u8) >= 0);
            Assert.Equal("7KQ2M9XD4FTBR1WE", new UpsCodeStore(file).Load(out _));

            store.Save(null);
            Assert.False(File.Exists(file));
        }

        [Theory]
        [InlineData("not base64!")]
        [InlineData("AAAA")]
        public void A_code_file_that_cannot_be_read_counts_as_none_and_says_so(string content)
        {
            using var data = new TempDataScope();
            string file = Path.Combine(data.Root, "ups-code.dat");
            File.WriteAllText(file, content);

            Assert.Null(new UpsCodeStore(file).Load(out string? problem));
            Assert.Contains("Enter it again", problem, StringComparison.Ordinal);
        }
    }
}

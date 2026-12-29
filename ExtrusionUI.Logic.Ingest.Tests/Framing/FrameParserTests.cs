using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using ExtrusionUI.Logic.Ingest.Framing;
using Xunit;
using static ExtrusionUI.Logic.Ingest.Tests.Framing.FramingTestHelpers;

namespace ExtrusionUI.Logic.Ingest.Tests.Framing
{
    public class FrameParserTests
    {
        private static string Line(string id, string cmd, string value) => Frame(id, cmd, value, eol: "");

        [Fact]
        public void D1_and_D2_frames_parse_to_axis_and_raw()
        {
            Assert.Equal(new[] { "D:0:17512:7" }, ParseLine(Line("3", "d1", "17512") + "\r"));
            Assert.Equal(new[] { "D:1:17488:7" }, ParseLine(Line("3", "d2", "17488")));
        }

        [Fact]
        public void Negative_and_zero_values()
        {
            Assert.Equal(new[] { "D:0:-17512:7" }, ParseLine(Line("3", "d1", "-17512")));
            Assert.Equal(new[] { "D:0:0:7" }, ParseLine(Line("3", "d1", "0")));
            Assert.Equal(new[] { "D:1:-2147483648:7" }, ParseLine(Line("3", "d2", "-2147483648")));
            Assert.Equal(new[] { "D:1:2147483647:7" }, ParseLine(Line("3", "d2", "2147483647")));
        }

        [Theory]
        [InlineData("17500.4", 17500)]
        [InlineData("17500.5", 17501)]
        [InlineData("-17500.5", -17501)]
        [InlineData("17500.", 17500)]
        [InlineData("+17500", 17500)]
        [InlineData(" 17500 ", 17500)]
        [InlineData("1.75e4", 17500)]
        [InlineData("0017500", 17500)]
        public void Decimal_and_unusual_diameter_values_round_to_raw(string value, int raw)
        {
            Assert.Equal(new[] { $"D:0:{raw}:7" }, ParseLine(Line("3", "d1", value)));
        }

        [Theory]
        [InlineData("abc")]
        [InlineData("")]
        [InlineData("-")]
        [InlineData("17,500")]
        [InlineData("1.2.3")]
        [InlineData("2147483648")]
        [InlineData("-2147483649")]
        [InlineData("99999999999")]
        [InlineData("1e300")]
        [InlineData("nan")]
        public void Unparseable_or_overflowing_diameter_is_malformed(string value)
        {
            string line = Line("3", "d1", value);
            Assert.Equal(new[] { "M:" + line }, ParseLine(line));
        }

        [Fact]
        public void Command_frames_pass_fields_through()
        {
            Assert.Equal(new[] { "C:1|TraverseRPM|30.5:7" }, ParseLine(Line("1", "TraverseRPM", "30.5") + "\r"));
            Assert.Equal(new[] { "C:100|GetHardwareID|:7" }, ParseLine(Line("100", "GetHardwareID", "")));
            // d3, D1, d11 are ordinary commands, not diameters.
            Assert.Equal(new[] { "C:3|d3|5:7" }, ParseLine(Line("3", "d3", "5")));
            Assert.Equal(new[] { "C:3|D1|5:7" }, ParseLine(Line("3", "D1", "5")));
            Assert.Equal(new[] { "C:3|d11|5:7" }, ParseLine(Line("3", "d11", "5")));
            Assert.Equal(new[] { "C:||:7" }, ParseLine(Line("", "", "")));
        }

        [Fact]
        public void Checksum_mismatch_reports_whole_line()
        {
            string good = Line("3", "d1", "17512");
            string bad = good.Replace("17512", "17513");
            Assert.Equal(new[] { "K:" + bad + "\r" }, ParseLine(bad + "\r"));
        }

        [Theory]
        [InlineData("x")]
        [InlineData("")]
        [InlineData("4 5")]
        [InlineData("99999")]
        [InlineData("-")]
        public void Non_numeric_checksum_is_checksum_error(string cs)
        {
            string line = "3;d1;17512;" + cs + ";";
            Assert.Equal(new[] { "K:" + line }, ParseLine(line));
        }

        [Fact]
        public void Unparseable_checksum_is_rejected_even_when_xor_is_zero()
        {
            // Legacy: Int16.TryParse failure leaves 0, which "matches" a zero XOR. Build a body whose XOR is 0:
            // "x;x;" cancels to 0, the closing ';' (0x3B) is cancelled by value "0\v" (0x30 ^ 0x0B = 0x3B).
            string body = "x;x;" + "0\u000B" + ";";
            Assert.Equal(0, LegacyOracle.GetCheckSum(body));
            Assert.Equal(new[] { "K:" + body + ";" }, ParseLine(body + ";")); // empty checksum field
            Assert.Equal(new[] { "K:" + body + "zz;" }, ParseLine(body + "zz;"));
            Assert.Equal(new[] { "C:x|x|0\u000B:7" }, ParseLine(body + "0;"));
        }

        [Fact]
        public void Checksum_field_accepts_legacy_int16_forms()
        {
            string body = "3;d1;17512;";
            int cs = LegacyOracle.GetCheckSum(body);
            foreach (string f in new[] { $"{cs}", $"0{cs}", $"+{cs}", $" {cs} ", $"000{cs}" })
                Assert.Equal(new[] { "D:0:17512:7" }, ParseLine(body + f + ";"));
        }

        [Theory]
        [InlineData("3;d1;17512")]           // 2 separators
        [InlineData("3;d1;17512;")]          // 3 separators
        [InlineData("garbage")]
        [InlineData(";")]
        public void Too_few_separators_is_malformed(string line)
        {
            Assert.Equal(new[] { "M:" + line }, ParseLine(line));
        }

        [Fact]
        public void Five_separators_is_malformed()
        {
            string line = Line("3", "d1", "17512") + ";";
            Assert.Equal(new[] { "M:" + line }, ParseLine(line));
            line = "3;d1;17;512;" + LegacyOracle.GetCheckSum("3;d1;17;") + ";";
            Assert.Equal(new[] { "M:" + line }, ParseLine(line));
        }

        [Fact]
        public void Trailing_garbage_after_fourth_separator_is_malformed_but_whitespace_is_ok()
        {
            string line = Line("3", "d1", "17512");
            Assert.Equal(new[] { "M:" + line + "x" }, ParseLine(line + "x"));
            Assert.Equal(new[] { "M:" + line + " x" }, ParseLine(line + " x"));
            Assert.Equal(new[] { "D:0:17512:7" }, ParseLine(line + "\0\0\r"));
            // Legacy XORs whitespace after the 4th ';' into the checksum: one space fails, two cancel.
            Assert.Equal(new[] { "K:" + line + " " }, ParseLine(line + " "));
            Assert.Equal(new[] { "D:0:17512:7" }, ParseLine(line + "  "));
            Assert.Equal(new[] { "D:0:17512:7" }, ParseLine(line + "\t \t "));
        }

        [Theory]
        [InlineData("")]
        [InlineData("\r")]
        [InlineData("\0")]
        [InlineData("\r\0\r")]
        public void Empty_lines_are_ignored(string line)
        {
            Assert.Empty(ParseLine(line));
        }

        [Fact]
        public void Nul_and_cr_inside_a_line_are_ignored_like_legacy()
        {
            string line = Line("3", "d1", "17512");
            Assert.Equal(new[] { "D:0:17512:7" }, ParseLine("\0" + line.Insert(6, "\0").Insert(2, "\r") + "\0\r"));
            Assert.Equal(new[] { "C:1|Traverse|30.5:7" }, ParseLine(Line("1", "Traverse", "30.5").Insert(10, "\0\0")));
            // Checksum is computed without the ignorable bytes, error reports the raw line.
            string bad = "3;d\01;17512;0;";
            Assert.Equal(new[] { "K:" + bad }, ParseLine(bad));
        }

        [Fact]
        public void Non_ascii_bytes_are_decoded_as_question_mark_like_legacy()
        {
            // Legacy Encoding.ASCII.GetString maps 0x80..0xFF to '?', so the checksum is computed over '?'.
            byte[] line = A(Line("1", "Name", "a?b"));
            line[8] = 0xE9;
            Assert.Equal(new[] { "C:1|Name|a?b:7" }, ParseLine(line));
        }

        [Fact]
        public void Long_line_beyond_stack_scratch_takes_pooled_path()
        {
            string value = new string('v', 3000);
            Assert.Equal(new[] { $"C:1|Big|{value}:7" }, ParseLine(Line("1", "Big", value) + "\0\r"));
        }

        [Fact]
        public void Checksum_matches_byte_xor_for_all_lengths()
        {
            var rnd = new Random(42);
            for (int len = 0; len < 70; len++)
            {
                var b = new byte[len];
                rnd.NextBytes(b);
                int x = 0;
                foreach (byte v in b) x ^= v;
                Assert.Equal(x, FrameParser.Checksum(b));
            }
        }

        [Fact]
        public void Parser_agrees_with_legacy_oracle_on_valid_and_corrupted_corpus()
        {
            var rnd = new Random(1234);
            var corpus = new List<byte[]>();
            string[] cmds = { "d1", "d2", "TraverseRPM", "GetHardwareID", "Status", "d3" };
            for (int i = 0; i < 400; i++)
            {
                string cmd = cmds[rnd.Next(cmds.Length)];
                string value = rnd.Next(4) switch
                {
                    0 => rnd.Next(-30000, 30000).ToString(CultureInfo.InvariantCulture),
                    1 => (rnd.Next(150000, 200000) / 10.0).ToString("0.0", CultureInfo.InvariantCulture),
                    2 => "",
                    _ => rnd.Next(17000, 18000).ToString(CultureInfo.InvariantCulture),
                };
                byte[] line = A(Line(rnd.Next(1, 200).ToString(CultureInfo.InvariantCulture), cmd, value) + (rnd.Next(2) == 0 ? "\r" : ""));
                corpus.Add(line);
                // Single-byte corruptions at every position with assorted replacement bytes.
                byte[] replacements = { (byte)';', 0, (byte)'\r', (byte)'0', (byte)'9', (byte)'.', (byte)'-', (byte)' ', (byte)'x', 0xC3, (byte)'+' };
                for (int k = 0; k < 4; k++)
                {
                    var c = (byte[])line.Clone();
                    int pos = rnd.Next(c.Length);
                    c[pos] = rnd.Next(3) == 0 ? (byte)rnd.Next(1, 256) : replacements[rnd.Next(replacements.Length)];
                    if (c[pos] == (byte)'\n') c[pos] = (byte)'n';
                    corpus.Add(c);
                }
            }

            int compared = 0, divergences = 0;
            foreach (byte[] line in corpus)
            {
                var outcome = LegacyOracle.Classify(line, out string[] f);
                var events = ParseLine(line);
                string context = Encoding.Latin1.GetString(line);

                if (outcome == LegacyOracle.Outcome.Ignored)
                {
                    // Legacy dropped anything without exactly 5 fields; we report it (or ignore an empty line).
                    if (f.Length == 1 && f[0].Length == 0) Assert.Empty(events);
                    else Assert.Equal(new[] { "M:" + context }, events);
                    compared++;
                    continue;
                }

                bool trailingGarbage = f[4].Trim().Length != 0;
                bool legacyCsUnparseable = !short.TryParse(f[3], out _);
                if (trailingGarbage)
                {
                    // Documented divergence: legacy ignored field 5; the contract makes it malformed.
                    Assert.Equal(new[] { "M:" + context }, events);
                    divergences++;
                    continue;
                }
                if (outcome == LegacyOracle.Outcome.Accepted && legacyCsUnparseable)
                {
                    // Documented divergence: legacy turned a failed Int16.TryParse into 0 and matched a zero XOR.
                    Assert.Equal(new[] { "K:" + context }, events);
                    divergences++;
                    continue;
                }

                Assert.Single(events);
                string e = events[0];
                if (outcome == LegacyOracle.Outcome.ChecksumError)
                {
                    Assert.True(e == "K:" + context, $"{Convert.ToHexString(line)} {context} -> {e}");
                }
                else if (f[1] == "d1" || f[1] == "d2")
                {
                    bool ok = double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                              && Math.Round(d, MidpointRounding.AwayFromZero) is double rd
                              && rd >= int.MinValue && rd <= int.MaxValue;
                    if (ok)
                        Assert.Equal($"D:{(f[1] == "d1" ? 0 : 1)}:{(int)Math.Round(d, MidpointRounding.AwayFromZero)}:7", e);
                    else
                        Assert.Equal("M:" + context, e); // legacy silently ignored these
                }
                else
                {
                    Assert.Equal($"C:{f[0]}|{f[1]}|{f[2]}:7", e);
                }
                compared++;
            }
            Assert.True(compared > 1500, $"compared {compared}");
            Assert.True(divergences < compared / 10, $"divergences {divergences}");
        }
    }
}

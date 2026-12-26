using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class ExifProfileTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrips_Ifd0_ExifSubIfd_And_Gps_Tags(bool bigEndian)
    {
        var profile = new ExifProfile(bigEndian)
            .SetString(ExifTag.Make, "DocuNet Camera")
            .SetString(ExifTag.Model, "DN-1000")
            .SetString(ExifTag.Software, "DocuNet 0.6")
            .SetString(ExifTag.DateTime, "2026:12:20 23:30:00")
            .SetString(ExifTag.Artist, "Alice")
            .SetString(ExifTag.Copyright, "Copyright 2026")
            .SetUInt16(ExifTag.Orientation, (ushort)ExifOrientation.RightTop)
            .SetRational(ExifTag.XResolution, new ExifRational(300, 1))
            .SetRational(ExifTag.YResolution, new ExifRational(300, 1))
            .SetUInt16(ExifTag.ResolutionUnit, 2)
            .SetRational(ExifTag.ExposureTime, new ExifRational(1, 250))
            .SetRational(ExifTag.FNumber, new ExifRational(28, 10))
            .SetUInt16(ExifTag.IsoSpeedRatings, 400)
            .SetSignedRational(ExifTag.ExposureBiasValue, new ExifSignedRational(-1, 3))
            .SetRational(ExifTag.FocalLength, new ExifRational(50, 1))
            .SetString(ExifTag.DateTimeOriginal, "2026:12:20 23:29:59")
            .SetString(ExifTag.LensModel, "50mm f/1.8")
            .SetBytes(ExifTag.ExifVersion, "0232"u8.ToArray())
            .SetGpsCoordinates(39.7392, -104.9903);

        byte[] raw = profile.ToByteArray();
        Assert.Equal(bigEndian ? (byte)'M' : (byte)'I', raw[0]);

        // ExifMetadata.TryGetOrientation agrees with the serialized profile.
        Assert.True(ExifMetadata.TryGetOrientation(raw, out ExifOrientation orientation));
        Assert.Equal(ExifOrientation.RightTop, orientation);

        ExifProfile parsed = ExifProfile.Parse(raw);
        Assert.Equal(bigEndian, parsed.BigEndian);
        Assert.Equal(profile.Count, parsed.Count);
        Assert.True(parsed.TryGetString(ExifTag.Make, out string? make) && make == "DocuNet Camera");
        Assert.True(parsed.TryGetString(ExifTag.Model, out string? model) && model == "DN-1000");
        Assert.True(parsed.TryGetString(ExifTag.Software, out string? sw) && sw == "DocuNet 0.6");
        Assert.True(parsed.TryGetString(ExifTag.Artist, out string? artist) && artist == "Alice");
        Assert.True(parsed.TryGetUInt16(ExifTag.Orientation, out ushort orient) && orient == 6);
        Assert.True(parsed.TryGetUInt32(ExifTag.Orientation, out uint orient32) && orient32 == 6);
        Assert.True(parsed.TryGetRational(ExifTag.ExposureTime, out ExifRational exp) && exp == new ExifRational(1, 250));
        Assert.True(parsed.TryGetRational(ExifTag.FNumber, out ExifRational fn) && Math.Abs(fn.ToDouble() - 2.8) < 1e-9);
        Assert.True(parsed.TryGetUInt16(ExifTag.IsoSpeedRatings, out ushort iso) && iso == 400);
        Assert.True(parsed.TryGetSignedRational(ExifTag.ExposureBiasValue, out ExifSignedRational bias) && bias == new ExifSignedRational(-1, 3));
        Assert.True(parsed.TryGetString(ExifTag.LensModel, out string? lens) && lens == "50mm f/1.8");
        Assert.True(parsed.TryGetBytes(ExifTag.ExifVersion, out byte[]? ver) && ver!.SequenceEqual("0232"u8.ToArray()));
        Assert.True(parsed.TryGetBytes(ExifTag.GpsVersionId, out byte[]? gpsVer) && gpsVer!.SequenceEqual(new byte[] { 2, 3, 0, 0 }));

        Assert.True(parsed.TryGetGpsCoordinates(out double lat, out double lon));
        Assert.InRange(lat, 39.7391, 39.7393);
        Assert.InRange(lon, -104.9904, -104.9902);

        // Serialization is canonical: re-serializing the parsed profile reproduces the same bytes.
        Assert.Equal(raw, parsed.ToByteArray());
    }

    public static TheoryData<ExifDataType, object> AllTypeValues() => new()
    {
        { ExifDataType.Byte, (byte)0xAB },
        { ExifDataType.Byte, new byte[] { 1, 2, 3, 4, 5 } },
        { ExifDataType.Ascii, "hello, exif" },
        { ExifDataType.Ascii, string.Empty },
        { ExifDataType.Short, (ushort)0xBEEF },
        { ExifDataType.Short, new ushort[] { 1, 0xFFFF, 3 } },
        { ExifDataType.Long, 0xDEADBEEFu },
        { ExifDataType.Long, new uint[] { 0, uint.MaxValue } },
        { ExifDataType.Rational, new ExifRational(72, 1) },
        { ExifDataType.Rational, new[] { new ExifRational(1, 2), new ExifRational(uint.MaxValue, 0) } },
        { ExifDataType.SByte, (sbyte)-5 },
        { ExifDataType.SByte, new sbyte[] { -128, 0, 127, -1, 5 } },
        { ExifDataType.Undefined, new byte[] { 0, 0xFF, 0x7F } },
        { ExifDataType.Undefined, new byte[] { 9 } },
        { ExifDataType.SShort, (short)-12345 },
        { ExifDataType.SShort, new short[] { short.MinValue, short.MaxValue, -1 } },
        { ExifDataType.SLong, int.MinValue },
        { ExifDataType.SLong, new[] { -1, 0, int.MaxValue } },
        { ExifDataType.SRational, new ExifSignedRational(-7, 3) },
        { ExifDataType.SRational, new[] { new ExifSignedRational(int.MinValue, -1), new ExifSignedRational(5, 0) } },
        { ExifDataType.Float, 3.25f },
        { ExifDataType.Float, new[] { -0.5f, float.MaxValue, float.Epsilon } },
        { ExifDataType.Double, Math.PI },
        { ExifDataType.Double, new[] { -1e300, 0.1, double.Epsilon } },
    };

    [Theory]
    [MemberData(nameof(AllTypeValues))]
    public void Every_Data_Type_Round_Trips_As_Scalar_And_Array_In_Both_Byte_Orders(ExifDataType type, object value)
    {
        foreach (bool bigEndian in new[] { false, true })
        {
            foreach (ExifIfd ifd in new[] { ExifIfd.Ifd0, ExifIfd.ExifSubIfd, ExifIfd.Gps })
            {
                var profile = new ExifProfile(bigEndian).SetValue(ifd, 0xC123, type, value);
                byte[] raw = profile.ToByteArray();
                AssertWordAligned(raw);

                ExifProfile parsed = ExifProfile.Parse(raw);
                Assert.Equal(1, parsed.Count);
                Assert.True(parsed.TryGetValue(ifd, 0xC123, out ExifEntry? entry));
                Assert.Equal(type, entry!.DataType);
                AssertValueEqual(value, entry.Value);
                Assert.Equal(raw, parsed.ToByteArray());
            }
        }
    }

    [Fact]
    public void Big_And_Little_Endian_Encode_The_Same_Values_With_Swapped_Bytes()
    {
        static ExifProfile Make(bool be) => new ExifProfile(be)
            .SetUInt16(ExifTag.Orientation, 0x0102)
            .SetValue(ExifIfd.Ifd0, 0xC000, ExifDataType.Long, 0x01020304u);

        byte[] le = Make(false).ToByteArray();
        byte[] be = Make(true).ToByteArray();
        Assert.Equal("II"u8.ToArray(), le[..2]);
        Assert.Equal("MM"u8.ToArray(), be[..2]);
        Assert.Equal(42, BinaryPrimitives.ReadUInt16LittleEndian(le.AsSpan(2)));
        Assert.Equal(42, BinaryPrimitives.ReadUInt16BigEndian(be.AsSpan(2)));
        Assert.Equal(le.Length, be.Length);

        // Orientation entry (first in IFD0): value field starts at 8 + 2 + 8.
        Assert.Equal(0x0102, BinaryPrimitives.ReadUInt16LittleEndian(le.AsSpan(18)));
        Assert.Equal(0x0102, BinaryPrimitives.ReadUInt16BigEndian(be.AsSpan(18)));
        Assert.True(ExifProfile.Parse(be).TryGetUInt32(ExifTag.Orientation, out uint o) && o == 0x0102);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_Profile_Serializes_To_A_Minimal_Valid_Tiff(bool bigEndian)
    {
        byte[] raw = new ExifProfile(bigEndian).ToByteArray();
        Assert.Equal(14, raw.Length); // header (8) + entry count (2) + next-IFD pointer (4)
        Assert.True(ExifProfile.TryParse(raw, out ExifProfile? parsed));
        Assert.Equal(0, parsed!.Count);
        Assert.Equal(bigEndian, parsed.BigEndian);
        Assert.Empty(parsed.GetEntries());
        Assert.False(parsed.TryGetGpsCoordinates(out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Odd_Sized_Payloads_Keep_Directories_And_Values_Word_Aligned(bool bigEndian)
    {
        var profile = new ExifProfile(bigEndian)
            .SetString(ExifTag.Make, "Odd")          // 4 bytes inline
            .SetString(ExifTag.Model, "Model5")      // 7 bytes out of line
            .SetBytes(ExifTag.UserComment, [1, 2, 3, 4, 5])
            .SetString(ExifTag.LensModel, "Lens-123")  // 9 bytes
            .SetValue(ExifIfd.Ifd0, 0xC001, ExifDataType.SByte, new sbyte[] { 1, 2, 3, 4, 5, 6, 7 })
            .SetGpsCoordinates(1, 2);
        byte[] raw = profile.ToByteArray();
        AssertWordAligned(raw);
        Assert.Equal(raw, ExifProfile.Parse(raw).ToByteArray());
    }

    [Fact]
    public void TryParse_Rejects_Malformed_And_Truncated_Inputs_Without_Throwing()
    {
        Assert.False(ExifProfile.TryParse([], out _));
        Assert.False(ExifProfile.TryParse("II"u8, out _));
        Assert.False(ExifProfile.TryParse("II\x2A\x00\x08\x00\x00"u8, out _)); // 7 bytes
        Assert.False(ExifProfile.TryParse("not exif"u8, out _));
        Assert.False(ExifProfile.TryParse("IM\x2A\x00\x08\x00\x00\x00\x00\x00\x00\x00\x00\x00"u8, out _)); // bad byte order
        Assert.False(ExifProfile.TryParse("II\x2B\x00\x08\x00\x00\x00\x00\x00\x00\x00\x00\x00"u8, out _)); // magic 43
        Assert.False(ExifProfile.TryParse("II\x2A\x00\x00\x00\x00\x00"u8, out _)); // offset < 8
        Assert.False(ExifProfile.TryParse("II\x2A\x00\xFF\x00\x00\x00"u8, out _)); // offset past end
        Assert.False(ExifProfile.TryParse("Exif\0\0"u8, out _));
        Assert.Throws<FormatException>(() => ExifProfile.Parse("bad"u8));

        // IFD0 claims more entries than the data holds.
        Assert.False(ExifProfile.TryParse(Tiff([(0x010F, 2, 1, Le(0x41))], declaredCount: 50), out _));
    }

    [Fact]
    public void TryParse_Requires_The_Four_Byte_Next_Ifd_Pointer()
    {
        byte[] full = Tiff([(0x0112, 3, 1, Le(6))]);
        Assert.True(ExifProfile.TryParse(full, out ExifProfile? ok));
        Assert.True(ok!.TryGetUInt16(ExifTag.Orientation, out ushort o) && o == 6);

        for (int cut = 1; cut <= 4; cut++)
        {
            Assert.False(ExifProfile.TryParse(full.AsSpan(0, full.Length - cut), out _));
        }

        // A truncated sub-IFD is ignored but IFD0 still parses.
        byte[] withSub = Tiff([(0x0112, 3, 1, Le(6)), (0x8769, 4, 1, Le(38))], tail: [1, 0, 0x9A, 0x82, 5, 0]);
        Assert.True(ExifProfile.TryParse(withSub, out ExifProfile? partial));
        Assert.Equal(1, partial!.Count);
    }

    [Fact]
    public void TryParse_Skips_Zero_Count_Unknown_Type_And_Out_Of_Range_Entries()
    {
        byte[] raw = Tiff(
        [
            (0x010F, 2, 0, Le(0)),               // ASCII count 0
            (0x0110, 5, 0, Le(0)),               // RATIONAL count 0
            (0x0111, 3, 0, Le(0)),               // SHORT count 0
            (0x0112, 3, 1, Le(3)),               // valid Orientation
            (0x0113, 99, 1, Le(1)),              // unknown type
            (0x0114, 5, uint.MaxValue, Le(8)),   // huge count
            (0x0115, 4, 2, Le(0xFFFFFFF0)),      // offset past end
            (0x0116, 12, 0x2000_0000, Le(8)),    // huge doubles (count * 8 overflows int)
            (0x0117, 7, 5, Le(1000)),            // offset + length past end
        ]);

        Assert.True(ExifProfile.TryParse(raw, out ExifProfile? profile));
        Assert.Equal(1, profile!.Count);
        Assert.True(profile.TryGetUInt16(ExifTag.Orientation, out ushort o) && o == 3);
    }

    [Fact]
    public void TryParse_Keeps_The_First_Of_Duplicate_Tags_And_Never_Stores_Pointer_Tags()
    {
        byte[] raw = Tiff(
        [
            (0x0112, 3, 1, Le(2)),
            (0x0112, 3, 1, Le(7)),
            (0x8769, 3, 1, Le(8)),   // SHORT pointer: not a valid pointer, must not become an entry
            (0x8825, 4, 2, Le(8)),   // count 2: not a valid pointer either
        ]);

        Assert.True(ExifProfile.TryParse(raw, out ExifProfile? profile));
        Assert.Equal(1, profile!.Count);
        Assert.True(profile.TryGetUInt16(ExifTag.Orientation, out ushort o) && o == 2);
        Assert.False(profile.TryGetValue(ExifIfd.Ifd0, 0x8769, out _));
        Assert.False(profile.TryGetValue(ExifIfd.Ifd0, 0x8825, out _));

        // Re-serializing does not emit dangling or duplicate pointer tags.
        byte[] again = profile.ToByteArray();
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(again.AsSpan(8)));
    }

    [Fact]
    public void TryParse_Ignores_Sub_Ifd_Cycles_And_Shared_Offsets()
    {
        // Both sub-IFD pointers reference IFD0 itself.
        byte[] selfLoop = Tiff([(0x0112, 3, 1, Le(1)), (0x8769, 4, 1, Le(8)), (0x8825, 4, 1, Le(8))]);
        Assert.True(ExifProfile.TryParse(selfLoop, out ExifProfile? p1));
        Assert.Single(p1!.GetEntries());
        Assert.Equal(ExifIfd.Ifd0, p1.GetEntries()[0].Ifd);

        // GPS pointer equals the Exif pointer: the shared directory is read once, as the Exif SubIFD.
        int sub = 8 + 2 + (3 * 12) + 4;
        byte[] subIfd = [1, 0, 0x9A, 0x82, 4, 0, 1, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0];
        byte[] shared = Tiff([(0x0112, 3, 1, Le(1)), (0x8769, 4, 1, Le((uint)sub)), (0x8825, 4, 1, Le((uint)sub))], tail: subIfd);
        Assert.True(ExifProfile.TryParse(shared, out ExifProfile? p2));
        Assert.Equal(2, p2!.Count);
        Assert.True(p2.TryGetValue(ExifIfd.ExifSubIfd, 0x829A, out ExifEntry? e) && e!.Value is uint v && v == 7);
        Assert.False(p2.TryGetValue(ExifIfd.Gps, 0x829A, out _));
    }

    [Fact]
    public void TryParse_Never_Throws_On_Random_Or_Mutated_Input()
    {
        var rng = new Random(20261221);
        byte[] valid = new ExifProfile(bigEndian: true)
            .SetString(ExifTag.Make, "Fuzz")
            .SetRational(ExifTag.ExposureTime, new ExifRational(1, 60))
            .SetValue(ExifIfd.ExifSubIfd, 0xC000, ExifDataType.Double, new[] { 1.0, 2.0 })
            .SetGpsCoordinates(-33.8688, 151.2093)
            .ToByteArray();

        for (int i = 0; i < 3000; i++)
        {
            byte[] input;
            if (i % 3 == 0)
            {
                input = new byte[rng.Next(0, 96)];
                rng.NextBytes(input);
                if (input.Length >= 4)
                {
                    input[0] = input[1] = (byte)(i % 2 == 0 ? 'I' : 'M');
                    input[2] = (byte)(i % 2 == 0 ? 42 : 0);
                    input[3] = (byte)(i % 2 == 0 ? 0 : 42);
                }
            }
            else
            {
                input = (byte[])valid.Clone();
                int mutations = rng.Next(1, 8);
                for (int m = 0; m < mutations; m++)
                {
                    input[rng.Next(4, input.Length)] = (byte)rng.Next(256);
                }

                if (i % 5 == 0)
                {
                    input = input[..rng.Next(0, input.Length)];
                }
            }

            if (ExifProfile.TryParse(input, out ExifProfile? parsed))
            {
                // Whatever was accepted must serialize and parse back to the same entries.
                ExifProfile reparsed = ExifProfile.Parse(parsed!.ToByteArray());
                Assert.Equal(parsed.Count, reparsed.Count);
                _ = parsed.TryGetGpsCoordinates(out _, out _);
            }
        }
    }

    [Fact]
    public void Ascii_Handles_Non_Ascii_Latin1_And_Embedded_Nul_Predictably()
    {
        // Non-ASCII text is written as UTF-8 and read back unchanged.
        var profile = new ExifProfile().SetString(ExifTag.Artist, "Zoë Müller – 東京");
        ExifProfile parsed = ExifProfile.Parse(profile.ToByteArray());
        Assert.True(parsed.TryGetString(ExifTag.Artist, out string? artist));
        Assert.Equal("Zoë Müller – 東京", artist);

        // Legacy Latin-1 bytes (invalid UTF-8) are decoded as Latin-1; text after the first NUL is ignored.
        byte[] raw = Tiff([(0x013B, 2, 8, Le(26))], tail: [(byte)'C', (byte)'a', (byte)'f', 0xE9, 0, (byte)'X', (byte)'Y', 0]);
        Assert.True(ExifProfile.TryParse(raw, out ExifProfile? legacy));
        Assert.True(legacy!.TryGetString(ExifTag.Artist, out string? cafe));
        Assert.Equal("Café", cafe);

        // A missing NUL terminator is tolerated.
        byte[] unterminated = Tiff([(0x010F, 2, 3, [(byte)'A', (byte)'B', (byte)'C', 0x7A])]);
        Assert.True(ExifProfile.Parse(unterminated).TryGetString(ExifTag.Make, out string? abc) && abc == "ABC");

        Assert.Throws<ArgumentException>(() => new ExifProfile().SetString(ExifTag.Artist, "A\0B"));
        Assert.Throws<ArgumentException>(() => new ExifEntry(ExifIfd.Ifd0, 0x013B, ExifDataType.Ascii, "\0"));

        // The serialized string is exactly its UTF-8 bytes plus one NUL.
        byte[] ascii = new ExifProfile().SetString(ExifTag.Make, "Canon").ToByteArray();
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(ascii.AsSpan(8 + 2 + 4)));
    }

    [Fact]
    public void SetValue_Copies_Every_Mutable_Array_Type()
    {
        object[] arrays =
        [
            new byte[] { 1, 2 }, new ushort[] { 1, 2 }, new uint[] { 1, 2 }, new sbyte[] { 1, 2 }, new short[] { 1, 2 },
            new[] { 1, 2 }, new[] { new ExifRational(1, 2), new ExifRational(3, 4) },
            new[] { new ExifSignedRational(1, 2), new ExifSignedRational(3, 4) }, new[] { 1f, 2f }, new[] { 1d, 2d },
        ];
        ExifDataType[] types =
        [
            ExifDataType.Byte, ExifDataType.Short, ExifDataType.Long, ExifDataType.SByte, ExifDataType.SShort,
            ExifDataType.SLong, ExifDataType.Rational, ExifDataType.SRational, ExifDataType.Float, ExifDataType.Double,
        ];

        var profile = new ExifProfile();
        for (int i = 0; i < arrays.Length; i++)
        {
            var original = (Array)arrays[i];
            var snapshot = (Array)original.Clone();
            ushort tag = (ushort)(0xC000 + i);
            profile.SetValue(ExifIfd.Ifd0, tag, types[i], original);
            Array.Clear(original); // caller mutates its own array after SetValue

            Assert.True(profile.TryGetValue(ExifIfd.Ifd0, tag, out ExifEntry? entry));
            var exposed = (Array)entry!.Value;
            AssertValueEqual(snapshot, exposed);

            Array.Clear(exposed); // caller mutates the array it got back
            AssertValueEqual(snapshot, entry.Value);
            AssertValueEqual(snapshot, profile.GetEntries().Single(e => e.TagId == tag).Value);
        }

        // Undefined bytes, typed helpers, and the ExifEntry constructor are covered too.
        byte[] undefined = [9, 8, 7];
        profile.SetBytes(ExifTag.UserComment, undefined);
        undefined[0] = 0;
        Assert.True(profile.TryGetBytes(ExifTag.UserComment, out byte[]? got) && got![0] == 9);
        got[1] = 0;
        Assert.True(profile.TryGetBytes(ExifTag.UserComment, out byte[]? again) && again![1] == 8);

        ExifRational[] dms = [new(1, 1), new(2, 1), new(3, 1)];
        profile.SetRationals(ExifTag.GpsLatitude, dms);
        dms[0] = new ExifRational(99, 1);
        Assert.True(profile.TryGetRationals(ExifTag.GpsLatitude, out ExifRational[]? r) && r![0] == new ExifRational(1, 1));
        r[0] = default;
        Assert.True(profile.TryGetRationals(ExifTag.GpsLatitude, out ExifRational[]? r2) && r2![0] == new ExifRational(1, 1));

        int[] ctorArray = [5, 6];
        var standalone = new ExifEntry(ExifIfd.Gps, 0x00FF, ExifDataType.SLong, ctorArray);
        ctorArray[0] = 0;
        Assert.Equal(new[] { 5, 6 }, (int[])standalone.Value);
        profile.SetValue(standalone);
        Assert.True(profile.TryGetValue(ExifIfd.Gps, 0x00FF, out ExifEntry? copied) && ((int[])copied!.Value)[0] == 5);
    }

    [Fact]
    public void Validation_Guards_Reject_Bad_Input()
    {
        var profile = new ExifProfile().SetString(ExifTag.Artist, "Bob");
        Assert.True(profile.Remove(ExifTag.Artist));
        Assert.False(profile.Remove(ExifTag.Artist));
        Assert.Equal(0, profile.Count);

        Assert.Throws<ArgumentException>(() => profile.SetValue(ExifIfd.Ifd0, 0x8769, ExifDataType.Long, 0u));
        Assert.Throws<ArgumentException>(() => profile.SetValue(ExifIfd.Ifd0, 0x8825, ExifDataType.Long, 0u));
        Assert.Throws<ArgumentException>(() => profile.SetValue(ExifIfd.Ifd0, 0x010F, ExifDataType.Short, "wrong type"));
        Assert.Throws<ArgumentException>(() => profile.SetValue(ExifIfd.Ifd0, 0x010F, ExifDataType.Long, (ushort)1));
        Assert.Throws<ArgumentException>(() => profile.SetValue(ExifIfd.Ifd0, 0xC000, ExifDataType.Short, Array.Empty<ushort>()));
        Assert.Throws<ArgumentException>(() => profile.SetBytes(ExifTag.UserComment, []));
        Assert.Throws<ArgumentException>(() => profile.SetRationals(ExifTag.GpsLatitude, []));
        Assert.Throws<ArgumentNullException>(() => profile.SetValue(ExifIfd.Ifd0, 0xC000, ExifDataType.Short, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => profile.SetValue((ExifIfd)7, 0xC000, ExifDataType.Short, (ushort)1));
        Assert.Throws<ArgumentOutOfRangeException>(() => profile.SetValue(ExifIfd.Ifd0, 0xC000, (ExifDataType)13, 1u));
        Assert.Throws<ArgumentOutOfRangeException>(() => profile.SetBytes(ExifTag.UserComment, [1], ExifDataType.Short));
        Assert.Throws<ArgumentOutOfRangeException>(() => ((ExifTag)0x123456).GetIfd());
        Assert.Equal(0, profile.Count);

        // Pointer tag IDs are ordinary tags inside the sub-directories.
        profile.SetValue(ExifIfd.ExifSubIfd, 0x8769, ExifDataType.Long, 1u);
        Assert.Equal(1, ExifProfile.Parse(profile.ToByteArray()).Count);
    }

    [Fact]
    public void Directory_Entry_Limit_Is_Enforced()
    {
        var profile = new ExifProfile();
        int added = 0;
        for (int tag = 0; tag <= ushort.MaxValue && added < ushort.MaxValue - 2; tag++)
        {
            if (tag is 0x8769 or 0x8825)
            {
                continue;
            }

            profile.SetValue(ExifIfd.Ifd0, (ushort)tag, ExifDataType.Byte, (byte)tag);
            added++;
        }

        Assert.Throws<InvalidOperationException>(() => profile.SetValue(ExifIfd.Ifd0, 0xFFFF, ExifDataType.Byte, (byte)1));

        // Replacing an existing tag and adding to other directories still works; IFD0 keeps room for both pointers.
        profile.SetValue(ExifIfd.Ifd0, 0, ExifDataType.Byte, (byte)42);
        profile.SetGpsCoordinates(10, 20).SetUInt16(ExifTag.IsoSpeedRatings, 100);
        byte[] raw = profile.ToByteArray();
        Assert.Equal(ushort.MaxValue, BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(8)));
        ExifProfile parsed = ExifProfile.Parse(raw);
        Assert.Equal(profile.Count, parsed.Count);
        Assert.True(parsed.TryGetGpsCoordinates(out double lat, out _) && Math.Abs(lat - 10) < 1e-6);
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(-0.0, 45.0)]
    [InlineData(45.0, -0.0)]
    [InlineData(-1e-12, -1e-12)]
    [InlineData(90.0, 180.0)]
    [InlineData(-90.0, -180.0)]
    [InlineData(89.999999999, -179.999999999)]
    [InlineData(51.5007, -0.1246)]
    [InlineData(-33.8568, 151.2153)]
    public void Gps_Coordinates_Round_Trip_At_Edges(double latitude, double longitude)
    {
        foreach (bool bigEndian in new[] { false, true })
        {
            var profile = new ExifProfile(bigEndian).SetGpsCoordinates(latitude, longitude);
            ExifProfile parsed = ExifProfile.Parse(profile.ToByteArray());
            Assert.True(parsed.TryGetGpsCoordinates(out double lat, out double lon));
            Assert.Equal(latitude, lat, 1e-6);
            Assert.Equal(longitude, lon, 1e-6);
            Assert.InRange(lat, -90.0, 90.0);
            Assert.InRange(lon, -180.0, 180.0);
            if (Math.Abs(latitude) < 1e-9)
            {
                Assert.False(double.IsNegative(lat), "zero latitude must not read back as -0");
                Assert.True(parsed.TryGetString(ExifTag.GpsLatitudeRef, out string? latRef) && latRef == "N");
            }

            if (Math.Abs(longitude) < 1e-9)
            {
                Assert.False(double.IsNegative(lon), "zero longitude must not read back as -0");
                Assert.True(parsed.TryGetString(ExifTag.GpsLongitudeRef, out string? lonRef) && lonRef == "E");
            }
        }
    }

    [Theory]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    [InlineData(90.0000001, 0.0)]
    [InlineData(-90.0000001, 0.0)]
    [InlineData(0.0, 180.0000001)]
    [InlineData(0.0, -181.0)]
    public void SetGpsCoordinates_Rejects_Out_Of_Range_Values(double latitude, double longitude)
    {
        var profile = new ExifProfile();
        Assert.Throws<ArgumentOutOfRangeException>(() => profile.SetGpsCoordinates(latitude, longitude));
        Assert.Equal(0, profile.Count);
    }

    [Fact]
    public void TryGetGpsCoordinates_Rejects_Invalid_Stored_Values()
    {
        static ExifProfile Valid() => new ExifProfile().SetGpsCoordinates(10, 20);

        Assert.False(Valid().SetString(ExifTag.GpsLatitudeRef, "X").TryGetGpsCoordinates(out _, out _));
        Assert.False(Valid().SetString(ExifTag.GpsLongitudeRef, "").TryGetGpsCoordinates(out _, out _));
        Assert.False(Valid().SetRationals(ExifTag.GpsLatitude, [new(10, 0), new(0, 1), new(0, 1)]).TryGetGpsCoordinates(out _, out _));
        Assert.False(Valid().SetRationals(ExifTag.GpsLongitude, [new(20, 1), new(0, 1)]).TryGetGpsCoordinates(out _, out _));
        Assert.False(Valid().SetRationals(ExifTag.GpsLatitude, [new(91, 1), new(0, 1), new(0, 1)]).TryGetGpsCoordinates(out _, out _));
        Assert.False(Valid().SetRationals(ExifTag.GpsLongitude, [new(180, 1), new(0, 1), new(1, 1)]).TryGetGpsCoordinates(out _, out _));
        ExifProfile noRef = Valid();
        Assert.True(noRef.Remove(ExifTag.GpsLatitudeRef));
        Assert.False(noRef.TryGetGpsCoordinates(out _, out _));

        ExifProfile negative = Valid().SetValue(ExifIfd.Gps, 0x0002, ExifDataType.SRational,
            new[] { new ExifSignedRational(10, 1), new ExifSignedRational(-5, 1), new ExifSignedRational(0, 1) });
        Assert.False(negative.TryGetGpsCoordinates(out double nLat, out double nLon));
        Assert.Equal(0, nLat);
        Assert.Equal(0, nLon);
        ExifProfile negativeDenominator = Valid().SetValue(ExifIfd.Gps, 0x0002, ExifDataType.SRational,
            new[] { new ExifSignedRational(10, -1), new ExifSignedRational(0, 1), new ExifSignedRational(0, 1) });
        Assert.False(negativeDenominator.TryGetGpsCoordinates(out _, out _));

        // Non-negative signed rationals and lowercase / padded references are accepted.
        ExifProfile signed = Valid()
            .SetValue(ExifIfd.Gps, 0x0002, ExifDataType.SRational, new[] { new ExifSignedRational(10, 1), new ExifSignedRational(30, 1), new ExifSignedRational(0, 1) })
            .SetString(ExifTag.GpsLatitudeRef, "s ")
            .SetString(ExifTag.GpsLongitudeRef, "w");
        Assert.True(signed.TryGetGpsCoordinates(out double lat, out double lon));
        Assert.Equal(-10.5, lat, 1e-9);
        Assert.Equal(-20, lon, 1e-9);
    }

    [Fact]
    public void RasterImage_Integration_And_JpegPrefix_Parsing()
    {
        var profile = new ExifProfile()
            .SetString(ExifTag.Make, "Acme")
            .SetUInt16(ExifTag.Orientation, (ushort)ExifOrientation.BottomRight);

        var img = new RasterImage(8, 6, PixelFormat.Rgb24).WithExifProfile(profile);
        Assert.Equal(ExifOrientation.BottomRight, img.Orientation);
        Assert.True(img.TryGetExifProfile(out ExifProfile? parsed));
        Assert.True(parsed!.TryGetString(ExifTag.Make, out string? make) && make == "Acme");

        // Leading "Exif\0\0" prefix (as in JPEG APP1) is accepted by TryParse.
        byte[] prefixed = [.. "Exif\0\0"u8, .. img.ExifProfile];
        Assert.True(ExifProfile.TryParse(prefixed, out ExifProfile? fromPrefixed));
        Assert.True(fromPrefixed!.TryGetString(ExifTag.Make, out string? m2) && m2 == "Acme");

        // WithOrientation edits keep the typed tags intact.
        RasterImage reoriented = img.WithOrientation(ExifOrientation.LeftTop);
        Assert.True(reoriented.TryGetExifProfile(out ExifProfile? edited));
        Assert.True(edited!.TryGetString(ExifTag.Make, out string? m3) && m3 == "Acme");
        Assert.True(edited.TryGetUInt16(ExifTag.Orientation, out ushort o) && o == (ushort)ExifOrientation.LeftTop);

        Assert.False(new RasterImage(2, 2, PixelFormat.Rgb24).TryGetExifProfile(out ExifProfile? none));
        Assert.Null(none);
        Assert.Throws<ArgumentNullException>(() => img.WithExifProfile((ExifProfile)null!));
    }

    [Fact]
    public void TryParse_Rejects_Shared_Payload_Amplification()
    {
        // 128 tags all reference one 8 KiB payload: ~10 KiB of input would decode (and re-serialize) to 1 MiB.
        const int Tags = 128;
        const int PayloadSize = 8192;
        uint payloadOffset = (uint)(8 + 2 + (Tags * 12) + 4);
        var entries = new (ushort Tag, ushort Type, uint Count, byte[] Field)[Tags];
        for (int i = 0; i < Tags; i++)
        {
            entries[i] = ((ushort)(0xC000 + i), 7, PayloadSize, Le(payloadOffset));
        }

        byte[] bomb = Tiff(entries, tail: new byte[PayloadSize]);
        Assert.False(ExifProfile.TryParse(bomb, out ExifProfile? none));
        Assert.Null(none);
        Assert.Throws<FormatException>(() => ExifProfile.Parse(bomb));

        // The same payload referenced once is fine.
        byte[] single = Tiff([(0xC000, 7, PayloadSize, Le(8 + 2 + 12 + 4))], tail: new byte[PayloadSize]);
        Assert.True(ExifProfile.TryParse(single, out ExifProfile? ok));
        Assert.Equal(1, ok!.Count);

        // ASCII payloads count double (UTF-16 in memory, Latin-1 -> UTF-8 on write): 5 shared 8 KiB strings exceed the budget.
        uint stringOffset = 8 + 2 + (5 * 12) + 4;
        byte[] strings = Tiff(
            [.. Enumerable.Range(0, 5).Select(i => ((ushort)(0xC000 + i), (ushort)2, (uint)PayloadSize, Le(stringOffset)))],
            tail: Enumerable.Repeat((byte)0xE9, PayloadSize).ToArray());
        Assert.False(ExifProfile.TryParse(strings, out _));
    }

    [Fact]
    public void Interoperability_Pointer_Is_Never_Kept_Or_Set()
    {
        // Exif SubIFD at 26 holds ExposureTime and an Interoperability IFD pointer (0xA005).
        byte[] sub =
        [
            2, 0,
            0x9A, 0x82, 4, 0, 1, 0, 0, 0, 7, 0, 0, 0,
            0x05, 0xA0, 4, 0, 1, 0, 0, 0, 8, 0, 0, 0,
            0, 0, 0, 0,
        ];
        byte[] raw = Tiff([(0x8769, 4, 1, Le(8 + 2 + 12 + 4))], tail: sub);
        ExifProfile parsed = ExifProfile.Parse(raw);
        Assert.Equal(1, parsed.Count);
        Assert.False(parsed.TryGetValue(ExifIfd.ExifSubIfd, 0xA005, out _));
        Assert.Equal(1, ExifProfile.Parse(parsed.ToByteArray()).Count);

        Assert.Throws<ArgumentException>(() => parsed.SetValue(ExifIfd.ExifSubIfd, 0xA005, ExifDataType.Long, 8u));
        Assert.Throws<ArgumentException>(() => parsed.SetValue(new ExifEntry(ExifIfd.ExifSubIfd, 0xA005, ExifDataType.Long, 8u)));

        // 0xA005 is an ordinary tag in the other directories.
        parsed.SetValue(ExifIfd.Ifd0, 0xA005, ExifDataType.Long, 8u).SetValue(ExifIfd.Gps, 0xA005, ExifDataType.Long, 8u);
        Assert.Equal(3, ExifProfile.Parse(parsed.ToByteArray()).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Copyright_Keeps_The_Exif_232_Photographer_Editor_Dual_String(bool bigEndian)
    {
        var profile = new ExifProfile(bigEndian).SetString(ExifTag.Copyright, "Alice\0Edit");
        byte[] raw = profile.ToByteArray();
        Assert.True(raw.AsSpan().IndexOf("Alice\0Edit\0"u8) > 0);

        ExifProfile parsed = ExifProfile.Parse(raw);
        Assert.True(parsed.TryGetString(ExifTag.Copyright, out string? copyright));
        Assert.Equal("Alice\0Edit", copyright);
        Assert.Equal(raw, parsed.ToByteArray());

        // Trailing NULs are the terminator: "Alice\0Edit\0" is stored as "Alice\0Edit"; an editor-only notice keeps its leading NUL.
        Assert.True(new ExifProfile().SetString(ExifTag.Copyright, "Alice\0Edit\0").TryGetString(ExifTag.Copyright, out string? trimmed));
        Assert.Equal("Alice\0Edit", trimmed);
        var editorOnly = ExifProfile.Parse(new ExifProfile(bigEndian).SetValue(ExifIfd.Ifd0, 0x8298, ExifDataType.Ascii, "\0Bob").ToByteArray());
        Assert.True(editorOnly.TryGetString(ExifTag.Copyright, out string? bob) && bob == "\0Bob");

        // Raw data with several trailing NULs parses with only the embedded one kept.
        byte[] rawDual = Tiff([(0x8298, 2, 6, Le(26))], tail: [(byte)'P', 0, (byte)'E', 0, 0, 0]);
        Assert.True(ExifProfile.Parse(rawDual).TryGetString(ExifTag.Copyright, out string? pe) && pe == "P\0E");

        // Embedded NULs stay rejected for every other ASCII tag, including 0x8298 outside IFD0.
        Assert.Throws<ArgumentException>(() => new ExifProfile().SetString(ExifTag.Artist, "Alice\0Edit"));
        Assert.Throws<ArgumentException>(() => new ExifProfile().SetValue(ExifIfd.ExifSubIfd, 0x8298, ExifDataType.Ascii, "A\0B"));
    }

    [Fact]
    public void Array_Values_Must_Match_The_Exact_Element_Type()
    {
        // The CLR treats int[] as uint[], sbyte[] as byte[], etc.; none of these may slip through.
        var profile = new ExifProfile();
        (ExifDataType Type, object Value)[] mismatched =
        [
            (ExifDataType.Long, new[] { -1, 2 }),
            (ExifDataType.SLong, new uint[] { 1, 2 }),
            (ExifDataType.Short, new short[] { -1, 2 }),
            (ExifDataType.SShort, new ushort[] { 1, 2 }),
            (ExifDataType.Byte, new sbyte[] { -1, 2 }),
            (ExifDataType.Undefined, new sbyte[] { -1, 2 }),
            (ExifDataType.SByte, new byte[] { 1, 2 }),
            (ExifDataType.Long, new[] { -1 }),
        ];
        foreach ((ExifDataType type, object value) in mismatched)
        {
            Assert.Throws<ArgumentException>(() => profile.SetValue(ExifIfd.Ifd0, 0xC000, type, value));
            Assert.Throws<ArgumentException>(() => new ExifEntry(ExifIfd.Ifd0, 0xC000, type, value));
        }

        Assert.Throws<ArgumentException>(() => profile.SetBytes(ExifTag.UserComment, (byte[])(object)new sbyte[] { -1, 2 }));
        Assert.Equal(0, profile.Count);

        // SByte data is never returned as unsigned bytes, whether set or parsed.
        profile.SetValue(ExifIfd.ExifSubIfd, 0x9286, ExifDataType.SByte, new sbyte[] { -1, 2 });
        Assert.False(profile.TryGetBytes(ExifTag.UserComment, out byte[]? fromSet));
        Assert.Null(fromSet);
        Assert.False(ExifProfile.Parse(profile.ToByteArray()).TryGetBytes(ExifTag.UserComment, out _));
        Assert.False(profile.SetValue(ExifIfd.ExifSubIfd, 0x9286, ExifDataType.SByte, (sbyte)-1).TryGetBytes(ExifTag.UserComment, out _));
    }

    [Fact]
    public void Single_Element_Arrays_Are_Stored_As_Scalars()
    {
        var profile = new ExifProfile()
            .SetValue(ExifIfd.Ifd0, 0x0112, ExifDataType.Short, new ushort[] { 6 })
            .SetRationals(ExifTag.XResolution, [new ExifRational(300, 1)])
            .SetValue(ExifIfd.ExifSubIfd, 0xA002, ExifDataType.Long, new uint[] { 640 })
            .SetValue(ExifIfd.ExifSubIfd, 0x9204, ExifDataType.SRational, new[] { new ExifSignedRational(-1, 3) })
            .SetBytes(ExifTag.GpsAltitudeRef, [1], ExifDataType.Byte)
            .SetBytes(ExifTag.UserComment, [9]);

        Assert.True(profile.TryGetUInt16(ExifTag.Orientation, out ushort o) && o == 6);
        Assert.True(profile.TryGetValue(ExifTag.Orientation, out ExifEntry? oe) && oe!.Value is ushort);
        Assert.True(profile.TryGetRational(ExifTag.XResolution, out ExifRational x) && x == new ExifRational(300, 1));
        Assert.True(profile.TryGetRationals(ExifTag.XResolution, out ExifRational[]? xs) && xs!.Length == 1);
        Assert.True(profile.TryGetUInt32(ExifTag.PixelXDimension, out uint w) && w == 640);
        Assert.True(profile.TryGetSignedRational(ExifTag.ExposureBiasValue, out ExifSignedRational b) && b == new ExifSignedRational(-1, 3));
        Assert.True(profile.TryGetValue(ExifTag.GpsAltitudeRef, out ExifEntry? alt) && alt!.Value is byte);
        Assert.True(profile.TryGetBytes(ExifTag.GpsAltitudeRef, out byte[]? altBytes) && altBytes!.SequenceEqual(new byte[] { 1 }));
        Assert.True(profile.TryGetValue(ExifTag.UserComment, out ExifEntry? uc) && uc!.Value is byte[] { Length: 1 });

        // In-memory values match what the parser produces for a count of 1.
        ExifProfile parsed = ExifProfile.Parse(profile.ToByteArray());
        foreach (ExifEntry entry in profile.GetEntries())
        {
            Assert.True(parsed.TryGetValue(entry.Ifd, entry.TagId, out ExifEntry? p));
            AssertValueEqual(entry.Value, p!.Value);
        }
    }

    [Fact]
    public void TryGetGpsCoordinates_Rejects_Out_Of_Range_Minutes_And_Seconds_And_Normalizes_Negative_Zero()
    {
        static ExifProfile Valid() => new ExifProfile().SetGpsCoordinates(10, 20);

        Assert.False(Valid().SetRationals(ExifTag.GpsLatitude, [new(10, 1), new(120, 1), new(90, 1)]).TryGetGpsCoordinates(out _, out _));
        Assert.False(Valid().SetRationals(ExifTag.GpsLatitude, [new(10, 1), new(60, 1), new(0, 1)]).TryGetGpsCoordinates(out _, out _));
        Assert.False(Valid().SetRationals(ExifTag.GpsLongitude, [new(20, 1), new(0, 1), new(60, 1)]).TryGetGpsCoordinates(out _, out _));
        Assert.True(Valid().SetRationals(ExifTag.GpsLongitude, [new(20, 1), new(59, 1), new(599999, 10000)]).TryGetGpsCoordinates(out _, out _));

        ExifSignedRational[] negZero = [new(0, -1), new(0, -1), new(0, -1)];
        foreach ((string latRef, string lonRef) in new[] { ("N", "E"), ("S", "W") })
        {
            ExifProfile zero = Valid()
                .SetValue(ExifIfd.Gps, 0x0002, ExifDataType.SRational, negZero)
                .SetValue(ExifIfd.Gps, 0x0004, ExifDataType.SRational, negZero)
                .SetString(ExifTag.GpsLatitudeRef, latRef)
                .SetString(ExifTag.GpsLongitudeRef, lonRef);
            Assert.True(zero.TryGetGpsCoordinates(out double lat, out double lon));
            Assert.False(double.IsNegative(lat), "latitude must not be -0");
            Assert.False(double.IsNegative(lon), "longitude must not be -0");
            Assert.Equal(0.0, lat);
            Assert.Equal(0.0, lon);
        }
    }

    [Fact]
    public void An_Invalid_Duplicate_Sub_Ifd_Pointer_Does_Not_Suppress_A_Later_Valid_One()
    {
        // Pointers: back to IFD0, past the end, then the real Exif SubIFD.
        uint sub = 8 + 2 + (3 * 12) + 4;
        byte[] subIfd = [1, 0, 0x9A, 0x82, 4, 0, 1, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0];
        byte[] raw = Tiff([(0x8769, 4, 1, Le(8)), (0x8769, 4, 1, Le(0xFFFF0)), (0x8769, 4, 1, Le(sub))], tail: subIfd);
        Assert.True(ExifProfile.TryParse(raw, out ExifProfile? profile));
        Assert.True(profile!.TryGetValue(ExifIfd.ExifSubIfd, 0x829A, out ExifEntry? e) && e!.Value is uint v && v == 7);

        // Same for GPS, including a pointer whose directory would not fit in the data.
        byte[] gpsRaw = Tiff([(0x8825, 4, 1, Le(66)), (0x8825, 4, 1, Le(8)), (0x8825, 4, 1, Le(sub))], tail: [1, 0, 5, 0, 1, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0]);
        Assert.True(ExifProfile.TryParse(gpsRaw, out ExifProfile? gps));
        Assert.True(gps!.TryGetBytes(ExifTag.GpsAltitudeRef, out byte[]? altRef) && altRef![0] == 1);
    }

    [Fact]
    public void Adding_A_Sub_Ifd_To_A_Full_Parsed_Ifd0_Fails_Eagerly()
    {
        // A parsed IFD0 can hold 65534 ordinary tags (every ID except the two pointer tags).
        const int Count = ushort.MaxValue - 1;
        byte[] raw = new byte[8 + 2 + (Count * 12) + 4];
        "II"u8.CopyTo(raw);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(8), Count);
        int e = 10;
        for (int tag = 0; tag <= ushort.MaxValue; tag++)
        {
            if (tag is 0x8769 or 0x8825)
            {
                continue;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(e), (ushort)tag);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(e + 2), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(e + 4), 1);
            e += 12;
        }

        ExifProfile profile = ExifProfile.Parse(raw);
        Assert.Equal(Count, profile.Count);

        // The first sub-IFD takes the last IFD0 slot; the second has no room for its pointer.
        profile.SetUInt16(ExifTag.IsoSpeedRatings, 100).SetUInt16(ExifTag.IsoSpeedRatings, 200);
        Assert.Throws<InvalidOperationException>(() => profile.SetGpsCoordinates(1, 2));
        Assert.Throws<InvalidOperationException>(() => profile.SetValue(ExifIfd.Gps, 0x0005, ExifDataType.Byte, (byte)0));
        Assert.Equal(Count + 1, profile.Count);

        byte[] written = profile.ToByteArray();
        Assert.Equal(ushort.MaxValue, BinaryPrimitives.ReadUInt16LittleEndian(written.AsSpan(8)));
        Assert.Equal(Count + 1, ExifProfile.Parse(written).Count);

        // Removing the Exif SubIFD entry frees its pointer slot for GPS.
        Assert.True(profile.Remove(ExifTag.IsoSpeedRatings));
        profile.SetValue(ExifIfd.Gps, 0x0005, ExifDataType.Byte, (byte)0);
        Assert.Equal(Count + 1, ExifProfile.Parse(profile.ToByteArray()).Count);
    }

    [Fact]
    public void WithExifProfile_Default_And_Null_Bind_To_The_Span_Overload()
    {
        RasterImage tagged = new RasterImage(2, 2, PixelFormat.Gray8).WithExifProfile(new ExifProfile().SetString(ExifTag.Make, "X"));
        Assert.True(tagged.HasExifProfile);

        // These must compile without CS0121 (ambiguous call) and remove the profile.
        Assert.False(tagged.WithExifProfile(default).HasExifProfile);
        Assert.False(tagged.WithExifProfile(null!).HasExifProfile);
        Assert.False(tagged.WithExifProfile([]).HasExifProfile);
    }

    // ---------------------------------------------------------------- helpers

    private static byte[] Le(uint value)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        return b;
    }

    /// <summary>
    /// Builds a little-endian TIFF with IFD0 at offset 8 holding <paramref name="entries"/> (raw 4-byte value fields),
    /// a zero next-IFD pointer, then <paramref name="tail"/> (at offset <c>8 + 2 + 12n + 4</c>).
    /// </summary>
    private static byte[] Tiff(
        (ushort Tag, ushort Type, uint Count, byte[] Field)[] entries,
        byte[]? tail = null,
        int? declaredCount = null)
    {
        tail ??= [];
        byte[] buffer = new byte[8 + 2 + (entries.Length * 12) + 4 + tail.Length];
        "II"u8.CopyTo(buffer);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8), (ushort)(declaredCount ?? entries.Length));
        for (int i = 0; i < entries.Length; i++)
        {
            int e = 10 + (i * 12);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(e), entries[i].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(e + 2), entries[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(e + 4), entries[i].Count);
            entries[i].Field.CopyTo(buffer, e + 8);
        }

        tail.CopyTo(buffer, buffer.Length - tail.Length);
        return buffer;
    }

    /// <summary>Walks IFD0 and its sub-IFDs, asserting every directory and out-of-line value offset is even.</summary>
    private static void AssertWordAligned(byte[] raw)
    {
        bool be = raw[0] == 'M';
        uint U32(int at) => be ? BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(at)) : BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at));
        ushort U16(int at) => be ? BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(at)) : BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at));
        int[] sizes = [0, 1, 1, 2, 4, 8, 1, 1, 2, 4, 8, 4, 8];

        var pending = new Queue<int>([(int)U32(4)]);
        while (pending.Count > 0)
        {
            int ifd = pending.Dequeue();
            Assert.Equal(0, ifd % 2);
            int count = U16(ifd);
            for (int i = 0; i < count; i++)
            {
                int e = ifd + 2 + (i * 12);
                ushort tag = U16(e);
                ushort type = U16(e + 2);
                long length = (long)U32(e + 4) * sizes[type];
                if (tag is 0x8769 or 0x8825 && ifd == (int)U32(4))
                {
                    pending.Enqueue((int)U32(e + 8));
                }
                else if (length > 4)
                {
                    uint offset = U32(e + 8);
                    Assert.Equal(0u, offset % 2);
                    Assert.True(offset + length <= raw.Length);
                }
            }

            Assert.Equal(0u, U32(ifd + 2 + (count * 12))); // next-IFD pointer
        }

        Assert.Equal(0, raw.Length % 2);
    }

    private static void AssertValueEqual(object expected, object actual)
    {
        Assert.Equal(expected.GetType(), actual.GetType());
        if (expected is Array e)
        {
            var a = (Array)actual;
            Assert.Equal(e.Length, a.Length);
            for (int i = 0; i < e.Length; i++)
            {
                Assert.Equal(e.GetValue(i), a.GetValue(i));
            }
        }
        else
        {
            Assert.Equal(expected, actual);
        }
    }
}

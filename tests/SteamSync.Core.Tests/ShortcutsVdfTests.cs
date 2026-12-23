using SteamSync.Core.Models;
using SteamSync.Core.Steam;

namespace SteamSync.Core.Tests;

public class ShortcutsVdfTests
{
    // Hand-encoded binary KeyValues. Mixed name casing, non-contiguous indices, a nested
    // extension containing a 64-bit number, a UTF-8 name and a tag with index 5.
    private static readonly byte[] Fixture = Convert.FromHexString(
        "0073686F72746375747300003700" +
        "02417070494400FFFFFFFF" +
        "016170706E616D6500436166C3A900" +
        "00457874726100074B00010203040506070808" +
        "0074616773000135004661766F726974650008080808");

    [Fact]
    public void IndependentFixture_RetainsExactFieldsWhileEditing()
    {
        var shortcut = Assert.Single(ShortcutsVdfParser.Parse(Fixture));
        Assert.Equal(7, shortcut.Order);
        Assert.Equal(uint.MaxValue, shortcut.AppId);
        Assert.Equal("Café", shortcut.AppName);
        Assert.Equal("Favorite", Assert.Single(shortcut.Tags));
        Assert.Equal(Fixture, ShortcutsVdfWriter.Serialize([shortcut]));
        shortcut.IsHidden = true;
        var edited = ShortcutsVdfWriter.Serialize([shortcut]);
        Assert.True(edited.AsSpan().StartsWith(Fixture.AsSpan(0, Fixture.Length - 3)));
        Assert.True(Assert.Single(ShortcutsVdfParser.Parse(edited)).IsHidden);
    }

    [Fact]
    public void ParserRejectsEveryTruncatedPrefixAndInvalidFraming()
    {
        for (int length = 0; length < Fixture.Length; length++)
            Assert.Throws<InvalidDataException>(() => ShortcutsVdfParser.Parse(Fixture[..length]));
        Assert.Throws<InvalidDataException>(() => ShortcutsVdfParser.Parse([.. Fixture, 0]));
        var broken = Fixture.ToArray();
        broken[1] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => ShortcutsVdfParser.Parse(broken));
        broken = Fixture.ToArray();
        broken[14] = 9;
        Assert.Throws<InvalidDataException>(() => ShortcutsVdfParser.Parse(broken));
        Assert.Throws<InvalidDataException>(() =>
            ShortcutsVdfWriter.Serialize([new SteamShortcut { AppName = "Split\0Name" }]));
    }

    [Fact]
    public void VdfParserAndWriter_RoundTrip_PreservesData()
    {
        var originalShortcuts = new List<SteamShortcut>
        {
            new SteamShortcut
            {
                Order = 0,
                AppId = 2147483648u, // 0x80000000
                AppName = "Test Game",
                Exe = "\"C:\\Games\\Test.exe\"",
                StartDir = "\"C:\\Games\"",
                IsHidden = false,
                AllowDesktopConfig = true,
                AllowOverlay = true,
                Tags = new List<string> { "SteamSync", "Favorite" }
            }
        };

        var binaryData = ShortcutsVdfWriter.Serialize(originalShortcuts);
        var parsedShortcuts = ShortcutsVdfParser.Parse(binaryData);

        Assert.Single(parsedShortcuts);
        var parsed = parsedShortcuts[0];

        Assert.Equal(originalShortcuts[0].AppId, parsed.AppId);
        Assert.Equal(originalShortcuts[0].AppName, parsed.AppName);
        Assert.Equal(originalShortcuts[0].Exe, parsed.Exe);
        Assert.Equal(originalShortcuts[0].StartDir, parsed.StartDir);
        Assert.Equal(originalShortcuts[0].Tags, parsed.Tags);
    }
}

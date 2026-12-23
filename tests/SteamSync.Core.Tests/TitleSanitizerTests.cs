using SteamSync.Core.Utilities;

namespace SteamSync.Core.Tests;

public class TitleSanitizerTests
{
    [Theory]
    [InlineData("Cyberpunk 2077 [FitGirl Repack]", "Cyberpunk 2077")]
    [InlineData("Hogwarts Legacy - RUNE", "Hogwarts Legacy")]
    [InlineData("The.Witcher.3.v4.0.0-GOG", "The Witcher 3")]
    [InlineData("Terraria_v1.4.4.9", "Terraria")]
    [InlineData("Elden Ring (x64)", "Elden Ring")]
    [InlineData("  Messy   Spacing  - CODEX  ", "Messy Spacing")]
    [InlineData("Call of Duty®", "Call of Duty")]
    [InlineData("Avatar: Frontiers of Pandora™", "Avatar: Frontiers of Pandora")]
    [InlineData("Game© 2024", "Game 2024")]
    [InlineData("Call of Duty Modern Warfare 4", "Call of Duty Modern Warfare 4")]
    [InlineData("Most Wanted [2005]", "Most Wanted 2005")]
    [InlineData("Most.Wanted.2012.v1.2", "Most Wanted 2012")]
    [InlineData("Example - GOTY", "Example - GOTY")]
    [InlineData("Example [Definitive Edition]", "Example Definitive Edition")]
    [InlineData("Example Build 23456", "Example")]
    [InlineData("Game.2.2005", "Game 2 2005")]
    public void Sanitize_CleansSceneAndRepackerTags(string input, string expected)
    {
        var actual = TitleSanitizer.Sanitize(input);
        Assert.Equal(expected, actual);
    }
}

using System.Text.Json;
using SteamSync.Core.Models;
using SteamSync.Core.Data;
using Xunit;

namespace SteamSync.Core.Tests;

public class AppSettingsTests
{
    [Fact]
    public void AppSettings_DefaultValues_IncludeUninstalledGamesIsFalse()
    {
        var settings = new AppSettings();
        Assert.False(settings.IncludeUninstalledGames);
    }

    [Fact]
    public void AppSettings_Serialization_PreservesIncludeUninstalledGames()
    {
        var settings = new AppSettings
        {
            IncludeUninstalledGames = false,
            SteamGridDbApiKey = "test-api-key"
        };

        var json = JsonSerializer.Serialize(settings);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json);

        Assert.NotNull(deserialized);
        Assert.False(deserialized.IncludeUninstalledGames);
        Assert.Equal("test-api-key", deserialized.SteamGridDbApiKey);
    }

    [Fact]
    public void AppSettings_Deserialization_DefaultsToFalseIfMissing()
    {
        var json = "{\"SteamGridDbApiKey\": \"key123\"}";
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(deserialized);
        Assert.False(deserialized.IncludeUninstalledGames);
        Assert.True(deserialized.AutoCheckUpdates);
    }

    [Fact]
    public void AutoCheckUpdates_DefaultsTrueAndPersistsFalse()
    {
        Assert.True(new AppSettings().AutoCheckUpdates);
        var roundTrip = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(new AppSettings { AutoCheckUpdates = false }));
        Assert.NotNull(roundTrip);
        Assert.False(roundTrip.AutoCheckUpdates);
    }

    [Fact]
    public void SortUninstalledLast_DefaultsTrueWhenMissingAndPersistsFalse()
    {
        Assert.True(new AppSettings().SortUninstalledLast);
        var legacy = JsonSerializer.Deserialize<AppSettings>("""{"SteamGridDbApiKey":"k"}""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(legacy);
        Assert.True(legacy.SortUninstalledLast);

        var roundTrip = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(new AppSettings { SortUninstalledLast = false }));
        Assert.NotNull(roundTrip);
        Assert.False(roundTrip.SortUninstalledLast);

        var root = Directory.CreateTempSubdirectory("SteamSync-sort-settings-");
        try
        {
            var path = Path.Combine(root.FullName, "settings.json");
            File.WriteAllText(path, """{"CustomScanDirectories":["relative"]}""");
            var corrupt = new SettingsStore(path);
            Assert.NotNull(corrupt.LoadError);
            Assert.Throws<InvalidOperationException>(() => corrupt.Save(s => s.SortUninstalledLast = false));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void StaleSessionAndInvalidFoldersCannotReplaceSettings()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-settings-");
        try
        {
            var path = Path.Combine(root.FullName, "settings.json");
            var first = new SettingsStore(path);
            first.Save(s => s.SelectedProfiles = ["123"]);
            var stale = new SettingsStore(path);
            first.Save(s => s.SelectedProfiles = ["456"]);
            Assert.Throws<IOException>(() => stale.Save(s => s.IncludeUninstalledGames = true));
            Assert.Throws<JsonException>(() => first.Save(s => s.CustomScanDirectories = ["relative"]));
            Assert.Throws<JsonException>(() => first.Save(s => s.CustomScanDirectories = [root.FullName + "\0"]));
            Assert.Equal("456", Assert.Single(new SettingsStore(path).Current.SelectedProfiles!));
            Assert.Empty(first.Current.CustomScanDirectories);
            File.WriteAllText(path, """{"CustomScanDirectories":["relative"]}""");
            var corrupt = new SettingsStore(path);
            Assert.NotNull(corrupt.LoadError);
            Assert.Throws<InvalidOperationException>(() => corrupt.Save(s => s.IncludeUninstalledGames = true));
            Assert.NotNull(new SettingsStore(path).LoadError);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void InvalidSettingsCannotSelectProfilesOrOverwriteTheBackup()
    {
        var root = Directory.CreateTempSubdirectory("SteamSync-settings-");
        try
        {
            var file = Path.Combine(root.FullName, "settings.json");
            var store = new SettingsStore(file);
            store.Save(s => s.SelectedProfiles = ["123"]);
            store.Save(s => s.IncludeUninstalledGames = true);
            var backup = File.ReadAllBytes(file + ".bak");
            File.WriteAllText(file, """{"SelectedProfiles":["../123"]}""");
            var recovered = new SettingsStore(file);
            Assert.NotNull(recovered.LoadError);
            Assert.Null(recovered.Current.SelectedProfiles);
            recovered.Save(s => s.DetectEpic = false);
            Assert.Equal(backup, File.ReadAllBytes(file + ".bak"));
            Assert.Single(root.GetFiles("*.invalid"));
            Assert.False(new SettingsStore(file).Current.DetectEpic);
        }
        finally { root.Delete(true); }
    }
}

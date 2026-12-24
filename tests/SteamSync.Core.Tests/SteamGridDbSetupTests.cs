using System.Net;
using SteamSync.Core.Data;
using SteamSync.UI.ViewModels;

namespace SteamSync.Core.Tests;

public sealed class SteamGridDbSetupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SteamSync-Setup-");
    private string FilePath => Path.Combine(_root.FullName, "preferences.json");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void MissingKeyPromptsOnceAndSkipPreservesPreferences()
    {
        var store = new SettingsStore(FilePath);
        store.Save(s => { s.SelectedProfiles = ["123"]; s.SteamGridDbApiKey = " "; });
        var settings = new SettingsViewModel(store);
        Assert.NotNull(settings.CreateSetup());
        settings.FinishSetup();
        var reopened = new SettingsStore(FilePath);
        Assert.Null(new SettingsViewModel(reopened).CreateSetup());
        Assert.True(string.IsNullOrWhiteSpace(reopened.Current.SteamGridDbApiKey));
        Assert.Equal("123", Assert.Single(reopened.Current.SelectedProfiles!));
    }

    [Fact]
    public void DamagedSettingsNeverPromptOrOverwrite()
    {
        File.WriteAllText(FilePath, "{");
        var settings = new SettingsViewModel(new SettingsStore(FilePath));
        Assert.Null(settings.CreateSetup());
        settings.FinishSetup();
        Assert.Equal("{", File.ReadAllText(FilePath));
    }

    [Fact]
    public async Task ValidatedKeyPersistsThroughSubsequentSettingsSave()
    {
        var store = new SettingsStore(FilePath);
        var settings = new SettingsViewModel(store);
        Assert.NotNull(settings.CreateSetup());
        using var handler = new Provider(200);
        var setup = new SteamGridDbSetupViewModel(store, handler) { Key = " fixture " };
        await setup.ValidateAndSaveCommand.ExecuteAsync(null);
        Assert.True(setup.Saved);
        Assert.Empty(setup.Key);
        settings.FinishSetup();
        settings.SaveSettingsCommand.Execute(null);
        var reopened = new SettingsStore(FilePath);
        Assert.Equal("fixture", reopened.Current.SteamGridDbApiKey);
        Assert.False(reopened.Current.SteamGridDbSetupDismissed);
        Assert.Null(new SettingsViewModel(reopened).CreateSetup());
    }

    [Theory]
    [InlineData(401, "Invalid key")]
    [InlineData(403, "Invalid key")]
    [InlineData(500, "unavailable")]
    [InlineData(0, "unavailable")]
    [InlineData(201, "unavailable")]
    public async Task RejectsBadCredentialsAndRecoversFromProviderErrors(int code, string message)
    {
        using var handler = new Provider(code);
        var setup = new SteamGridDbSetupViewModel(new SettingsStore(FilePath), handler) { Key = "fixture" };
        await setup.ValidateAndSaveCommand.ExecuteAsync(null);
        Assert.False(setup.Saved);
        Assert.Contains(message, setup.Status);
        Assert.DoesNotContain("fixture", setup.Status);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task ClosingDuringValidationCancelsAndDoesNotSave()
    {
        using var handler = new Provider(-1);
        var setup = new SteamGridDbSetupViewModel(new SettingsStore(FilePath), handler) { Key = "fixture" };
        var pending = setup.ValidateAndSaveCommand.ExecuteAsync(null);
        Assert.True(setup.ValidateAndSaveCommand.IsRunning);
        setup.ValidateAndSaveCommand.Cancel();
        await pending;
        Assert.False(setup.Saved);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void ExistingPreferencesDefaultToManualAndAutomationOnlyChangesWhenIdle()
    {
        File.WriteAllText(FilePath, """{"SelectedProfiles":["42"]}""");
        var settings = new SettingsViewModel(new SettingsStore(FilePath));
        Assert.False(settings.AutoSyncEnabled);
        Assert.Equal(15, settings.AutoSyncMinutes);
        var saves = 0;
        settings.Saved += () => saves++;
        settings.CanSaveDuringSync = false;
        settings.AutoSyncEnabled = true;
        settings.AutoSyncMinutes = 0;
        Assert.False(settings.SaveSettingsCommand.CanExecute(null));
        settings.SaveSettingsCommand.Execute(null);
        Assert.False(new SettingsStore(FilePath).Current.AutoSyncEnabled);
        settings.CanSaveDuringSync = true;
        settings.AutoSyncEnabled = true;
        Assert.True(new SettingsStore(FilePath).Current.AutoSyncEnabled);
        Assert.Equal(1, saves);
        Assert.Equal(15, new SettingsStore(FilePath).Current.AutoSyncMinutes);
        settings.SaveSettingsCommand.Execute(null);
        Assert.Equal(2, saves);
        var reopened = new SettingsStore(FilePath);
        Assert.True(reopened.Current.AutoSyncEnabled);
        Assert.Equal(2, reopened.Current.AutoSyncMinutes);
        Assert.Equal("42", Assert.Single(reopened.Current.SelectedProfiles!));
        settings.AutoSyncEnabled = false;
        Assert.False(new SettingsStore(FilePath).Current.AutoSyncEnabled);
        Assert.Equal(3, saves);
    }

    [Fact]
    public void LiveArtworkRequiresClickAndNeverReplacesAnExistingMarker()
    {
        var store = new SettingsStore(FilePath);
        store.Save(s => { s.SteamInstallPath = _root.FullName; s.LiveArtworkEnabled = false; });
        File.WriteAllText(Path.Combine(_root.FullName, "steam.exe"), "fixture");
        var marker = Path.Combine(_root.FullName, ".cef-enable-remote-debugging");
        var vm = new SettingsViewModel(store);
        vm.AutoSyncEnabled = true;
        Assert.False(File.Exists(marker));
        vm.EnableLiveArtworkCommand.Execute(null);
        Assert.True(new SettingsStore(FilePath).Current.UseLiveArtwork);
        Assert.Equal(0, new FileInfo(marker).Length);
        File.WriteAllText(marker, "existing");
        vm.EnableLiveArtworkCommand.Execute(null);
        vm.DisableLiveArtworkCommand.Execute(null);
        Assert.False(new SettingsStore(FilePath).Current.UseLiveArtwork);
        Assert.Equal("existing", File.ReadAllText(marker));
        Assert.True(store.Current.AutoSyncEnabled);
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("existing")]
    [InlineData("replaced")]
    public void LiveSwitchTracksOnlyTheMarkerItCreatedAcrossSessions(string kind)
    {
        var store = new SettingsStore(FilePath);
        store.Save(s => { s.SteamInstallPath = _root.FullName; s.LiveArtworkEnabled = false; });
        File.WriteAllText(Path.Combine(_root.FullName, "steam.exe"), "fixture");
        var marker = Path.Combine(_root.FullName, ".cef-enable-remote-debugging");
        if (kind == "existing") File.WriteAllText(marker, "");
        var vm = new SettingsViewModel(store);
        vm.LiveArtworkEnabled = true;
        Assert.True(File.Exists(marker));
        if (kind == "replaced")
        {
            File.Move(marker, marker + ".original");
            File.WriteAllText(marker, "");
        }
        var reopened = new SettingsViewModel(new SettingsStore(FilePath));
        Assert.True(reopened.LiveArtworkEnabled);
        reopened.LiveArtworkEnabled = false;
        Assert.False(new SettingsStore(FilePath).Current.UseLiveArtwork);
        Assert.Equal(kind != "owned", File.Exists(marker));
    }

    [Fact]
    public void MarkerFailureRollsBackPreferenceAndReportsProblem()
    {
        var store = new SettingsStore(FilePath);
        store.Save(s => { s.SteamInstallPath = _root.FullName; s.LiveArtworkEnabled = false; });
        File.WriteAllText(Path.Combine(_root.FullName, "steam.exe"), "fixture");
        _root.CreateSubdirectory(".cef-enable-remote-debugging");
        var vm = new SettingsViewModel(store);
        vm.EnableLiveArtworkCommand.Execute(null);
        Assert.False(new SettingsStore(FilePath).Current.UseLiveArtwork);
        Assert.Contains("Could not create", vm.LiveArtworkMessage);
    }

    private sealed class Provider(int code) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("www.steamgriddb.com", request.RequestUri!.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("fixture", request.Headers.Authorization?.Parameter);
            if (code == -1) await Task.Delay(Timeout.Infinite, ct);
            if (code == 0) throw new HttpRequestException("fixture");
            return new HttpResponseMessage((HttpStatusCode)code)
            {
                Content = new StringContent(code == 200 ? """{"success":true,"data":[]}""" : "fixture")
            };
        }
    }
}

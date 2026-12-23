using SteamSync.Core.Models;
using SteamSync.Core.Steam;
using SteamSync.UI.ViewModels;
using Xunit;

namespace SteamSync.Core.Tests;

public class EditGameViewModelTests
{
    [Fact]
    public void EditGameViewModel_InitializesCorrectly_FromDetectedGame()
    {
        var game = new DetectedGame
        {
            Id = 42,
            Title = "Call of Duty 4",
            Platform = "Custom",
            ExePath = @"C:\Games\CoD4\iw4sp.exe",
            StartDir = @"C:\Games\CoD4",
            LaunchArguments = "-fullscreen",
            IsInstalled = true,
            IsVR = false,
            SteamGridDbId = 1234,
            OfficialSteamAppId = 7940
        };

        var vm = new EditGameViewModel(game);

        Assert.Equal("Call of Duty 4", vm.Title);
        Assert.Equal("Custom", vm.Platform);
        Assert.Equal(@"C:\Games\CoD4\iw4sp.exe", vm.ExePath);
        Assert.Equal(@"C:\Games\CoD4", vm.StartDir);
        Assert.Equal("-fullscreen", vm.LaunchArguments);
        Assert.True(vm.IsInstalled);
        Assert.False(vm.IsVR);
        Assert.Equal("1234", vm.SteamGridDbIdText);
        Assert.Equal("7940", vm.OfficialSteamAppIdText);
        Assert.Equal(AppIdGenerator.GenerateShortcutAppId(game.ExePath, game.Title), vm.CalculatedSteamAppId);
    }

    [Fact]
    public void EditGameViewModel_TitleChange_RecalculatesAppId()
    {
        var game = new DetectedGame
        {
            Title = "Original Name",
            ExePath = @"C:\Games\Test\game.exe"
        };

        var vm = new EditGameViewModel(game);
        var initialAppId = vm.CalculatedSteamAppId;

        vm.Title = "Call of Duty: Modern Warfare 4";

        var expectedAppId = AppIdGenerator.GenerateShortcutAppId(@"C:\Games\Test\game.exe", "Call of Duty: Modern Warfare 4");
        Assert.NotEqual(initialAppId, vm.CalculatedSteamAppId);
        Assert.Equal(expectedAppId, vm.CalculatedSteamAppId);
    }

    [Fact]
    public void EditGameViewModel_ExePathChange_RecalculatesAppId()
    {
        var game = new DetectedGame
        {
            Title = "My Game",
            ExePath = @"C:\Games\Test\game.exe"
        };

        var vm = new EditGameViewModel(game);
        var initialAppId = vm.CalculatedSteamAppId;

        vm.ExePath = @"C:\Games\Test\special_launcher.exe";

        var expectedAppId = AppIdGenerator.GenerateShortcutAppId(@"C:\Games\Test\special_launcher.exe", "My Game");
        Assert.NotEqual(initialAppId, vm.CalculatedSteamAppId);
        Assert.Equal(expectedAppId, vm.CalculatedSteamAppId);
    }

    [Fact]
    public void EditGameViewModel_SelectPlatformPreset_UpdatesPlatform()
    {
        var game = new DetectedGame { Title = "Test Game", Platform = "Unknown" };
        var vm = new EditGameViewModel(game);

        vm.SelectPlatformPresetCommand.Execute("Battle.net");

        Assert.Equal("Battle.net", vm.Platform);
    }

    [Fact]
    public void EditGameViewModel_Save_UpdatesOriginalGameProperties()
    {
        var game = new DetectedGame
        {
            Id = 10,
            Title = "Old Name",
            Platform = "Custom",
            ExePath = @"C:\Old\old.exe",
            IsInstalled = false,
            IsVR = false
        };

        var vm = new EditGameViewModel(game)
        {
            Title = "Call of Duty: Modern Warfare 4",
            Platform = "Battle.net",
            ExePath = @"C:\Games\CoD4\iw4sp.exe",
            StartDir = @"C:\Games\CoD4",
            LaunchArguments = "+set fs_game promod",
            IsInstalled = true,
            IsVR = true,
            SteamGridDbIdText = "5678",
            OfficialSteamAppIdText = "440"
        };

        bool? closedWithResult = null;
        vm.RequestClose += res => closedWithResult = res;

        vm.SaveCommand.Execute(null);

        Assert.True(closedWithResult);
        Assert.Equal("Call of Duty: Modern Warfare 4", game.Title);
        Assert.Equal("Battle.net", game.Platform);
        Assert.Equal(@"C:\Games\CoD4\iw4sp.exe", game.ExePath);
        Assert.Equal(@"C:\Games\CoD4", game.StartDir);
        Assert.Equal("+set fs_game promod", game.LaunchArguments);
        Assert.True(game.IsInstalled);
        Assert.True(game.IsVR);
        Assert.Equal(5678, game.SteamGridDbId);
        Assert.Equal(440u, game.OfficialSteamAppId);
        Assert.Equal(AppIdGenerator.GenerateShortcutAppId(game.ExePath, game.Title), game.SteamAppId);
    }

    [Fact]
    public void EditGameViewModel_Save_RejectsEmptyTitle()
    {
        var game = new DetectedGame { Title = "Existing" };
        var vm = new EditGameViewModel(game)
        {
            Title = "   "
        };

        bool? closedWithResult = null;
        vm.RequestClose += res => closedWithResult = res;

        vm.SaveCommand.Execute(null);

        Assert.Null(closedWithResult); // Was not closed
        Assert.True(vm.HasError);
        Assert.False(string.IsNullOrWhiteSpace(vm.ErrorMessage));
        Assert.Equal("Existing", game.Title); // Unchanged
    }

    [Fact]
    public void EditGameViewModel_Cancel_FiresRequestCloseFalse()
    {
        var game = new DetectedGame { Title = "Existing" };
        var vm = new EditGameViewModel(game)
        {
            Title = "Modified But Cancelled"
        };

        bool? closedWithResult = null;
        vm.RequestClose += res => closedWithResult = res;

        vm.CancelCommand.Execute(null);

        Assert.False(closedWithResult);
        Assert.Equal("Existing", game.Title); // Unchanged
    }

    [Fact]
    public void EditGameViewModel_UseExeDirectoryAsStartDir_SetsStartDir()
    {
        var game = new DetectedGame { Title = "Game", ExePath = @"D:\Games\CoD\cod.exe" };
        var vm = new EditGameViewModel(game)
        {
            StartDir = ""
        };

        vm.UseExeDirectoryAsStartDirCommand.Execute(null);

        Assert.Equal(@"D:\Games\CoD", vm.StartDir);
    }
}

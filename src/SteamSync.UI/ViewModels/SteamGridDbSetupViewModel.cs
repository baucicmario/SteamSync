using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamSync.Core.Artwork;
using SteamSync.Core.Data;

namespace SteamSync.UI.ViewModels;

public partial class SteamGridDbSetupViewModel(SettingsStore store, HttpMessageHandler? handler = null) : ViewModelBase
{
    [ObservableProperty] private string _key = string.Empty;
    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private bool _saved;

    [RelayCommand]
    private async Task ValidateAndSaveAsync(CancellationToken ct)
    {
        if (Saved) return;
        var candidate = Key.Trim();
        Status = "Checking your key with SteamGridDB…";
        try
        {
            var result = await MediaService.ValidateKeyAsync(candidate, ct, handler);
            ct.ThrowIfCancellationRequested();
            if (result != KeyValidationResult.Valid)
            {
                Status = result == KeyValidationResult.Invalid
                    ? "Invalid key. Paste just the API key from your SteamGridDB preferences."
                    : "SteamGridDB is unavailable. Check your connection or try again later.";
                return;
            }
            store.Save(s => s.SteamGridDbApiKey = candidate);
            Key = string.Empty;
            Saved = true;
            Status = "Your key is valid and saved. You can now download artwork.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Status = "Validation cancelled.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = "Could not save your key. Check your settings file and try again.";
        }
    }
}

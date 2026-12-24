using System.Net;
using System.Text.Json;
using SteamSync.Core.Models;

namespace SteamSync.Core.Artwork;

public enum KeyValidationResult { Valid, Invalid, Unavailable }

public sealed partial class MediaService
{
    public static async Task<KeyValidationResult> ValidateKeyAsync(
        string key, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        key = key.Trim();
        if (key.Length == 0 || key.Any(c => !char.IsAscii(c) || char.IsControl(c) || char.IsWhiteSpace(c)))
            return KeyValidationResult.Invalid;
        using var client = new MediaHttpClient(key, handler);
        try
        {
            // Exercise the same authenticated search used by Fix Match without sending library data.
            var result = await client.GetJsonAsync<SteamGridDbSearchResponse>(
                $"{MediaHttpClient.GridApi}/search/autocomplete/portal", ct);
            return result.Success && result.Data != null ? KeyValidationResult.Valid : KeyValidationResult.Unavailable;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return KeyValidationResult.Invalid;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException
            or InvalidDataException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return KeyValidationResult.Unavailable;
        }
    }
}

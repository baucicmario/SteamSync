using System.Text.Json.Serialization;

namespace SteamSync.Core.Models;

public class SteamStoreSearchResponse
{
    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("items")]
    public required List<SteamStoreSearchItem> Items { get; set; }
}

public class SteamStoreSearchItem
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public class SteamStoreAppDetailsResponse
{
    [JsonPropertyName("success")]
    public required bool Success { get; set; }

    [JsonPropertyName("data")]
    public SteamStoreAppDetailsData? Data { get; set; }
}

public class SteamStoreAppDetailsData
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("categories")]
    public List<SteamStoreCategory>? Categories { get; set; }
}

public class SteamStoreCategory
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;
}

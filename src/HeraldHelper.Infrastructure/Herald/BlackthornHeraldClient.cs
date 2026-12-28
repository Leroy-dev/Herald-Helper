using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using HeraldHelper.Application.Contracts;
using HeraldHelper.Domain.Models;
using HeraldHelper.Infrastructure.Auth;

namespace HeraldHelper.Infrastructure.Herald;

/// <summary>Blackthorn player lookups go through the game backend's JSON API
/// rather than the herald HTML — the herald aggressively rate-limits (429 after
/// a handful of page scrapes), while the game-live endpoint answers the same
/// data as clean JSON without throttling.</summary>
public sealed class BlackthornHeraldClient : IHeraldClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly Func<ShardAuthBundle>? _getAuth;

    public BlackthornHeraldClient(HttpClient httpClient, Func<ShardAuthBundle>? getAuth = null)
    {
        _httpClient = httpClient;
        _getAuth = getAuth;
    }

    public async Task<TargetProfile?> GetTargetProfileAsync(string targetName, CancellationToken cancellationToken)
    {
        var url = $"https://game-live.blackthorn-daoc.com/api/player/{Uri.EscapeDataString(targetName)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuthHeaders(req);
        using var resp = await _httpClient.SendAsync(req, cancellationToken);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            // Definitive "no such player" — return null (no error) so the
            // orchestrator's negative cache stops re-querying this name.
            return null;
        }
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(cancellationToken);

        var dto = JsonSerializer.Deserialize<PlayerDto>(json, JsonOptions);
        if (dto is null)
        {
            return null;
        }

        var solo = dto.KillsAlbionSolo + dto.KillsMidgardSolo + dto.KillsHiberniaSolo;
        return new TargetProfile(targetName, dto.Guild, dto.Class, dto.Level, dto.RealmRank, solo);
    }

    private void AddAuthHeaders(HttpRequestMessage req)
    {
        var auth = _getAuth?.Invoke();
        if (!string.IsNullOrWhiteSpace(auth?.CookieHeader))
        {
            req.Headers.TryAddWithoutValidation("cookie", auth.CookieHeader);
        }

        if (!string.IsNullOrWhiteSpace(auth?.UserAgent))
        {
            req.Headers.TryAddWithoutValidation("user-agent", auth.UserAgent);
        }
    }

    private sealed class PlayerDto
    {
        [JsonPropertyName("guild")]
        public string? Guild { get; set; }

        [JsonPropertyName("class")]
        public string? Class { get; set; }

        [JsonPropertyName("level")]
        public int? Level { get; set; }

        [JsonPropertyName("realmRank")]
        public string? RealmRank { get; set; }

        [JsonPropertyName("killsAlbionSolo")]
        public int KillsAlbionSolo { get; set; }

        [JsonPropertyName("killsMidgardSolo")]
        public int KillsMidgardSolo { get; set; }

        [JsonPropertyName("killsHiberniaSolo")]
        public int KillsHiberniaSolo { get; set; }
    }
}

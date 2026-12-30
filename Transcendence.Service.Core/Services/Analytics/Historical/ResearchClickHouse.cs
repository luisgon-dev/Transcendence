using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

public sealed class ResearchClickHouseOptions
{
    public string Endpoint { get; set; } = "http://clickhouse:8123/";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public int MaxShardRows { get; set; } = 50000;
    public int ShardsPerRun { get; set; } = 12;
    public int BuildPartitionChampionId { get; set; }
    public string BuildPartitionRole { get; set; } = "";
    public int BuildPartitionMaxRows { get; set; } = 2500;
}

public sealed class ResearchClickHouse(HttpClient client, IOptions<ResearchClickHouseOptions> configuration)
{
    private readonly ResearchClickHouseOptions options = configuration.Value;
    public bool Enabled => !string.IsNullOrWhiteSpace(options.Password);
    internal int MaxShardRows => Math.Clamp(options.MaxShardRows, 1000, 100000);
    internal int ShardsPerRun => Math.Clamp(options.ShardsPerRun, 1, 50);

    internal async Task<string> ExecuteAsync(string sql, CancellationToken ct, IReadOnlyDictionary<string, string>? parameters = null,
        string? data = null)
    {
        var query = "wait_end_of_query=1";
        if (parameters != null)
            foreach (var (name, value) in parameters)
                query += "&param_" + Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(value);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(options.Endpoint), "?" + query));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(options.User + ":" + options.Password)));
        request.Content = new StringContent(data == null ? sql : sql + "\n" + data, Encoding.UTF8, "text/plain");
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    internal static List<T> ReadRows<T>(string body) => body.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonSerializer.Deserialize<T>(line) ?? throw new InvalidDataException("Missing analytical row.")).ToList();
}

internal sealed record ResearchSlice(int ChampionId, Guid Generation, string Patch, string PlatformRegion, string Role,
    string RankTier, int RankProvenance, int Dimension, int DimensionId, long Games, long Wins, long LaneGames, long GoldDiffAt15Sum);

internal sealed record ResearchDimensionCount(string Patch, int Dimension, int DimensionId, long Games, long Wins,
    long LaneGames, long GoldDiffAt15Sum);

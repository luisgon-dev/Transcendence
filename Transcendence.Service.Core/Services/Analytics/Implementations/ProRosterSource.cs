using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

internal static class ProRosterSource
{
    internal sealed class Member
    {
        public required string Puuid { get; init; }
        public required string Platform { get; init; }
        public string? PlayerName { get; init; }
        public string? TeamName { get; init; }
        public bool Pro { get; init; }
        public bool HighElo { get; init; }
        public int? OneTrickChampionId { get; init; }
    }

    internal sealed class Game
    {
        public required MatchParticipant Participant { get; init; }
        public required Member Player { get; init; }
    }

    // A stale roster flag alone cannot qualify a player for a subsequent patch.
    // Keep the independent professional status when one-trick evidence expires.
    public static IQueryable<Member> Members(TranscendenceContext db, string patch, string region, string scope)
    {
        var roster = db.TrackedProSummoners.AsNoTracking()
            .Where(r => r.IsActive && (r.IsPro || r.IsHighEloOtp) && r.Puuid.Trim() != "");
        if (region != "ALL")
        {
            var platforms = AnalyticsScopeMath.ResolvePlatformsForRegion(region);
            roster = roster.Where(r => platforms.Contains(r.PlatformRegion.ToUpper()));
        }

        var members = roster.Select(r => new Member
        {
            Puuid = r.Puuid, Platform = r.PlatformRegion.ToUpper(), PlayerName = r.ProName, TeamName = r.TeamName,
            Pro = r.IsPro, OneTrickChampionId = r.OtpChampionId,
            HighElo = r.IsHighEloOtp && r.OtpSampleSize == 50 && r.OtpGames >= 30 && r.OtpGames <= 50 &&
                      r.OtpChampionId > 0 && r.OtpEvaluatedAtUtc != null &&
                      db.Patches.Any(p => p.Version == patch && p.ReleaseDate <= r.OtpEvaluatedAtUtc)
        });
        return scope switch
        {
            "highelo" => members.Where(r => r.HighElo),
            "all" => members.Where(r => r.Pro || r.HighElo),
            _ => members.Where(r => r.Pro)
        };
    }

    public static IQueryable<Game> Games(TranscendenceContext db, string patch, string region, string scope) =>
        from p in db.MatchParticipants.AsNoTracking().OnPatch(patch).FromCompletedRankedSoloGames()
        where p.Puuid != null && p.ChampionId > 0
        join member in Members(db, patch, region, scope)
            on new { p.Puuid, Platform = p.Match.PlatformRegion }
            equals new { Puuid = (string?)member.Puuid, Platform = (string?)member.Platform }
        select new Game { Participant = p, Player = member };
}

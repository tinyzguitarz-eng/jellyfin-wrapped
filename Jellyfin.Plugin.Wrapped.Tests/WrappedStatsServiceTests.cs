using Jellyfin.Plugin.Wrapped.Configuration;
using Jellyfin.Plugin.Wrapped.Models;
using Jellyfin.Plugin.Wrapped.Services;
using Xunit;

namespace Jellyfin.Plugin.Wrapped.Tests;

public class WrappedStatsServiceTests
{
    [Fact]
    public void MatchUser_MatchesByJellyfinGuidIgnoringDashes()
    {
        var jfUserId = Guid.Parse("a1b2c3d4-e5f6-4789-90ab-cdef12345678");
        var users = new List<TracearrUser>
        {
            new()
            {
                Id = "tracearr-uuid-1",
                Username = "different_name",
                Accounts =
                [
                    new TracearrAccount
                    {
                        ServerType = "jellyfin",
                        ExternalUserId = "a1b2c3d4e5f6478990abcdef12345678",
                        Username = "different_name"
                    }
                ]
            }
        };

        var matched = WrappedStatsService.MatchUser(jfUserId, "skylor", users);
        Assert.NotNull(matched);
        Assert.Equal("tracearr-uuid-1", matched!.Id);
    }

    [Fact]
    public void MatchUser_FallsBackToCaseInsensitiveUsername()
    {
        var users = new List<TracearrUser>
        {
            new()
            {
                Id = "tracearr-uuid-2",
                Username = "Skylor",
                Accounts = []
            }
        };

        var matched = WrappedStatsService.MatchUser(Guid.NewGuid(), "skylor", users);
        Assert.NotNull(matched);
        Assert.Equal("tracearr-uuid-2", matched!.Id);
    }

    [Fact]
    public void FormatOverview_IncludesKeyHighlights()
    {
        var stats = new UserWrappedStats
        {
            Username = "Skylor",
            Year = 2026,
            TotalPlays = 42,
            MoviesWatched = 12,
            EpisodesWatched = 30,
            TotalWatchTimeMs = 36_000_000,
            TopShows = [new RankedStatItem { Name = "Severance", Count = 10, WatchTimeMs = 18_000_000 }],
            TopMovies = [new RankedStatItem { Name = "Dune: Part Two (2024)", Count = 2, WatchTimeMs = 10_000_000 }],
            TopGenres = [new RankedStatItem { Name = "Sci-Fi", Count = 25 }],
            FavoriteDevice = "Moonfin",
            MostActiveMonth = "November"
        };

        var overview = stats.FormatOverview();
        Assert.Contains("Skylor", overview);
        Assert.Contains("Severance", overview);
        Assert.Contains("Dune: Part Two", overview);
        Assert.Contains("Sci-Fi", overview);
        Assert.Contains("Moonfin", overview);
        Assert.Contains("November", overview);
    }

    [Fact]
    public void IsUserPublished_HiddenByDefaultUntilExplicitlySent()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            SelectedUserIds = [PluginConfiguration.NormalizeUserId(userA), PluginConfiguration.NormalizeUserId(userB)]
        };

        Assert.False(config.IsUserPublished(userA));
        Assert.False(config.IsUserPublished(userB));

        config.PublishedUserIds.Add(PluginConfiguration.NormalizeUserId(userA));

        Assert.True(config.IsUserPublished(userA));
        Assert.False(config.IsUserPublished(userB));
    }

    [Fact]
    public void IsUserPublished_RespectsScheduledPublishUtcAndSelection()
    {
        var selectedUser = Guid.NewGuid();
        var unselectedUser = Guid.NewGuid();
        var scheduled = new DateTime(2026, 12, 25, 14, 0, 0, DateTimeKind.Utc);

        var config = new PluginConfiguration
        {
            SelectedUserIds = [PluginConfiguration.NormalizeUserId(selectedUser)],
            ScheduledPublishUtc = scheduled
        };

        // Before scheduled time -> hidden
        Assert.False(config.IsUserPublished(selectedUser, scheduled.AddMinutes(-1)));
        Assert.False(config.IsUserPublished(unselectedUser, scheduled.AddMinutes(-1)));

        // At/after scheduled time -> visible only for selected users
        Assert.True(config.IsUserPublished(selectedUser, scheduled));
        Assert.False(config.IsUserPublished(unselectedUser, scheduled));
    }

    [Fact]
    public void TracearrHistoryJson_DeserializesStringAndFloatDurations()
    {
        const string json = """
        {
          "data": [
            {
              "id": "chain-1",
              "media_type": "episode",
              "media_title": "Pilot",
              "show_title": "Severance",
              "duration_ms": 2715432.5,
              "total_duration_ms": "3600000",
              "season_number": "1",
              "episode_number": 1,
              "year": "",
              "watched": true
            }
          ],
          "meta": { "nextCursor": null, "pageSize": 100 }
        }
        """;

        var page = System.Text.Json.JsonSerializer.Deserialize<TracearrCursorPage<TracearrHistoryItem>>(
            json,
            TracearrClient.JsonOptions);

        Assert.NotNull(page);
        Assert.Single(page!.Data);
        Assert.Equal(2715432L, page.Data[0].DurationMs);
        Assert.Equal(3600000L, page.Data[0].TotalDurationMs);
        Assert.Equal(1, page.Data[0].SeasonNumber);
        Assert.Null(page.Data[0].Year);
    }
}

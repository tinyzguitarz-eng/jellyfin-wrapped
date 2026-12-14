using System.Globalization;
using Jellyfin.Plugin.Wrapped.Channels;
using Jellyfin.Plugin.Wrapped.Configuration;
using Jellyfin.Plugin.Wrapped.Models;
using Jellyfin.Plugin.Wrapped.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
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

        Assert.False(config.IsUserPublished(selectedUser, scheduled.AddMinutes(-1)));
        Assert.False(config.IsUserPublished(unselectedUser, scheduled.AddMinutes(-1)));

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

    [Fact]
    public void BuildChannelItem_SurvivesJellyfin12PlaybackPipeline_DirectPlayAndHls()
    {
        var userId = Guid.Parse("a39c1180-73dc-47fb-8d61-b36684bc7818");
        var item = WrappedChannel.BuildChannelItem(
            userId,
            "Skylor",
            2026,
            "Overview",
            ["Sci-Fi"],
            DateTime.UtcNow,
            DateTime.UtcNow,
            "/config/plugins/Jellyfin.Plugin.Wrapped/wrapped/2026/a39c118073dc47fb8d61b36684bc7818/wrapped.mp4",
            350_000_000);

        // 1. MediaSourceInfo.Id MUST be null/empty before Jellyfin's NormalizeMediaSources runs
        Assert.Single(item.MediaSources);
        Assert.Null(item.MediaSources[0].Id);
        Assert.Equal("G", item.OfficialRating);
        Assert.StartsWith("v2_", item.Id);

        // 2. Simulate Jellyfin 12 ChannelManager.NormalizeMediaSources(dbItem, sources)
        var simulatedDbItemId = Guid.NewGuid();
        var simulatedDbItemIdStr = simulatedDbItemId.ToString("N", CultureInfo.InvariantCulture);
        var normalized = new List<MediaSourceInfo>(item.MediaSources);
        var hasDefault = normalized.Any(i => string.Equals(i.Id, simulatedDbItemIdStr, StringComparison.OrdinalIgnoreCase));
        foreach (var src in normalized)
        {
            if (string.IsNullOrEmpty(src.Id) && !hasDefault)
            {
                src.Id = simulatedDbItemIdStr;
                hasDefault = true;
            }
        }

        // 3. Simulate Jellyfin 12 MediaSourceManager.GetStaticMediaSources user filter:
        //    sources.Where(s => !Guid.TryParse(s.Id, out var sid) || sid.Equals(item.Id))
        var filtered = normalized
            .Where(s => !Guid.TryParse(s.Id, out var sid) || sid.Equals(simulatedDbItemId))
            .ToArray();

        // MUST NOT be empty (otherwise MediaSourceManager.GetPlaybackMediaSources throws IndexOutOfRangeException on mediaSources[0])
        Assert.Single(filtered);

        // 4. Simulate MediaSourceManager.GetPlaybackMediaSources video stream check (avoids remote probe)
        Assert.Contains(filtered[0].MediaStreams, ms => ms.Type == MediaStreamType.Video && ms.Codec == "h264");
        Assert.Contains(filtered[0].MediaStreams, ms => ms.Type == MediaStreamType.Audio && ms.Codec == "aac");

        // 5. Simulate DynamicHlsHelper.GetMasterPlaylistInternal Guid.Parse(mediaSourceId)
        var parsedHlsGuid = Guid.Parse(filtered[0].Id!);
        Assert.Equal(simulatedDbItemId, parsedHlsGuid);
    }

    [Fact]
    public void MultiUserTagIsolation_ShowsOnlyOwnWrappedAndPreservesExistingBlockedTags()
    {
        var adminId = Guid.Parse("416d1a8c-f291-479b-b592-13028fbbf09d");
        var skylorId = Guid.Parse("a39c1180-73dc-47fb-8d61-b36684bc7818");
        var kidsId = Guid.Parse("16d2e7a7-d59c-44a0-ae2a-6addaa56a041");
        var allUsers = new[] { adminId, skylorId, kidsId };

        var adminItem = WrappedChannel.BuildChannelItem(adminId, "admin", 2026, "", [], DateTime.UtcNow, DateTime.UtcNow, "/a.mp4", 100);
        var skylorItem = WrappedChannel.BuildChannelItem(skylorId, "Skylor", 2026, "", [], DateTime.UtcNow, DateTime.UtcNow, "/s.mp4", 100);

        var adminBlocked = WrappedAccessService.ComputeUpdatedBlockedTags(adminId, allUsers, ["nsfw"]);
        var skylorBlocked = WrappedAccessService.ComputeUpdatedBlockedTags(skylorId, allUsers, []);
        var kidsBlocked = WrappedAccessService.ComputeUpdatedBlockedTags(kidsId, allUsers, ["horror"]);

        // Preserves existing non-wrapped tags
        Assert.Contains("nsfw", adminBlocked);
        Assert.Contains("horror", kidsBlocked);

        // Pure alphanumeric tags (never mangled by Jellyfin GetCleanValue)
        Assert.All(adminItem.Tags, t => Assert.Matches("^[a-z0-9]+$", t));
        Assert.All(skylorItem.Tags, t => Assert.Matches("^[a-z0-9]+$", t));

        // Simulate BaseItem.IsVisibleViaTags: item is visible iff none of its tags are in user's BlockedTags
        static bool IsVisible(List<string> itemTags, string[] blockedTags) =>
            !itemTags.Any(t => blockedTags.Contains(t, StringComparer.OrdinalIgnoreCase));

        // admin sees ONLY admin
        Assert.True(IsVisible(adminItem.Tags, adminBlocked));
        Assert.False(IsVisible(skylorItem.Tags, adminBlocked));

        // Skylor sees ONLY Skylor
        Assert.False(IsVisible(adminItem.Tags, skylorBlocked));
        Assert.True(IsVisible(skylorItem.Tags, skylorBlocked));

        // Kids sees NEITHER admin nor Skylor
        Assert.False(IsVisible(adminItem.Tags, kidsBlocked));
        Assert.False(IsVisible(skylorItem.Tags, kidsBlocked));
    }

    [Fact]
    public void PerUserCardSelection_AndXmlRoundTrip_WorksCleanly()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            Theme = new WrappedThemeSettings
            {
                FontFamily = "Poppins",
                BackgroundStyle = "gradient",
                BackgroundColorStart = "#111827",
                BackgroundColorEnd = "#4C1D95",
                AccentColor = "#EC4899",
                TextColor = "#FFFFFF",
                SecondaryTextColor = "#FBCFE8",
                ShowAccentGlow = false
            }
        };

        config.SetEnabledCardsForUser(userA.ToString("N"), [WrappedCardKeys.Intro, WrappedCardKeys.TopMovies, WrappedCardKeys.Outro]);
        config.ActiveThemeId = "custom123";
        config.CustomThemes.Add(new SavedThemePreset
        {
            Id = "custom123",
            Name = "My Neon Theme",
            Theme = config.Theme
        });

        // Round-trip via System.Xml.Serialization.XmlSerializer (same serializer Jellyfin uses)
        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var sw = new StringWriter();
        serializer.Serialize(sw, config);
        using var sr = new StringReader(sw.ToString());
        var roundTripped = (PluginConfiguration)serializer.Deserialize(sr)!;

        Assert.Equal("Poppins", roundTripped.Theme.FontFamily);
        Assert.Equal("gradient", roundTripped.Theme.BackgroundStyle);
        Assert.False(roundTripped.Theme.ShowAccentGlow);
        Assert.Equal("custom123", roundTripped.ActiveThemeId);
        Assert.Single(roundTripped.CustomThemes);
        Assert.Equal("My Neon Theme", roundTripped.CustomThemes[0].Name);

        var cardsA = roundTripped.GetEnabledCardsForUser(userA);
        Assert.Equal([WrappedCardKeys.Intro, WrappedCardKeys.TopMovies, WrappedCardKeys.Outro], cardsA);

        // Unconfigured user defaults to all 7 cards
        var cardsB = roundTripped.GetEnabledCardsForUser(userB);
        Assert.Equal(WrappedCardKeys.All.Count, cardsB.Count);
    }

    [Fact]
    public void RenderSlidePreviewPng_WorksForAllFontsThemesAndSlides()
    {
        var generator = new WrappedVideoGenerator(null!, null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<WrappedVideoGenerator>.Instance);
        var stats = WrappedVideoGenerator.BuildSampleStats(Guid.NewGuid(), "Skylor", 2026);

        var styles = new[] { "per_slide", "gradient", "solid" };
        for (int i = 0; i < WrappedVideoGenerator.AvailableFonts.Count; i++)
        {
            var theme = new WrappedThemeSettings
            {
                FontFamily = WrappedVideoGenerator.AvailableFonts[i],
                BackgroundStyle = styles[i % styles.Length],
                BackgroundColorStart = "#0B0F1A",
                BackgroundColorEnd = "#3B0764",
                AccentColor = "#F59E0B",
                TextColor = "#FFFFFF",
                SecondaryTextColor = "#CBD5E1",
                ShowAccentGlow = true
            };

            foreach (var key in WrappedCardKeys.All)
            {
                // Test both mid-animation keyframe and final settled frame
                foreach (var progress in new[] { 0.35f, 1.0f })
                {
                    var png = generator.RenderSlidePreviewPng(stats, key, theme, 640, progress);
                    Assert.True(png.Length > 2000, $"Expected non-empty PNG for {theme.FontFamily}/{key}@{progress}");
                    Assert.Equal(0x89, png[0]);
                    Assert.Equal(0x50, png[1]);
                    Assert.Equal(0x4E, png[2]);
                    Assert.Equal(0x47, png[3]);
                }
            }
        }

        // Verify all 5 artistic animated background modes render cleanly
        foreach (var artStyle in new[] { "art_mix", "art_aurora", "art_cinema", "art_ocean", "art_nebula" })
        {
            var artTheme = new WrappedThemeSettings { FontFamily = "Poppins", BackgroundStyle = artStyle };
            var png = generator.RenderSlidePreviewPng(stats, WrappedCardKeys.Overview, artTheme, 640, 1.0f);
            Assert.True(png.Length > 2000, $"Expected non-empty PNG for {artStyle}");
            Assert.Equal(0x89, png[0]);
        }

        // Verify circular user profile avatar rendering on Intro and Outro cards
        using var sampleAvatar = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(256, 256, SixLabors.ImageSharp.Color.CornflowerBlue.ToPixel<SixLabors.ImageSharp.PixelFormats.Rgba32>());
        var introWithAvatar = generator.RenderSlidePreviewPng(stats, WrappedCardKeys.Intro, new WrappedThemeSettings { BackgroundStyle = "art_mix" }, 640, 1.0f, sampleAvatar);
        var outroWithAvatar = generator.RenderSlidePreviewPng(stats, WrappedCardKeys.Outro, new WrappedThemeSettings { BackgroundStyle = "art_mix" }, 640, 1.0f, sampleAvatar);
        Assert.True(introWithAvatar.Length > 2000);
        Assert.True(outroWithAvatar.Length > 2000);
        Assert.Equal(0x89, introWithAvatar[0]);
        Assert.Equal(0x89, outroWithAvatar[0]);
    }
}

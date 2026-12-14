using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Wrapped.Configuration;

/// <summary>
/// Canonical card/slide keys supported by the Wrapped video generator.
/// </summary>
public static class WrappedCardKeys
{
    public const string Intro = "intro";
    public const string Overview = "overview";
    public const string TopShows = "top_shows";
    public const string TopMovies = "top_movies";
    public const string TopGenres = "top_genres";
    public const string Habits = "habits";
    public const string Outro = "outro";

    public static readonly IReadOnlyList<string> All =
    [
        Intro,
        Overview,
        TopShows,
        TopMovies,
        TopGenres,
        Habits,
        Outro
    ];

    public static readonly IReadOnlyList<(string Key, string Label, string Description)> Catalog =
    [
        (Intro, "Intro / Title Card", "Year title and personalized greeting"),
        (Overview, "Watch Time & Plays", "Total hours watched, server rank, plays, movies, and episodes"),
        (TopShows, "Top 5 TV Shows", "Most-watched series with episode counts and hours"),
        (TopMovies, "Top 5 Movies", "Most-watched feature films of the year"),
        (TopGenres, "Top Genres (Pie Chart)", "Genre breakdown rendered as an animated pie chart"),
        (Habits, "Viewing Habits", "Monthly plays line graph, busiest month, top day, and biggest binge"),
        (Outro, "Summary / Outro Card", "Final recap and sign-off for next year")
    ];
}

/// <summary>
/// Visual customization settings for generated Wrapped slides and posters.
/// </summary>
public class WrappedThemeSettings
{
    /// <summary>
    /// Font family name: Roboto, Poppins, DMSerifDisplay, or SpaceMono.
    /// </summary>
    public string FontFamily { get; set; } = "Roboto";

    /// <summary>
    /// Primary heading &amp; value text color (hex).
    /// </summary>
    public string TextColor { get; set; } = "#FFFFFF";

    /// <summary>
    /// Subtitle &amp; label text color (hex).
    /// </summary>
    public string SecondaryTextColor { get; set; } = "#CBD5E1";

    /// <summary>
    /// Accent color for bars, badges, highlights, and glow (hex).
    /// </summary>
    public string AccentColor { get; set; } = "#A855F7";

    /// <summary>
    /// Background mode: "per_slide" (curated per-slide palettes), "gradient", or "solid".
    /// </summary>
    public string BackgroundStyle { get; set; } = "per_slide";

    /// <summary>
    /// Primary/top-left background color for gradient or solid mode (hex).
    /// </summary>
    public string BackgroundColorStart { get; set; } = "#0B0F1A";

    /// <summary>
    /// Secondary/bottom-right background color for gradient mode (hex).
    /// </summary>
    public string BackgroundColorEnd { get; set; } = "#3B0764";

    /// <summary>
    /// Whether to draw soft glowing accent circles behind slide content.
    /// </summary>
    public bool ShowAccentGlow { get; set; } = true;

    /// <summary>
    /// Motion style: "replay" (animated card reveals + bars + count-up + transitions),
    /// "smooth" (still slides + smooth transitions), or "classic" (instant cuts).
    /// </summary>
    public string AnimationStyle { get; set; } = "replay";

    /// <summary>
    /// Transition effect between slides: "auto", "fade", "smoothleft", "smoothup", "dissolve", or "circleopen".
    /// </summary>
    public string TransitionStyle { get; set; } = "auto";
}

/// <summary>
/// A named user-saved theme preset (XML-serializable).
/// </summary>
public class SavedThemePreset
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public WrappedThemeSettings Theme { get; set; } = new();
}

/// <summary>
/// Stores which cards/slides are enabled for a specific Jellyfin user (XML-serializable).
/// </summary>
public class UserCardSelection
{
    public string UserId { get; set; } = string.Empty;

    public List<string> EnabledCards { get; set; } = [];
}

/// <summary>
/// Configuration for the Jellyfin Wrapped plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the base URL of the Tracearr instance (e.g. http://tracearr:3000).
    /// </summary>
    public string TracearrUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Tracearr Public API key (trr_pub_...).
    /// </summary>
    public string TracearrApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target year for Wrapped stats. Set to 0 to automatically use the current year.
    /// </summary>
    public int WrappedYear { get; set; } = 0;

    /// <summary>
    /// Gets or sets the display name of the Jellyfin Channel.
    /// </summary>
    public string ChannelName { get; set; } = "Jellyfin Wrapped";

    /// <summary>
    /// Gets or sets how many seconds each stat slide is shown in the generated video.
    /// </summary>
    public int SlideDurationSeconds { get; set; } = 5;

    /// <summary>
    /// Gets or sets the optional Tracearr Server ID to filter history to a specific server.
    /// Leave blank to include all servers associated with the user in Tracearr.
    /// </summary>
    public string TracearrServerId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Jellyfin user IDs (normalized "N" format) selected for Wrapped generation.
    /// </summary>
    public List<string> SelectedUserIds { get; set; } = [];

    /// <summary>
    /// Gets or sets the Jellyfin user IDs (normalized "N" format) whose Wrapped has been explicitly sent/published.
    /// </summary>
    public List<string> PublishedUserIds { get; set; } = [];

    /// <summary>
    /// Gets or sets an optional UTC date/time when generated Wrapped videos for selected users automatically become visible.
    /// </summary>
    public DateTime? ScheduledPublishUtc { get; set; }

    /// <summary>
    /// Gets or sets global visual theme customization settings for generated slides.
    /// </summary>
    public WrappedThemeSettings Theme { get; set; } = new();

    /// <summary>
    /// Gets or sets the optional ID of the currently active custom theme preset (or null if built-in/unsaved).
    /// </summary>
    public string? ActiveThemeId { get; set; }

    /// <summary>
    /// Gets or sets named custom themes saved by the admin via "Save As".
    /// </summary>
    public List<SavedThemePreset> CustomThemes { get; set; } = [];

    /// <summary>
    /// Gets or sets per-user enabled card lists. Users without an entry get all cards enabled.
    /// </summary>
    public List<UserCardSelection> UserCards { get; set; } = [];

    /// <summary>
    /// Gets or sets whether to automatically reset a user's Wrapped video back to Unplayed (0:00)
    /// after playback stops so it stays visible on Jellyfin &amp; Moonfin's Latest row.
    /// </summary>
    public bool KeepInLatestRow { get; set; } = true;

    /// <summary>
    /// Gets or sets a version stamp incremented when Wrapped videos or visibility change to bust Jellyfin's channel cache.
    /// </summary>
    public string DataVersion { get; set; } = "1";

    /// <summary>
    /// Returns the effective Wrapped year (resolving 0 to the current UTC year).
    /// </summary>
    public int GetEffectiveYear() => WrappedYear > 2000 ? WrappedYear : DateTime.UtcNow.Year;

    /// <summary>
    /// Normalizes a GUID or user ID string to lowercase 32-char hex ("N" format).
    /// </summary>
    public static string NormalizeUserId(string userId) =>
        Guid.TryParse(userId, out var g) ? g.ToString("N") : userId.Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();

    /// <summary>
    /// Normalizes a GUID to lowercase 32-char hex ("N" format).
    /// </summary>
    public static string NormalizeUserId(Guid userId) => userId.ToString("N");

    /// <summary>
    /// Returns the ordered list of enabled card keys for the specified user (defaults to all cards).
    /// </summary>
    public List<string> GetEnabledCardsForUser(Guid userId) => GetEnabledCardsForUser(NormalizeUserId(userId));

    /// <summary>
    /// Returns the ordered list of enabled card keys for the specified user (defaults to all cards).
    /// </summary>
    public List<string> GetEnabledCardsForUser(string userId)
    {
        var normalized = NormalizeUserId(userId);
        var entry = UserCards.FirstOrDefault(u =>
            string.Equals(NormalizeUserId(u.UserId), normalized, StringComparison.OrdinalIgnoreCase));

        if (entry is null || entry.EnabledCards is null || entry.EnabledCards.Count == 0)
        {
            return [.. WrappedCardKeys.All];
        }

        var enabledSet = entry.EnabledCards.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordered = WrappedCardKeys.All.Where(k => enabledSet.Contains(k)).ToList();
        return ordered.Count > 0 ? ordered : [.. WrappedCardKeys.All];
    }

    /// <summary>
    /// Sets the enabled card keys for a specific user.
    /// </summary>
    public void SetEnabledCardsForUser(string userId, IEnumerable<string> cardKeys)
    {
        var normalized = NormalizeUserId(userId);
        var validSet = WrappedCardKeys.All.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cleaned = cardKeys
            .Where(k => !string.IsNullOrWhiteSpace(k) && validSet.Contains(k.Trim()))
            .Select(k => k.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existing = UserCards.FirstOrDefault(u =>
            string.Equals(NormalizeUserId(u.UserId), normalized, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.UserId = normalized;
            existing.EnabledCards = cleaned;
        }
        else
        {
            UserCards.Add(new UserCardSelection
            {
                UserId = normalized,
                EnabledCards = cleaned
            });
        }
    }

    /// <summary>
    /// Returns true if the given user is allowed to see their Wrapped right now
    /// (either explicitly sent or past the scheduled publish time for a selected user).
    /// </summary>
    public bool IsUserPublished(string userId, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        var normalized = NormalizeUserId(userId);
        if (PublishedUserIds.Any(id => string.Equals(NormalizeUserId(id), normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var now = utcNow ?? DateTime.UtcNow;
        if (ScheduledPublishUtc.HasValue && now >= ScheduledPublishUtc.Value)
        {
            return SelectedUserIds.Count == 0
                || SelectedUserIds.Any(id => string.Equals(NormalizeUserId(id), normalized, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    /// <summary>
    /// Returns true if the given user is allowed to see their Wrapped right now.
    /// </summary>
    public bool IsUserPublished(Guid userId, DateTime? utcNow = null) =>
        IsUserPublished(NormalizeUserId(userId), utcNow);
}

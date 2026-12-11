using System.Globalization;
using Jellyfin.Plugin.Wrapped.Configuration;
using Jellyfin.Plugin.Wrapped.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped.Tasks;

/// <summary>
/// Scheduled task that generates personalized Wrapped videos for selected Jellyfin users.
/// </summary>
public class WrappedGenerationTask : IScheduledTask
{
    private readonly IUserManager _userManager;
    private readonly TracearrClient _tracearrClient;
    private readonly WrappedVideoGenerator _videoGenerator;
    private readonly WrappedAccessService _accessService;
    private readonly ILogger<WrappedGenerationTask> _logger;

    public WrappedGenerationTask(
        IUserManager userManager,
        TracearrClient tracearrClient,
        WrappedVideoGenerator videoGenerator,
        WrappedAccessService accessService,
        ILogger<WrappedGenerationTask> logger)
    {
        _userManager = userManager;
        _tracearrClient = tracearrClient;
        _videoGenerator = videoGenerator;
        _accessService = accessService;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Generate Jellyfin Wrapped Videos";

    /// <inheritdoc />
    public string Key => "JellyfinWrappedGenerate";

    /// <inheritdoc />
    public string Description => "Fetches yearly watch stats from Tracearr and generates personalized Wrapped videos for selected Jellyfin users.";

    /// <inheritdoc />
    public string Category => "Jellyfin Wrapped";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null ||
            string.IsNullOrWhiteSpace(config.TracearrUrl) ||
            string.IsNullOrWhiteSpace(config.TracearrApiKey))
        {
            _logger.LogWarning("Skipping Jellyfin Wrapped generation: Tracearr URL or API key is not configured.");
            progress.Report(100);
            return;
        }

        var year = config.GetEffectiveYear();
        var allUsers = _userManager.GetUsers().ToList();
        var selectedSet = config.SelectedUserIds
            .Select(PluginConfiguration.NormalizeUserId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var targetUsers = selectedSet.Count > 0
            ? allUsers.Where(u => selectedSet.Contains(PluginConfiguration.NormalizeUserId(u.Id))).ToList()
            : allUsers;

        if (targetUsers.Count == 0)
        {
            progress.Report(100);
            return;
        }

        var tracearrUsers = await _tracearrClient
            .GetUsersAsync(config.TracearrUrl, config.TracearrApiKey, cancellationToken)
            .ConfigureAwait(false);

        for (int i = 0; i < targetUsers.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var user = targetUsers[i];
            try
            {
                await _videoGenerator
                    .GenerateForUserAsync(user.Id, user.Username, year, tracearrUsers, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to generate Wrapped for user {Username}", user.Username);
            }

            progress.Report(((i + 1) / (double)targetUsers.Count) * 95.0);
        }

        config.DataVersion = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        plugin.SaveConfiguration();

        await _accessService
            .SyncUserAccessAndPrivacyAsync(null, config.ChannelName, refreshChannel: true, cancellationToken)
            .ConfigureAwait(false);

        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.DailyTrigger,
                TimeOfDayTicks = TimeSpan.FromHours(4).Ticks
            }
        ];
    }
}

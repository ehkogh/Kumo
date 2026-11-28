namespace Kumo.Plugin.Configuration;

public sealed class KumoOptions
{
    public string ApiUrl { get; private set; } = string.Empty;

    public string ApiSecret { get; private set; } = string.Empty;

    /// <summary>
    /// Relay (and log) unmapped event codes inside the 2026 client's own range instead of
    /// dropping them. For mapping the 2026 event table; off in normal operation.
    /// </summary>
    public bool DiscoveryMode { get; private set; }

    /// <summary>
    /// Where player persistence (PlayerData, PlayerObjects) is kept: one JSON file per world and
    /// user. Defaults to a "persistence" folder beside the plugin.
    /// </summary>
    public string PersistencePath { get; private set; } = string.Empty;

    /// <summary>
    /// Diagnostics: view ids whose every sync bunch (10/11) and ownership change (22) is logged in
    /// full. Comma-separated; empty in normal operation.
    /// </summary>
    public int[] TraceViews { get; private set; } = Array.Empty<int>();

    /// <summary>Closes a room after this many hours, even if players remain. Zero disables it.</summary>
    public int MaxRoomAgeHours { get; private set; } = 24;

    /// <summary>Closes a room after it has had no players for this many minutes. Zero disables it.</summary>
    public int EmptyRoomCloseMinutes { get; private set; } = 30;

    public static bool TryCreate(
        Dictionary<string, string> config,
        out KumoOptions options,
        out string error)
    {
        options = new KumoOptions();

        if (!config.TryGetValue("ApiUrl", out var apiUrl) || string.IsNullOrWhiteSpace(apiUrl))
        {
            error = "ApiUrl is required.";
            return false;
        }

        if (!config.TryGetValue("PhotonApiSecret", out var secret) || string.IsNullOrWhiteSpace(secret))
        {
            error = "PhotonApiSecret is required.";
            return false;
        }

        options.ApiUrl = apiUrl.TrimEnd('/');
        options.ApiSecret = secret;
        options.DiscoveryMode = config.TryGetValue("DiscoveryMode", out var discovery) &&
                                bool.TryParse(discovery, out var enabled) && enabled;
        options.TraceViews = config.TryGetValue("TraceViews", out var traceViews)
            ? traceViews.Split(',').Select(v => int.TryParse(v.Trim(), out var id) ? id : -1).Where(id => id >= 0).ToArray()
            : Array.Empty<int>();
        if (config.TryGetValue("MaxRoomAgeHours", out var maxAge))
        {
            if (!int.TryParse(maxAge, out var hours) || hours < 0 || hours > 720)
            {
                error = "MaxRoomAgeHours must be between 0 and 720.";
                return false;
            }
            options.MaxRoomAgeHours = hours;
        }
        if (config.TryGetValue("EmptyRoomCloseMinutes", out var emptyAge))
        {
            if (!int.TryParse(emptyAge, out var minutes) || minutes < 0 || minutes > 1440)
            {
                error = "EmptyRoomCloseMinutes must be between 0 and 1440.";
                return false;
            }
            options.EmptyRoomCloseMinutes = minutes;
        }
        options.PersistencePath = config.TryGetValue("PersistencePath", out var persistence) && !string.IsNullOrWhiteSpace(persistence)
            ? persistence
            : Path.Combine(Path.GetDirectoryName(typeof(KumoOptions).Assembly.Location) ?? ".", "persistence");
        error = string.Empty;
        return true;
    }
}

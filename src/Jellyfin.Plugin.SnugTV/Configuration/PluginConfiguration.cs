using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SnugTV.Configuration;

/// <summary>Set by the server admin on the plugin's page in the Jellyfin dashboard.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Seerr / Jellyseerr / Overseerr address, e.g. http://192.168.1.10:5055. Empty = no Get button.</summary>
    public string SeerrUrl { get; set; } = string.Empty;

    public string SeerrApiKey { get; set; } = string.Empty;

    /// <summary>Optional: name of a Radarr quality profile used for "Get it in 4K" when there's no separate 4K Radarr.</summary>
    public string FourKProfile { get; set; } = string.Empty;

    /// <summary>Optional TMDB API read access token or v3 key, for actor pages and search without Seerr.</summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>Address people use to reach this server from outside, for links in emails.</summary>
    public string PublicUrl { get; set; } = string.Empty;

    /// <summary>"From" for emails, e.g. "SnugTV &lt;tv@example.com&gt;".</summary>
    public string MailFrom { get; set; } = string.Empty;

    /// <summary>resend, smtp or none.</summary>
    public string MailProvider { get; set; } = "none";

    public string ResendApiKey { get; set; } = string.Empty;

    public string SmtpHost { get; set; } = string.Empty;

    public int SmtpPort { get; set; } = 587;

    public string SmtpUser { get; set; } = string.Empty;

    public string SmtpPassword { get; set; } = string.Empty;

    public bool SmtpSsl { get; set; } = true;

    /// <summary>The most people one house can have.</summary>
    public int MaxProfiles { get; set; } = 6;

    /// <summary>Gets or sets the name this server goes by in the apps and emails ("Home Cinema"). Empty uses the Jellyfin server name.</summary>
    public string Brand { get; set; } = string.Empty;
}

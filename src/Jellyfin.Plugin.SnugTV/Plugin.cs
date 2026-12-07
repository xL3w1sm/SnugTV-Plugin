using Jellyfin.Plugin.SnugTV.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.SnugTV;

/// <summary>SnugTV: houses, profiles and requests for the SnugTV apps.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "SnugTV";

    public override Guid Id => Guid.Parse("5c1e7a2b-9f3d-4c61-8a2e-3b7d0e9f4a11");

    public override string Description => "Houses, profiles and the Get button for the SnugTV apps.";

    /// <summary>Folder where houses.json lives.</summary>
    public string DataDir => DataFolderPath;

    public IEnumerable<PluginPageInfo> GetPages() => new[]
    {
        new PluginPageInfo { Name = Name, EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html" },
    };
}

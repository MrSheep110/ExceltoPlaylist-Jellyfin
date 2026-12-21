using System;
using System.Collections.Generic;
using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Jellyfin.Plugin.ExcelPlaylists.Configuration;

namespace Jellyfin.Plugin.ExcelPlaylists;

/// <summary>
/// Plugin entry point. Registers the Excel playlist configuration page.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public override string Name => "Excel Playlists";

    public override string Description => "Builds Jellyfin playlists from an Excel workbook.";

    public override Guid Id { get; } = Guid.Parse("3f9c1a72-6b48-4e5f-9a21-8d7c6b5a4e3f");

    public static Plugin? Instance { get; private set; }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace),
                EnableInMainMenu = true
            }
        };
    }
}
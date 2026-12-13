using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.SubscriptionGuard.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.SubscriptionGuard;

/// <summary>
/// Subscription Guard — enforces subscription expiry inside Jellyfin: blocks playback for
/// expired accounts with a branded "renew at Example Store" message, nudges
/// customers as expiry nears, and hard-disables lapsed accounts as a backstop.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;

        // XML loading adds the saved NoMessageClients to the defaults already in the list, so it grew by 5 at
        // every start (hundreds of entries after a few weeks). The next save (every guard sync) writes the short list back.
        var nm = Configuration.NoMessageClients ?? new List<string>();   // never throw here: a failed load = no guard at all
        var once = nm.Select(x => (x ?? string.Empty).Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (once.Count != nm.Count || Configuration.NoMessageClients is null)
        {
            Configuration.NoMessageClients = once;
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Subscription Guard";

    public override Guid Id => Guid.Parse("2e81fbac-ad6e-46ee-999c-69d839439a1f");

    public override string Description =>
        "Enforces subscription expiry: blocks expired accounts with a branded renew message and nudges near-expiry customers.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = string.Format(
                CultureInfo.InvariantCulture,
                "{0}.Configuration.configPage.html",
                GetType().Namespace)
        };
    }
}

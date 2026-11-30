using System.Collections.Generic;
using System.Linq;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.ViewModel;

/// <summary>
/// Decides when a batch of plugin results must replace, rather than merge with, the results on screen.
/// </summary>
internal static class ResultClearPolicy
{
    /// <summary>
    /// Identifies which plugins answered a query. When search filters narrow a global query to
    /// Explorer (and maybe Program), plugins left out of the new route never send a batch that would
    /// replace their old rows, so a route change has to clear the list.
    /// </summary>
    internal static string RouteOf(IEnumerable<PluginPair> plugins) =>
        string.Join(',', plugins.Select(plugin => plugin.Metadata.ID));

    internal static bool ShouldClear(
        bool previousIsHome,
        bool currentIsHome,
        string previousActionKeyword,
        string currentActionKeyword,
        string previousRoute,
        string currentRoute)
    {
        if (previousIsHome || currentIsHome)
            return true;

        if (previousActionKeyword != currentActionKeyword)
            return true;

        // Results pushed outside a query carry no route; they must not wipe the list.
        if (previousRoute is null || currentRoute is null)
            return false;

        return previousRoute != currentRoute;
    }
}

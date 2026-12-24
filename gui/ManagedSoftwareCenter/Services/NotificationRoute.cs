using System;
using System.Collections.Generic;

namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>
/// The page a clicked notification opens, as the cimian:// link for that page.
/// </summary>
public static class NotificationRoute
{
    /// <summary>
    /// Null means the click opens nothing: the notification was dismissed.
    /// </summary>
    public static Uri? For(IDictionary<string, string> arguments)
    {
        if (!arguments.TryGetValue("action", out var action))
            return null;

        switch (action)
        {
            case "viewUpdates":
            case "restart":
            case "logout":
                return new Uri("cimian://updates");
            case "viewItem":
                return arguments.TryGetValue("item", out var item) && !string.IsNullOrWhiteSpace(item)
                    ? new Uri($"cimian://item/{Uri.EscapeDataString(item)}")
                    : new Uri("cimian://updates");
            default:
                return null;
        }
    }
}

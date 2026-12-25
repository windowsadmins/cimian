namespace Cimian.Core.Services;

/// <summary>A page of Managed Software Center that a link may open.</summary>
public enum AppLinkPage
{
    Software,
    Categories,
    MyItems,
    Updates,
    History,
    Category,
    Item,
    UpdateDetail,
}

/// <summary>
/// A parsed <c>cimian://</c> link.
/// </summary>
/// <remarks>
/// Any web page or mail message can hand a link to Managed Software Center, so a link is
/// untrusted input. All it can express is a page to show, plus the name of an item or
/// category to look up on it. No link installs or removes software, runs a command,
/// restarts or signs out, or opens a file or address.
/// </remarks>
public sealed record AppLink(AppLinkPage Page, string? Name = null)
{
    public const string Scheme = "cimian";

    private const int MaxLinkLength = 1024;
    private const int MaxNameLength = 200;

    /// <summary>True when a command-line argument is meant to be a link, valid or not.</summary>
    public static bool IsLink(string? argument) =>
        argument is not null && argument.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The link a process was started with. The registered command passes exactly one quoted
    /// argument, so a link that arrives with other arguments around it has broken out of its
    /// quotes and is refused.
    /// </summary>
    public static AppLink? FromArguments(IReadOnlyList<string> arguments) =>
        arguments.Count == 1 ? Parse(arguments[0]) : null;

    /// <summary>
    /// The arguments in a whole command line, without the program's own path when it leads.
    /// </summary>
    public static IReadOnlyList<string> ArgumentsOf(string? commandLine)
    {
        var tokens = BootstrapArgsBuilder.TokenizeWindowsCommandLine(commandLine ?? string.Empty);
        return tokens.Count > 0 && tokens[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? tokens.Skip(1).ToList()
            : tokens;
    }

    /// <summary>
    /// Reads Cimian's forms (<c>cimian://item/Name</c>) and Munki's page names
    /// (<c>cimian://detail-Name</c>). Null when the link names no page.
    /// </summary>
    public static AppLink? Parse(string? link)
    {
        if (link is null || link.Length > MaxLinkLength || !IsLink(link))
            return null;

        // Read as text, not through Uri, which lower-cases the host and rejects the
        // spaces that item names carry.
        var rest = link[(Scheme.Length + 1)..].TrimStart('/');

        var fragment = rest.IndexOf('#');
        if (fragment >= 0)
            rest = rest[..fragment];

        var query = string.Empty;
        var question = rest.IndexOf('?');
        if (question >= 0)
        {
            query = rest[(question + 1)..];
            rest = rest[..question];
        }

        var segments = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return new AppLink(AppLinkPage.Software);
        if (segments.Length > 2)
            return null;

        var verb = segments[0];
        var argument = segments.Length == 2 ? segments[1] : QueryName(query);

        switch (verb.ToLowerInvariant())
        {
            case "item" or "showitem":
                return Named(AppLinkPage.Item, argument, AppLinkPage.Software);
            case "updatedetail":
                return Named(AppLinkPage.UpdateDetail, argument, AppLinkPage.Updates);
            case "category":
                return Named(AppLinkPage.Category, argument, AppLinkPage.Categories);
        }

        // Everything left is a single page name.
        if (segments.Length != 1)
            return null;

        if (verb.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            verb = verb[..^".html".Length];

        if (Prefixed(verb, "updatedetail-") is { } update)
            return Named(AppLinkPage.UpdateDetail, update, AppLinkPage.Updates);
        if (Prefixed(verb, "detail-") is { } detail)
            return Named(AppLinkPage.Item, detail, AppLinkPage.Software);
        if (Prefixed(verb, "category-") is { } category)
        {
            return category.Equals("all", StringComparison.OrdinalIgnoreCase)
                ? new AppLink(AppLinkPage.Software)
                : Named(AppLinkPage.Category, category, AppLinkPage.Categories);
        }

        // Munki's filtered lists have no Cimian page.
        if (Prefixed(verb, "filter-") is not null || Prefixed(verb, "developer-") is not null)
            return new AppLink(AppLinkPage.Software);

        return verb.ToLowerInvariant() switch
        {
            "software" => new AppLink(AppLinkPage.Software),
            "categories" => new AppLink(AppLinkPage.Categories),
            "myitems" => new AppLink(AppLinkPage.MyItems),
            "updates" or "notify" => new AppLink(AppLinkPage.Updates),
            "history" => new AppLink(AppLinkPage.History),
            _ => null,
        };
    }

    private static string? Prefixed(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? text[prefix.Length..] : null;

    private static string? QueryName(string query)
    {
        foreach (var pair in query.Split('&'))
        {
            if (pair.StartsWith("name=", StringComparison.OrdinalIgnoreCase))
                return pair["name=".Length..].Replace('+', ' ');
        }
        return null;
    }

    private static AppLink? Named(AppLinkPage page, string? argument, AppLinkPage withoutName)
    {
        if (string.IsNullOrEmpty(argument))
            return new AppLink(withoutName);

        var name = Uri.UnescapeDataString(argument);
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name.Any(char.IsControl))
            return null;

        // A name is only ever matched against the catalog, but nothing shaped like a path
        // gets that far. Category names may contain a slash.
        if (page != AppLinkPage.Category && (name is "." or ".." || name.IndexOfAny(['/', '\\']) >= 0))
            return null;

        return new AppLink(page, name);
    }
}

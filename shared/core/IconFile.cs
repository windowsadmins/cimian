using System.Security.Cryptography;

namespace Cimian.Core;

/// <summary>How the client and makecatalogs name and hash an item's icon.</summary>
public static class IconFile
{
    /// <summary>
    /// icon_name when set, otherwise "&lt;name&gt;.png". As in Munki, an icon_name without an
    /// extension means the .png of that name. Null when it would leave the icons directory.
    /// </summary>
    public static string? Resolve(string name, string? iconName)
    {
        var fileName = !string.IsNullOrWhiteSpace(iconName)
            ? iconName.Trim()
            : (string.IsNullOrWhiteSpace(name) ? null : name.Trim() + ".png");

        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        if (!Path.HasExtension(fileName))
            fileName += ".png";

        // Icons live flat in the icons directory.
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
            return null;

        return fileName;
    }

    /// <summary>Lowercase hex SHA-256, as icon_hash holds it.</summary>
    public static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

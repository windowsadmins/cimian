using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Cimian.Core.Msi;

namespace Cimian.CLI.Cimiimport.Services;

/// <summary>
/// Extracts application icons from installers (EXE, MSI, MSIX, APPX, NUPKG, PKG) as PNG.
/// <para>
/// Installers are untrusted input. None is run or installed. Archive entries are read into
/// memory with a size limit, so an entry name never becomes a path on disk. The one thing
/// written out is an MSI's cabinet, into a private temporary folder, from which only files
/// named by a checked File key are expanded.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public class IconExtractor
{
    private const long DefaultMaxExecutableBytes = 256L * 1024 * 1024;
    private const long MaxNestedPackageBytes = 512L * 1024 * 1024;
    private const int MaxManifestBytes = 4 * 1024 * 1024;
    private const int MaxExecutablesTried = 5;

    private static readonly string[] SupportedExtensions =
        [".exe", ".msi", ".msix", ".appx", ".msixbundle", ".appxbundle", ".nupkg", ".pkg"];

    // The limits on what one MSI may make this write and run. Settable for tests.
    internal long MaxExecutableBytes { get; init; } = DefaultMaxExecutableBytes;
    internal long MaxCabinetBytesTotal { get; init; } = 2L * 1024 * 1024 * 1024;
    internal int MaxCabinets { get; init; } = 32;
    internal TimeSpan ExpandDeadline { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How many cabinets the last MSI had written out.</summary>
    internal int CabinetsWritten { get; private set; }

    /// <summary>Whether icons can be read from a file with this name.</summary>
    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The installer's icon as PNG bytes, or null when it has none. Throws when the file
    /// cannot be read as the kind of installer its extension says it is.
    /// </summary>
    public byte[]? ExtractPng(string installerPath) =>
        Path.GetExtension(installerPath).ToLowerInvariant() switch
        {
            ".exe" => FromExecutableFile(installerPath),
            ".msi" => FromMsi(installerPath),
            ".msix" or ".appx" => FromArchive(installerPath, FromMsix),
            ".msixbundle" or ".appxbundle" => FromArchive(installerPath, FromBundle),
            ".nupkg" or ".pkg" => FromArchive(installerPath, FromPackage),
            _ => null
        };

    /// <summary>
    /// Extracts an icon from an installer file and saves it as PNG.
    /// </summary>
    /// <param name="installerPath">Path to the installer</param>
    /// <param name="repoPath">Path to the Cimian repository</param>
    /// <param name="packageName">Package name for icon naming</param>
    /// <param name="customOutputPath">Optional output file or folder (overrides the repo icons folder)</param>
    /// <returns>Icon file name if successful, or null if extraction failed</returns>
    public string? ExtractIconToPng(string installerPath, string repoPath, string packageName, string? customOutputPath = null)
    {
        try
        {
            var png = ExtractPng(installerPath);
            if (png == null)
                return null;

            var outputPath = string.IsNullOrEmpty(customOutputPath)
                ? Path.Combine(repoPath, "icons", $"{packageName}.png")
                : Directory.Exists(customOutputPath)
                    ? Path.Combine(customOutputPath, $"{packageName}.png")
                    : customOutputPath;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            File.WriteAllBytes(outputPath, png);
            return Path.GetFileName(outputPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WARN] Icon extraction failed: {ex.Message}");
            return null;
        }
    }

    private static byte[]? FromExecutable(Stream stream)
    {
        try
        {
            var ico = PeIconReader.ReadIcon(stream);
            return ico == null ? null : IconImage.ToPng(ico);
        }
        catch (Exception ex) when (ex is BadImageFormatException or EndOfStreamException)
        {
            return null;
        }
    }

    private static byte[]? FromExecutableFile(string path)
    {
        using var stream = File.OpenRead(path);
        return FromExecutable(stream);
    }

    // MSI: the icon Add/Remove Programs shows, then any other entry of the Icon table, then
    // the icon of the largest program in the embedded cabinets.
    private byte[]? FromMsi(string path)
    {
        using var database = MsiDatabase.OpenReadOnly(path);
        var temp = Directory.CreateTempSubdirectory("cimian-icon-");
        try
        {
            return FromIconTable(database, temp.FullName) ?? FromCabinets(database, temp.FullName);
        }
        finally
        {
            try { temp.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static byte[]? FromIconTable(MsiDatabase database, string temp)
    {
        if (!database.TableExists("Icon"))
            return null;

        var preferred = database.TableExists("Property") ? database.GetProperty("ARPPRODUCTICON") : null;
        var names = new List<string>();
        using (var view = database.OpenView("SELECT `Name` FROM `Icon`"))
        {
            while (view.Fetch() is { } record)
            {
                using (record)
                    names.Add(record.GetString(1));
            }
        }

        var file = Path.Combine(temp, "icon.bin");
        foreach (var name in names.OrderByDescending(n => string.Equals(n, preferred, StringComparison.Ordinal)))
        {
            using var view = database.OpenView("SELECT `Data` FROM `Icon` WHERE `Name` = ?", name);
            using var record = view.Fetch();
            if (record == null || !record.SaveStream(1, file, IconImage.MaxInputBytes))
                continue;

            var data = File.ReadAllBytes(file);
            using var stream = new MemoryStream(data);
            var png = data.Length > 2 && data[0] == 'M' && data[1] == 'Z'
                ? FromExecutable(stream)
                : IconImage.ToPng(data);
            if (png != null)
                return png;
        }
        return null;
    }

    private byte[]? FromCabinets(MsiDatabase database, string temp)
    {
        if (!database.TableExists("File") || !database.TableExists("Media"))
            return null;

        var programs = new List<(string Key, int Size)>();
        using (var view = database.OpenView("SELECT `File`, `FileName`, `FileSize` FROM `File`"))
        {
            while (view.Fetch() is { } record)
            {
                using (record)
                {
                    var key = record.GetString(1);
                    var size = record.GetInteger(3);
                    // FileName is "short|long" when the two differ.
                    var name = record.GetString(2).Split('|')[^1];
                    // The declared size only orders the list; the limit is enforced on the cabinet.
                    if (Regex.IsMatch(key, @"^[A-Za-z_][A-Za-z0-9_.]*$") && size is > 0 && size <= MaxExecutableBytes
                        && IsApplication(name))
                    {
                        programs.Add((key, size));
                    }
                }
            }
        }
        if (programs.Count == 0)
            return null;

        // A cabinet listed more than once is read once.
        var cabinets = new HashSet<string>(StringComparer.Ordinal);
        using (var view = database.OpenView("SELECT `Cabinet` FROM `Media`"))
        {
            while (cabinets.Count < MaxCabinets && view.Fetch() is { } record)
            {
                using (record)
                {
                    // A leading # marks a cabinet stored in the MSI itself.
                    var cabinet = record.GetString(1);
                    if (cabinet.StartsWith('#'))
                        cabinets.Add(cabinet[1..]);
                }
            }
        }

        var cabinetFiles = new List<string>();
        var budget = MaxCabinetBytesTotal;
        CabinetsWritten = 0;
        foreach (var cabinet in cabinets)
        {
            using var view = database.OpenView("SELECT `Data` FROM `_Streams` WHERE `Name` = ?", cabinet);
            using var record = view.Fetch();
            var file = Path.Combine(temp, $"{cabinetFiles.Count}.cab");
            if (record == null || !record.SaveStream(1, file, budget))
                continue;

            budget -= new FileInfo(file).Length;
            cabinetFiles.Add(file);
            CabinetsWritten++;
        }

        var clock = Stopwatch.StartNew();
        foreach (var (key, _) in programs.OrderByDescending(p => p.Size).Take(MaxExecutablesTried))
        {
            foreach (var cabinet in cabinetFiles)
            {
                // What the cabinet itself says it will write, before anything is written.
                var size = CabinetReader.EntrySize(cabinet, key);
                if (size == null)
                    continue;
                if (size > MaxExecutableBytes || clock.Elapsed >= ExpandDeadline)
                    break;

                var output = Directory.CreateDirectory(Path.Combine(temp, Guid.NewGuid().ToString("N")));
                try
                {
                    var extracted = Path.Combine(output.FullName, key);
                    if (Expand(cabinet, key, output, ExpandDeadline - clock.Elapsed) && File.Exists(extracted)
                        && FromExecutableFile(extracted) is { } png)
                    {
                        return png;
                    }
                }
                finally
                {
                    output.Delete(recursive: true);
                }
                break;
            }
        }
        return null;
    }

    // expand.exe ships with Windows. -F: limits it to the one entry named, and -R keeps that
    // name even when the cabinet holds a single file.
    // False when it was stopped: past the deadline, or writing more than the size limit.
    private bool Expand(string cabinet, string entry, DirectoryInfo destination, TimeSpan timeLeft)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "expand.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-R");
        startInfo.ArgumentList.Add(cabinet);
        startInfo.ArgumentList.Add($"-F:{entry}");
        startInfo.ArgumentList.Add(destination.FullName);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start expand.exe");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        var clock = Stopwatch.StartNew();
        var completed = true;
        while (!process.WaitForExit(TimeSpan.FromMilliseconds(100)))
        {
            if (clock.Elapsed < timeLeft && Written(destination) <= MaxExecutableBytes)
                continue;

            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            completed = false;
        }
        Task.WaitAll(output, error);
        return completed && Written(destination) <= MaxExecutableBytes;
    }

    private static long Written(DirectoryInfo folder) =>
        folder.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    private static bool IsApplication(string fileName) =>
        fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && !fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
        && !fileName.StartsWith("vc_redist", StringComparison.OrdinalIgnoreCase)
        && !fileName.StartsWith("vcredist", StringComparison.OrdinalIgnoreCase);

    private static byte[]? FromArchive(string path, Func<ZipArchive, byte[]?> read)
    {
        using var archive = ZipFile.OpenRead(path);
        return read(archive);
    }

    // NUPKG and PKG: the icon the nuspec declares, then an icon file, then the icon of the
    // largest program in the payload.
    private byte[]? FromPackage(ZipArchive archive)
    {
        var nuspec = archive.Entries.FirstOrDefault(e =>
            !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (nuspec != null && ReadXml(nuspec) is { } document)
        {
            var declared = document.Descendants().FirstOrDefault(e => e.Name.LocalName == "icon")?.Value.Trim();
            if (!string.IsNullOrEmpty(declared) && FindEntry(archive, declared) is { } entry
                && ImageFrom(entry) is { } png)
            {
                return png;
            }
        }

        var iconFiles = archive.Entries
            .Where(e => e.Name.Equals("icon.png", StringComparison.OrdinalIgnoreCase)
                || e.Name.Equals("icon.ico", StringComparison.OrdinalIgnoreCase)
                || e.Name.EndsWith(".icon.png", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Count(c => c == '/'))
            .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in iconFiles)
        {
            if (ImageFrom(entry) is { } png)
                return png;
        }

        var programs = archive.Entries
            .Where(e => IsApplication(e.Name) && e.Length <= MaxExecutableBytes)
            .OrderByDescending(e => e.Length)
            .Take(MaxExecutablesTried);
        foreach (var entry in programs)
        {
            if (ReadEntry(entry, MaxExecutableBytes) is not { } data)
                continue;
            using var stream = new MemoryStream(data);
            if (FromExecutable(stream) is { } png)
                return png;
        }
        return null;
    }

    // MSIX and APPX: the logos the manifest names, each of which may come in several
    // qualified variants (Logo.scale-200.png, Logo.targetsize-256_altform-unplated.png).
    private static byte[]? FromMsix(ZipArchive archive)
    {
        var manifest = FindEntry(archive, "AppxManifest.xml");
        if (manifest == null || ReadXml(manifest) is not { } document)
            return null;

        var attributes = document.Descendants().Attributes().ToList();
        string? Attribute(string name) => attributes.FirstOrDefault(a => a.Name.LocalName == name)?.Value;

        var logos = new[]
        {
            Attribute("Square310x310Logo"),
            Attribute("Square150x150Logo"),
            Attribute("Square44x44Logo"),
            document.Descendants().FirstOrDefault(e => e.Name.LocalName == "Logo")?.Value
        };

        var candidates = new List<(int Side, ZipArchiveEntry Entry)>();
        foreach (var logo in logos)
        {
            if (string.IsNullOrWhiteSpace(logo))
                continue;
            candidates.AddRange(Variants(archive, logo.Trim()));
        }

        // The largest image wins; equal sizes keep the manifest order above.
        foreach (var (_, entry) in candidates.OrderByDescending(c => c.Side))
        {
            if (ImageFrom(entry) is { } png)
                return png;
        }
        return null;
    }

    private static IEnumerable<(int Side, ZipArchiveEntry Entry)> Variants(ZipArchive archive, string logo)
    {
        var path = logo.Replace('\\', '/').TrimStart('/');
        var extension = Path.GetExtension(path);
        var stem = path[..^extension.Length];

        foreach (var entry in archive.Entries)
        {
            var name = Uri.UnescapeDataString(entry.FullName);
            if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                || !name.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var qualifiers = name[stem.Length..^extension.Length];
            if (qualifiers.Length > 0 && qualifiers[0] != '.')
                continue;
            if (qualifiers.Contains("contrast-", StringComparison.OrdinalIgnoreCase))
                continue;

            // Base size from the logo's name, such as Square150x150Logo.
            var size = Regex.Match(Path.GetFileName(stem), @"(\d{2,3})x\d{2,3}");
            var side = size.Success ? int.Parse(size.Groups[1].Value) : 50;
            var target = Regex.Match(qualifiers, @"targetsize-(\d{1,4})", RegexOptions.IgnoreCase);
            var scale = Regex.Match(qualifiers, @"scale-(\d{1,4})", RegexOptions.IgnoreCase);
            if (target.Success)
                side = int.Parse(target.Groups[1].Value);
            else if (scale.Success)
                side = side * int.Parse(scale.Groups[1].Value) / 100;

            yield return (side, entry);
        }
    }

    // A bundle holds packages: the applications and their resource packs.
    private static byte[]? FromBundle(ZipArchive archive)
    {
        var packages = archive.Entries
            .Where(e => (e.Name.EndsWith(".msix", StringComparison.OrdinalIgnoreCase)
                    || e.Name.EndsWith(".appx", StringComparison.OrdinalIgnoreCase))
                && e.Length <= MaxNestedPackageBytes)
            .OrderByDescending(e => e.Length)
            .Take(MaxExecutablesTried);

        foreach (var entry in packages)
        {
            if (ReadEntry(entry, MaxNestedPackageBytes) is not { } data)
                continue;
            using var stream = new MemoryStream(data);
            using var package = new ZipArchive(stream, ZipArchiveMode.Read);
            if (FromMsix(package) is { } png)
                return png;
        }
        return null;
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string path)
    {
        var wanted = path.Replace('\\', '/').TrimStart('/');
        return archive.Entries.FirstOrDefault(e =>
            string.Equals(Uri.UnescapeDataString(e.FullName), wanted, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[]? ImageFrom(ZipArchiveEntry entry) =>
        ReadEntry(entry, IconImage.MaxInputBytes) is { } data ? IconImage.ToPng(data) : null;

    // The size an archive declares for an entry is not trusted: the copy stops at the limit.
    private static byte[]? ReadEntry(ZipArchiveEntry entry, long limit)
    {
        using var source = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = source.Read(chunk)) > 0)
        {
            if (buffer.Length + read > limit)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // XmlReader prohibits DTDs by default, so entities cannot expand.
    private static XDocument? ReadXml(ZipArchiveEntry entry)
    {
        if (ReadEntry(entry, MaxManifestBytes) is not { } data)
            return null;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(data));
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }
}

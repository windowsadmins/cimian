using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using Cimian.CLI.Cimiimport.Services;
using Cimian.CLI.Iconimporter;
using Cimian.CLI.Iconimporter.Services;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.CLI.Makecatalogs.Models;
using Cimian.CLI.managedsoftwareupdate.Models;
using WixToolset.Dtf.WindowsInstaller;
using Xunit;
using static Cimian.Tests.Iconimporter.IconFixtures;

namespace Cimian.Tests.Iconimporter;

public sealed class IconImporterTests : IDisposable
{
    private readonly string _repo = System.IO.Directory.CreateTempSubdirectory("cimian-icon-test-").FullName;
    private readonly IconExtractor _extractor = new();

    public IconImporterTests()
    {
        System.IO.Directory.CreateDirectory(Path.Combine(_repo, "pkgsinfo"));
        System.IO.Directory.CreateDirectory(Path.Combine(_repo, "pkgs"));
    }

    public void Dispose() => System.IO.Directory.Delete(_repo, recursive: true);

    private string Pkg(string name) => Path.Combine(_repo, "pkgs", name);

    private void PkgsInfo(string file, string name, string version, string location, string? iconName = null) =>
        File.WriteAllText(Path.Combine(_repo, "pkgsinfo", file),
            $"name: {name}\nversion: {version}\ncatalogs:\n- Testing\n" +
            (iconName == null ? "" : $"icon_name: {iconName}\n") +
            $"installer:\n  location: {location}\n");

    private IconImportResult Run(bool force = false, params string[] items) =>
        new RepoIconImporter(_ => { }).Run(_repo, items, force);

    private static Color Pixel(byte[] png)
    {
        using var bitmap = new Bitmap(new MemoryStream(png));
        return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }

    private static void AssertColor(Color expected, byte[]? png)
    {
        Assert.NotNull(png);
        Assert.Equal(expected.ToArgb(), Pixel(png!).ToArgb());
    }

    [Fact]
    public void Exe_IconResourceIsRead()
    {
        File.WriteAllBytes(Pkg("a.exe"), Exe(48, Color.Red));

        AssertColor(Color.Red, _extractor.ExtractPng(Pkg("a.exe")));
    }

    [Fact]
    public void Exe_WithoutResources_HasNoIcon()
    {
        var bytes = Exe(48, Color.Red);
        bytes.AsSpan(0x58 + 128, 8).Clear();
        File.WriteAllBytes(Pkg("a.exe"), bytes);

        Assert.Null(_extractor.ExtractPng(Pkg("a.exe")));
    }

    [Fact]
    public void Msi_PrefersTheAddRemoveProgramsIcon()
    {
        var first = Path.Combine(_repo, "first.ico");
        var chosen = Path.Combine(_repo, "chosen.ico");
        File.WriteAllBytes(first, Ico(32, Color.Red));
        File.WriteAllBytes(chosen, Ico(32, Color.Lime));
        using (var database = new Database(Pkg("a.msi"), DatabaseOpenMode.CreateDirect))
        {
            database.Execute("CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) NOT NULL PRIMARY KEY `Property`)");
            database.Execute("INSERT INTO `Property` (`Property`, `Value`) VALUES ('ARPPRODUCTICON', 'chosen.ico')");
            database.Execute("CREATE TABLE `Icon` (`Name` CHAR(72) NOT NULL, `Data` OBJECT NOT NULL PRIMARY KEY `Name`)");
            foreach (var (name, path) in new[] { ("a.ico", first), ("chosen.ico", chosen) })
            {
                using var view = database.OpenView("INSERT INTO `Icon` (`Name`, `Data`) VALUES (?, ?)");
                using var record = new WixToolset.Dtf.WindowsInstaller.Record(2);
                record.SetString(1, name);
                record.SetStream(2, path);
                view.Execute(record);
            }
        }

        AssertColor(Color.Lime, _extractor.ExtractPng(Pkg("a.msi")));
    }

    [Fact]
    public void Msi_WithoutIconTable_UsesTheProgramInItsCabinet()
    {
        CabinetMsi(MakeCabinet());

        AssertColor(Color.Blue, _extractor.ExtractPng(Pkg("a.msi")));
    }

    [Fact]
    public void Msi_LimitAppliesToWhatTheCabinetWrites_NotToTheDeclaredSize()
    {
        var cabinet = MakeCabinet();
        var real = new FileInfo(Path.Combine(_repo, "fil_app")).Length;
        CabinetMsi(cabinet, declaredSize: 1);

        Assert.Null(new IconExtractor { MaxExecutableBytes = real - 1 }.ExtractPng(Pkg("a.msi")));
        AssertColor(Color.Blue, new IconExtractor { MaxExecutableBytes = real }.ExtractPng(Pkg("a.msi")));
    }

    [Fact]
    public void Msi_CabinetHeaderDeclaringTooMuchIsNotExpanded()
    {
        var cabinet = MakeCabinet();
        var bytes = File.ReadAllBytes(cabinet);
        var firstFile = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(firstFile), 0x70000000);
        File.WriteAllBytes(cabinet, bytes);
        CabinetMsi(cabinet, declaredSize: 1);

        Assert.Equal(0x70000000, CabinetReader.EntrySize(cabinet, "fil_app"));
        Assert.Null(_extractor.ExtractPng(Pkg("a.msi")));
    }

    [Fact]
    public void Msi_CabinetListedManyTimesIsReadOnce()
    {
        CabinetMsi(MakeCabinet(), mediaRows: Enumerable.Repeat("product.cab", 100).ToArray());

        AssertColor(Color.Blue, _extractor.ExtractPng(Pkg("a.msi")));
        Assert.Equal(1, _extractor.CabinetsWritten);
    }

    [Fact]
    public void Msi_CabinetsShareOneByteBudgetAndACountLimit()
    {
        var cabinet = MakeCabinet();
        var length = new FileInfo(cabinet).Length;
        var names = Enumerable.Range(1, 10).Select(i => $"c{i}.cab").ToArray();
        CabinetMsi(cabinet, mediaRows: names, streams: names);

        var budgeted = new IconExtractor { MaxCabinetBytesTotal = length * 2 };
        budgeted.ExtractPng(Pkg("a.msi"));
        Assert.Equal(2, budgeted.CabinetsWritten);

        var counted = new IconExtractor { MaxCabinets = 3 };
        counted.ExtractPng(Pkg("a.msi"));
        Assert.Equal(3, counted.CabinetsWritten);
    }

    // A cabinet holding one program, fil_app.
    private string MakeCabinet()
    {
        var program = Path.Combine(_repo, "fil_app");
        File.WriteAllBytes(program, Exe(48, Color.Blue));
        var cabinet = Path.Combine(_repo, "product.cab");
        var makecab = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            WorkingDirectory = _repo
        };
        makecab.ArgumentList.Add(program);
        makecab.ArgumentList.Add(cabinet);
        using var process = Process.Start(makecab)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return cabinet;
    }

    private void CabinetMsi(string cabinet, long? declaredSize = null, string[]? mediaRows = null, string[]? streams = null)
    {
        using var database = new Database(Pkg("a.msi"), DatabaseOpenMode.CreateDirect);
        database.Execute("CREATE TABLE `File` (`File` CHAR(72) NOT NULL, `FileName` CHAR(255) NOT NULL, `FileSize` LONG NOT NULL PRIMARY KEY `File`)");
        var size = declaredSize ?? new FileInfo(Path.Combine(_repo, "fil_app")).Length;
        database.Execute($"INSERT INTO `File` (`File`, `FileName`, `FileSize`) VALUES ('fil_app', 'APP~1.EXE|App.exe', {size})");
        database.Execute("CREATE TABLE `Media` (`DiskId` SHORT NOT NULL, `Cabinet` CHAR(255) PRIMARY KEY `DiskId`)");
        var disk = 1;
        foreach (var name in mediaRows ?? ["product.cab"])
            database.Execute($"INSERT INTO `Media` (`DiskId`, `Cabinet`) VALUES ({disk++}, '#{name}')");
        foreach (var name in streams ?? ["product.cab"])
        {
            using var view = database.OpenView("INSERT INTO `_Streams` (`Name`, `Data`) VALUES (?, ?)");
            using var record = new WixToolset.Dtf.WindowsInstaller.Record(2);
            record.SetString(1, name);
            record.SetStream(2, cabinet);
            view.Execute(record);
        }
    }

    [Fact]
    public void Nupkg_UsesTheIconTheNuspecDeclares()
    {
        Zip(Pkg("a.nupkg"),
            ("a.nuspec", Text("<package><metadata><icon>art\\logo.png</icon></metadata></package>")),
            ("icon.png", Png(64, Color.Red)),
            ("art/logo.png", Png(64, Color.Lime)));

        AssertColor(Color.Lime, _extractor.ExtractPng(Pkg("a.nupkg")));
    }

    [Fact]
    public void Pkg_FallsBackToTheProgramInThePayload()
    {
        Zip(Pkg("a.pkg"), ("build-info.yaml", Text("name: a")), ("payload/App.exe", Exe(48, Color.Blue)));

        AssertColor(Color.Blue, _extractor.ExtractPng(Pkg("a.pkg")));
    }

    [Fact]
    public void Msix_TakesTheLargestLogoVariant()
    {
        Zip(Pkg("a.msix"),
            ("AppxManifest.xml", Text("<Package><Applications><Application><VisualElements Square44x44Logo=\"Assets\\Small.png\" /></Application></Applications></Package>")),
            ("Assets/Small.png", Png(44, Color.Red)),
            ("Assets/Small.targetsize-256.png", Png(256, Color.Lime)),
            ("Assets/Small.targetsize-256_contrast-black.png", Png(256, Color.Black)));

        AssertColor(Color.Lime, _extractor.ExtractPng(Pkg("a.msix")));
    }

    [Fact]
    public void LargeImageIsScaledDown_AndOversizedImageIsRefused()
    {
        Zip(Pkg("big.nupkg"), ("icon.png", Png(512, Color.Red)));
        var huge = Png(16, Color.Red);
        huge[18] = 0x7F; // declared width in the IHDR chunk
        Zip(Pkg("huge.nupkg"), ("icon.png", huge));

        using var scaled = new Bitmap(new MemoryStream(_extractor.ExtractPng(Pkg("big.nupkg"))!));
        Assert.Equal(256, scaled.Width);
        Assert.Null(_extractor.ExtractPng(Pkg("huge.nupkg")));
    }

    [Fact]
    public void WritesNameAndIconName_ForTheNewestVersion()
    {
        Zip(Pkg("old.nupkg"), ("icon.png", Png(64, Color.Red)));
        Zip(Pkg("new.nupkg"), ("icon.png", Png(64, Color.Lime)));
        PkgsInfo("a-1.yaml", "A", "1.9", "old.nupkg");
        PkgsInfo("a-2.yaml", "A", "1.10", "new.nupkg");
        PkgsInfo("b.yaml", "B", "1.0", "old.nupkg", iconName: "Shared");

        var result = Run();

        Assert.Equal(["A", "B"], result.Written);
        AssertColor(Color.Lime, File.ReadAllBytes(Path.Combine(_repo, "icons", "A.png")));
        AssertColor(Color.Red, File.ReadAllBytes(Path.Combine(_repo, "icons", "Shared.png")));
    }

    [Fact]
    public void ExistingIconIsKeptUnlessForced_AndItemLimitsTheRun()
    {
        Zip(Pkg("a.nupkg"), ("icon.png", Png(64, Color.Lime)));
        PkgsInfo("a.yaml", "A", "1.0", "a.nupkg");
        PkgsInfo("b.yaml", "B", "1.0", "a.nupkg");
        var icons = System.IO.Directory.CreateDirectory(Path.Combine(_repo, "icons")).FullName;
        File.WriteAllBytes(Path.Combine(icons, "A.png"), Png(64, Color.Red));

        Assert.Equal(["A"], Run(items: "a").Existing);
        AssertColor(Color.Red, File.ReadAllBytes(Path.Combine(icons, "A.png")));

        Assert.Equal(["A"], Run(force: true, items: "a").Written);
        AssertColor(Color.Lime, File.ReadAllBytes(Path.Combine(icons, "A.png")));
        Assert.False(File.Exists(Path.Combine(icons, "B.png")));
    }

    [Fact]
    public void PathsOutsideTheRepoFoldersAreRefused()
    {
        Zip(Path.Combine(_repo, "outside.nupkg"), ("icon.png", Png(64, Color.Red)));
        PkgsInfo("a.yaml", "A", "1.0", "../outside.nupkg");
        PkgsInfo("b.yaml", "B", "1.0", "a.nupkg", iconName: "../escaped.png");

        var result = Run();

        Assert.Empty(result.Written);
        Assert.Equal(["B"], result.Failed);
        Assert.False(File.Exists(Path.Combine(_repo, "escaped.png")));
    }

    [Fact]
    public void DamagedInstallerFailsThatItemOnly()
    {
        File.WriteAllText(Pkg("bad.msi"), "not an msi");
        Zip(Pkg("good.nupkg"), ("icon.png", Png(64, Color.Red)));
        PkgsInfo("a.yaml", "A", "1.0", "bad.msi");
        PkgsInfo("b.yaml", "B", "1.0", "good.nupkg");

        var result = Run();

        Assert.Equal(["A"], result.Failed);
        Assert.Equal(["B"], result.Written);
    }

    [Theory]
    [InlineData("A", null, "A.png")]
    [InlineData("A", "Suite", "Suite.png")]
    [InlineData("A", "Suite.png", "Suite.png")]
    public void ToolAndClientAgreeOnTheFileName(string name, string? iconName, string expected)
    {
        Assert.Equal(expected, RepoIconImporter.IconFileName(new PkgsInfo { Name = name, IconName = iconName }));
        Assert.Equal(expected, IconSyncService.ResolveIconFileName(name, new CatalogItem { IconName = iconName }));
    }

    [Fact]
    public void CommandLineTakesMunkisOptions()
    {
        var parsed = Program.CreateRootCommand().Parse(["repo", "--item", "A", "-i", "B", "--force"]);

        Assert.Empty(parsed.Errors);
    }
}

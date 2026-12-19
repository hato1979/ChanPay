using System.Text.Json;
using System.Text.RegularExpressions;
using ChanPay.StaticHost;

namespace ChanPay.StaticHost.Tests;

[TestClass]
public sealed class StaticAssetPolicyTests
{
    [TestMethod]
    public void SelectCompressedFile_RespectsQualityAndExplicitlyDisabledEncoding()
    {
        using var assets = new CompressedAssets();

        var selected = StaticAssetPolicy.SelectCompressedFile(
            assets.FilePath,
            "br;q=0, gzip;q=0.8",
            out var encoding);

        Assert.AreEqual(assets.FilePath + ".gz", selected);
        Assert.AreEqual("gzip", encoding);
    }

    [TestMethod]
    public void SelectCompressedFile_PrefersHighestQualityRegardlessOfHeaderOrder()
    {
        using var assets = new CompressedAssets();

        var selected = StaticAssetPolicy.SelectCompressedFile(
            assets.FilePath,
            "gzip;q=0.4, br;q=0.9",
            out var encoding);

        Assert.AreEqual(assets.FilePath + ".br", selected);
        Assert.AreEqual("br", encoding);
    }

    [TestMethod]
    public void CacheControl_UsesResolvedIndexForSpaFallbackAndImmutableFrameworkAssets()
    {
        var index = Path.Combine("wwwroot", "index.html");
        var frameworkAsset = Path.Combine("wwwroot", "_framework", "app.wasm");

        Assert.AreEqual(
            "no-cache, no-store, must-revalidate",
            StaticAssetPolicy.CacheControl(index, index));
        Assert.AreEqual(
            "public, max-age=31536000, immutable",
            StaticAssetPolicy.CacheControl(frameworkAsset, frameworkAsset + ".br"));
    }

    [TestMethod]
    public void CacheControl_RevalidatesUnfingerprintedFrameworkBootScripts()
    {
        foreach (var name in new[] { "blazor.webassembly.js", "dotnet.js" })
        {
            var file = Path.Combine("wwwroot", "_framework", name);
            Assert.AreEqual("no-cache", StaticAssetPolicy.CacheControl(file, file + ".br"));
        }
    }

    [TestMethod]
    public void PublishedWebAssets_ResolveRuntimeImportAndStylesheets()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "ChanPay.StaticHost", "obj", "web-publish", "wwwroot"));
        var html = File.ReadAllText(Path.Combine(root, "index.html"));
        var match = Regex.Match(html, "<script type=\"importmap\">(?<json>.*?)</script>", RegexOptions.Singleline);
        Assert.IsTrue(match.Success, "Published HTML must contain the generated import map.");

        using var importMap = JsonDocument.Parse(match.Groups["json"].Value);
        var imports = importMap.RootElement.GetProperty("imports");
        Assert.IsTrue(imports.TryGetProperty("./_framework/dotnet.js", out _));
        foreach (var import in imports.EnumerateObject())
        {
            var asset = import.Value.GetString() ?? throw new InvalidOperationException("Import path is missing.");
            Assert.IsTrue(File.Exists(Path.Combine(root, asset.Replace('/', Path.DirectorySeparatorChar))), asset);
        }

        foreach (Match stylesheet in Regex.Matches(html, "href=\"(?<path>[^\"]+\\.css)\""))
        {
            var asset = stylesheet.Groups["path"].Value;
            Assert.IsTrue(File.Exists(Path.Combine(root, asset.Replace('/', Path.DirectorySeparatorChar))), asset);
        }
    }

    private sealed class CompressedAssets : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"chanpay-{Guid.NewGuid():N}");

        public CompressedAssets()
        {
            Directory.CreateDirectory(_directory);
            FilePath = Path.Combine(_directory, "app.js");
            File.WriteAllText(FilePath + ".br", "brotli");
            File.WriteAllText(FilePath + ".gz", "gzip");
        }

        public string FilePath { get; }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}

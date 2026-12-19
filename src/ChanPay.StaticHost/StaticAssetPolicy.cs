using System.Globalization;

namespace ChanPay.StaticHost;

internal static class StaticAssetPolicy
{
    internal static string SelectCompressedFile(string path, string acceptEncoding, out string? encoding)
    {
        var qualities = ParseAcceptEncoding(acceptEncoding);
        var brotliQuality = QualityFor(qualities, "br");
        var gzipQuality = QualityFor(qualities, "gzip");
        var hasBrotli = brotliQuality > 0 && File.Exists(path + ".br");
        var hasGzip = gzipQuality > 0 && File.Exists(path + ".gz");

        if (hasBrotli && (!hasGzip || brotliQuality >= gzipQuality))
        {
            encoding = "br";
            return path + ".br";
        }

        if (hasGzip)
        {
            encoding = "gzip";
            return path + ".gz";
        }

        encoding = null;
        return path;
    }

    internal static string CacheControl(string resolvedFilePath, string selectedFile)
    {
        var fileName = Path.GetFileName(resolvedFilePath);
        if (fileName.Equals("index.html", StringComparison.OrdinalIgnoreCase))
            return "no-cache, no-store, must-revalidate";

        if (resolvedFilePath.Contains($"{Path.DirectorySeparatorChar}_framework{Path.DirectorySeparatorChar}", PathComparison) &&
            (fileName.Equals("blazor.webassembly.js", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("dotnet.js", StringComparison.OrdinalIgnoreCase)))
            return "no-cache";

        return selectedFile.Contains($"{Path.DirectorySeparatorChar}_framework{Path.DirectorySeparatorChar}", PathComparison)
            ? "public, max-age=31536000, immutable"
            : "public, max-age=3600";
    }

    private static Dictionary<string, double> ParseAcceptEncoding(string acceptEncoding)
    {
        var qualities = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in acceptEncoding.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parameters = item.Split(';', StringSplitOptions.TrimEntries);
            var name = parameters[0];
            if (name.Length == 0)
                continue;

            var quality = 1d;
            foreach (var parameter in parameters.Skip(1))
            {
                var pair = parameter.Split('=', 2, StringSplitOptions.TrimEntries);
                if (pair.Length != 2 || !pair[0].Equals("q", StringComparison.OrdinalIgnoreCase))
                    continue;

                quality = double.TryParse(pair[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) &&
                    parsed is >= 0 and <= 1
                    ? parsed
                    : 0;
                break;
            }

            qualities[name] = quality;
        }

        return qualities;
    }

    private static double QualityFor(IReadOnlyDictionary<string, double> qualities, string encoding)
    {
        if (qualities.TryGetValue(encoding, out var quality))
            return quality;
        return qualities.TryGetValue("*", out quality) ? quality : 0;
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}

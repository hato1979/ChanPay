using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace ChanPay.StaticHost;

public sealed class StaticAssetFunction
{
    private static readonly HashSet<string> SpaRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/", "/bank", "/kiosk", "/kiosk/view", "/store", "/not-found"
    };
    private static readonly HashSet<string> LoginAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "bank", "kiosk", "store"
    };

    [Function("StaticAsset")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "head", Route = "{*path}")] HttpRequest request,
        string? path,
        CancellationToken cancellationToken)
    {
        var requestedPath = request.Path.Value ?? "/";
        if (HasUnsafePath(requestedPath))
            return new BadRequestResult();

        var relativePath = requestedPath.TrimStart('/');
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        if (relativePath.Length == 0)
        {
            relativePath = "index.html";
        }
        else if (IsSpaRoute(requestedPath))
        {
            relativePath = "index.html";
        }

        var filePath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!filePath.StartsWith(rootPrefix, PathComparison) || !File.Exists(filePath))
            return new NotFoundResult();

        var contentType = ContentType(filePath);
        var selectedFile = StaticAssetPolicy.SelectCompressedFile(filePath, request.Headers.AcceptEncoding.ToString(), out var encoding);
        var fileInfo = new FileInfo(selectedFile);
        request.HttpContext.Response.Headers.CacheControl = StaticAssetPolicy.CacheControl(filePath, selectedFile);
        request.HttpContext.Response.Headers.Vary = "Accept-Encoding";
        request.HttpContext.Response.ContentType = contentType;
        request.HttpContext.Response.ContentLength = fileInfo.Length;
        if (encoding is not null)
            request.HttpContext.Response.Headers.ContentEncoding = encoding;
        if (HttpMethods.IsHead(request.Method))
            return new EmptyResult();

        var bytes = await File.ReadAllBytesAsync(selectedFile, cancellationToken);
        return new FileContentResult(bytes, contentType);
    }

    private static bool IsSpaRoute(string path)
    {
        if (SpaRoutes.Contains(path))
            return true;
        const string loginPrefix = "/login/";
        return path.StartsWith(loginPrefix, StringComparison.OrdinalIgnoreCase) &&
            LoginAreas.Contains(path[loginPrefix.Length..]) &&
            !path[loginPrefix.Length..].Contains('/', StringComparison.Ordinal);
    }

    private static bool HasUnsafePath(string path) =>
        path.Contains('\\', StringComparison.Ordinal) || path.Contains(':', StringComparison.Ordinal) ||
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or "..");

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".css" => "text/css; charset=utf-8",
        ".html" => "text/html; charset=utf-8",
        ".ico" => "image/x-icon",
        ".js" => "text/javascript; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".png" => "image/png",
        ".svg" => "image/svg+xml",
        ".txt" => "text/plain; charset=utf-8",
        ".wasm" => "application/wasm",
        ".webmanifest" => "application/manifest+json",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream"
    };

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}

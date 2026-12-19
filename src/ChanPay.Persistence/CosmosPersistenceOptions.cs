using Microsoft.Extensions.Configuration;

namespace ChanPay.Persistence;

public sealed record CosmosPersistenceOptions(string Endpoint, string Database, string Container)
{
    public static CosmosPersistenceOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var endpoint = configuration["Cosmos:Endpoint"];
        var database = configuration["Cosmos:Database"];
        var container = configuration["Cosmos:Container"];
        if (string.IsNullOrWhiteSpace(endpoint) || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Cosmos:Endpoint must be an HTTPS URI.");
        if (string.IsNullOrWhiteSpace(database) || string.IsNullOrWhiteSpace(container))
            throw new InvalidOperationException("Cosmos:Database and Cosmos:Container must be configured.");
        return new CosmosPersistenceOptions(uri.AbsoluteUri.TrimEnd('/'), database, container);
    }
}

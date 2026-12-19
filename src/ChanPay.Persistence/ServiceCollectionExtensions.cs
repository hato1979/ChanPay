using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ChanPay.Persistence;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddChanPayCosmosPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = CosmosPersistenceOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.AddSingleton(sp => new CosmosClient(options.Endpoint, new DefaultAzureCredential(), new CosmosClientOptions
        {
            Serializer = new CosmosSystemTextJsonSerializer()
        }));
        services.AddSingleton(sp => sp.GetRequiredService<CosmosClient>().GetContainer(options.Database, options.Container));
        services.AddSingleton<CosmosPersistenceStore>();
        services.AddSingleton<ChanPay.Application.IEventCreationStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        services.AddSingleton<ChanPay.Application.IEventQueryStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        services.AddSingleton<ChanPay.Application.ISessionStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        services.AddSingleton<ChanPay.Application.IAccountOpeningStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        services.AddSingleton<ChanPay.Application.IBankRoleStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        services.AddSingleton<ChanPay.Application.ITransactionApplicationStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        services.AddSingleton<ChanPay.Application.IAccountQueryStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        services.AddSingleton<ChanPay.Application.IHistoryQueryStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        services.AddSingleton<ChanPay.Application.IOperationQueryStore>(sp => sp.GetRequiredService<CosmosPersistenceStore>());
        return services;
    }
}

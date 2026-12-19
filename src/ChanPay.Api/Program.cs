using ChanPay.Application;
using ChanPay.Cards;
using ChanPay.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWebApplication()
    .ConfigureServices((context, services) =>
    {
        services.AddChanPayCosmosPersistence(context.Configuration);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<SessionService>();
        services.AddSingleton<EventCreationService>();
        services.AddSingleton<EventQueryService>();
        services.AddSingleton<AccountOpeningService>();
        services.AddSingleton<AccountQueryService>();
        services.AddSingleton<BankRoleService>();
        services.AddSingleton<TransactionApplicationService>();
        services.AddSingleton<HistoryQueryService>();
        services.AddSingleton<OperationQueryService>();
        services.AddSingleton<PersonalAccountCardPdfGenerator>();
    })
    .Build();

host.Run();

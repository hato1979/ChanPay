using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using ChanPay.Web;
using ChanPay.Web.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

var apiBaseUrl = builder.Configuration["ApiBaseUrl"] ?? "/api/v1/";
var apiUri = new Uri(new Uri(builder.HostEnvironment.BaseAddress), apiBaseUrl);
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = apiUri });
builder.Services.AddScoped<SessionState>();
builder.Services.AddScoped<ApiClient>();
builder.Services.AddScoped<BrowserInterop>();

await builder.Build().RunAsync();

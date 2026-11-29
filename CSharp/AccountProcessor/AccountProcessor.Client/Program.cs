using AccountProcessor.Client.ClientServices;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using MudBlazor.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

//WASM is served by the backend, so use the host base address (rather than a fixed configured port)
builder.Services.ConfigureClientServices(builder.Configuration, backendUrlOverride: builder.HostEnvironment.BaseAddress);

builder.Services.AddMudServices();

//builder.RootComponents.Add<Routes>("#app");
//builder.RootComponents.Add<HeadOutlet>("head::after");

await builder.Build().RunAsync();

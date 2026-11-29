using AccountProcessor.Client.ClientServices;
using AccountProcessor.Components;
using AccountProcessor.Core.Services;
using AccountProcessor.Slack;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

// Add MudBlazor services
builder.Services.AddMudServices();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddInteractiveWebAssemblyComponents();

builder.Services.AddScoped<IMatchModelService, MatchModelService>();
builder.Services.AddScoped<IExcelFileHandler, ExcelFileHandler>();
builder.Services.AddScoped<ITransactionCategoriser, TransactionCategoriser>();
builder.Services.AddSingleton<IModelStore>(_ => new FileModelStore());

// Background service: categorises Google Wallet payments posted to Slack (only runs if Slack tokens are configured)
builder.AddSlackWallet();

// Optional config to set initial render mode (e.g. tests force "false" to run through WASM)
if (builder.Configuration.GetValue<bool?>("UseServerMode") is { } useServerMode)
{
    AccountProcessor.Client.RenderModeUtility.SetUseServerMode(useServerMode);
}

builder.Services.ConfigureClientServices(builder.Configuration);

builder.Services.AddControllers();

// Add a CORS policy for the client
// Add .AllowCredentials() for apps that use an Identity Provider for authn/z
builder.Services.AddCors(
    options => options.AddPolicy(
        "wasm",
        policy => policy.WithOrigins([builder.Configuration["BackendUrl"]!, builder.Configuration["FrontendUrl"]!])
            .AllowAnyMethod()
            .AllowAnyHeader()));

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.MapControllers();

// Activate the CORS policy
app.UseCors("wasm");

app.UseHttpsRedirection();

app.UseAntiforgery();

app.UseStaticFiles();

app.UseAntiforgery();

app.MapStaticAssets();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddInteractiveWebAssemblyRenderMode()
    .AddAdditionalAssemblies(typeof(AccountProcessor.Client._Imports).Assembly);

app.Run();

/// <summary> Exposed so tests can host the app via WebApplicationFactory </summary>
public partial class Program;

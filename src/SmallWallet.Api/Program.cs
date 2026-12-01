using SmallWallet.Api.Data;
using SmallWallet.Api.Endpoints;
using SmallWallet.Api.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddSingleton<WalletDb>();
builder.Services.AddSingleton<WalletService>();

var app = builder.Build();

await app.Services.GetRequiredService<WalletDb>().InitializeAsync();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
    .WithName("HealthCheck");

app.MapWalletEndpoints();

app.Run();

public partial class Program;

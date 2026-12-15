using CourtModerator.Api.Data;
using CourtModerator.Api.Floor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration["ConnectionStrings:DefaultConnection"]
    ?? "Server=(localdb)\\mssqllocaldb;Database=CourtModerator;Trusted_Connection=true;";

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString));

builder.Services.AddScoped<IAuditLog, HashChainAuditLog>();

var app = builder.Build();

app.MapGet("/health", () => "ok");

app.Run();

public partial class Program { }

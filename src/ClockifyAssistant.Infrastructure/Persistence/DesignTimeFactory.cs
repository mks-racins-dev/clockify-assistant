using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace ClockifyAssistant.Infrastructure.Persistence;

/// <summary>Used only by `dotnet ef` to build migrations without secrets.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=clockify_assistant;Username=postgres;Password=postgres").Options);
}

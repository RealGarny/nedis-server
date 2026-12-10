using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Time.Testing;
using Nedis.Server.Modules.Identity.Infrastructure.Data;
using Testcontainers.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Nedis.Server.Modules.Identity.IntegrationTests;

public sealed class IdentityApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17")
        .WithDatabase("identity_test")
        .WithUsername("user")
        .WithPassword("password")
        .Build();

    private WebApplication? _app;
    public HttpClient? _client;
    private bool _started = false;

    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);


    public HttpClient Client => _client
        ?? throw new InvalidOperationException("The integration test fixture has not been initialized.");

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "identity-tests",
                ["Jwt:Audience"] = "identity-tests",
                ["Jwt:SigningKey"] = "integration-test-signing-key-32-bytes-min!!",
                ["RefreshTokens:SigningKey"] = "integration-test-refresh-key-at-least-32-bytes",
                ["RefreshTokens:LifetimeDays"] = "30",
                ["RefreshTokens:GraceWindowSeconds"] = "10",
            })
            .Build();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer(); // подменяет транспорт на in-memory, конвейер настоящий

        // The module uses TryAddSingleton(TimeProvider.System), so this wins.
        builder.Services.AddSingleton<TimeProvider>(Time);
        builder.Services.AddIdentityModule(config, _postgres.GetConnectionString());

        _app = builder.Build();
        _app.MapIdentityModule();

        await _app.StartAsync();
        _started = true;

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await db.Database.MigrateAsync();
        }

        _client = _app.GetTestClient();
    }

    public async Task<SessionSnapshot[]> ReadSessionsAsync(Guid userId, CancellationToken ct = default)
    {
        if (_app is null)
            throw new InvalidOperationException("The integration test fixture has not been initialized.");

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();

        return await db.Sessions
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderBy(s => s.CreatedAt)
            .Select(s => new SessionSnapshot(
                s.Id,
                s.UserId,
                s.Generation,
                s.CurrentHash,
                s.PreviousHash,
                s.ExpiresAt,
                s.RevokedAt))
            .ToArrayAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            try
            {
                if (_started)
                    await _app.StopAsync();
            }
            finally
            {
                await _app.DisposeAsync();
            }
        }
        await _postgres.DisposeAsync();
    }
}

public sealed record SessionSnapshot(
    Guid Id,
    Guid UserId,
    int Generation,
    string CurrentHash,
    string? PreviousHash,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt);

[CollectionDefinition(nameof(IdentityApiCollection))]
public class IdentityApiCollection : ICollectionFixture<IdentityApiFixture>;

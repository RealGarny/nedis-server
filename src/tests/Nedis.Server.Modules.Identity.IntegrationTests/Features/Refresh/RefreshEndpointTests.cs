using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nedis.Server.Modules.Identity.IntegrationTests.Features.Refresh;

[Collection(nameof(IdentityApiCollection))]
public sealed class RefreshEndpointTests(IdentityApiFixture fixture)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static string UniqueLogin() => $"user_{Guid.NewGuid():N}"[..24];

    private async Task<AuthResponseDto> RegisterSpecificAsync(string? login, string? password, CancellationToken ct)
    {
        using var response = await fixture.Client.PostAsJsonAsync(
            "/api/auth/register",
            new { login, password }, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponseDto>(JsonOptions, ct))!;
    }

    private async Task<AuthResponseDto> RegisterAsync(CancellationToken ct)
    {
        string login = UniqueLogin();
        string password = "password123";
        return await RegisterSpecificAsync(login, password, ct);
    }

    private async Task<(AuthResponseDto Registered, AuthResponseDto LoggedIn)> LoginAsync(CancellationToken ct)
    {
        var login = UniqueLogin();
        const string password = "password123";

        var registered = await RegisterSpecificAsync(login, password, ct);

        using var loginResponse = await fixture.Client.PostAsJsonAsync(
            "/api/auth/login", new { login, password }, ct);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var loggedIn = (await loginResponse.Content.ReadFromJsonAsync<AuthResponseDto>(JsonOptions, ct))!;

        return (registered, loggedIn);
    }

    private async Task<(HttpStatusCode Status, AuthResponseDto? Body)> RefreshAsync(
        string refreshToken, CancellationToken ct)
    {
        using var response = await fixture.Client.PostAsJsonAsync(
            "/api/auth/refresh", new { refreshToken }, ct);

        var body = response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<AuthResponseDto>(JsonOptions, ct)
            : null;

        return (response.StatusCode, body);
    }

    private static Guid SessionId(string refreshToken)
    {
        var parts = refreshToken.Split('.');
        Assert.Equal(4, parts.Length);
        return Guid.ParseExact(parts[0], "N");
    }

    private static string SecretHash(string refreshToken)
    {
        var parts = refreshToken.Split('.');
        Assert.Equal(4, parts.Length);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parts[2])));
    }

    [Fact]
    public async Task Login_CreatesSeparatePersistedSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var (registered, loggedIn) = await LoginAsync(ct);

        Assert.NotEmpty(loggedIn.RefreshToken);
        Assert.NotEqual(registered.RefreshToken, loggedIn.RefreshToken);
        Assert.Equal(registered.UserId, loggedIn.UserId);

        var sessions = await fixture.ReadSessionsAsync(loggedIn.UserId, ct);
        Assert.Equal(2, sessions.Length); // Registration also signs the user in.
        Assert.Contains(sessions, s => s.Id == SessionId(registered.RefreshToken) && s.Generation == 1);
        Assert.Contains(sessions, s => s.Id == SessionId(loggedIn.RefreshToken) && s.Generation == 1);
    }

    [Fact]
    public async Task Refresh_ValidToken_RotatesAndPersistsHash()
    {
        var ct = TestContext.Current.CancellationToken;
        var initial = await RegisterAsync(ct: ct);
        var original = Assert.Single(await fixture.ReadSessionsAsync(initial.UserId, ct));

        var (status, rotated) = await RefreshAsync(initial.RefreshToken, ct);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotNull(rotated);
        Assert.NotEqual(initial.RefreshToken, rotated.RefreshToken);
        Assert.NotEmpty(rotated.AccessToken);
        Assert.Equal(initial.UserId, rotated.UserId);
        Assert.Equal(original.Id, SessionId(rotated.RefreshToken));

        var current = Assert.Single(await fixture.ReadSessionsAsync(initial.UserId, ct));
        Assert.Equal(2, current.Generation);
        Assert.Equal(original.CurrentHash, current.PreviousHash);
        Assert.Equal(SecretHash(rotated.RefreshToken), current.CurrentHash);
        Assert.Null(current.RevokedAt);
        Assert.True(current.ExpiresAt >= original.ExpiresAt);
    }

    [Fact]
    public async Task Refresh_PreviousTokenWithinGrace_ReplaysCommittedResponse()
    {
        var ct = TestContext.Current.CancellationToken;
        var initial = await RegisterAsync(ct);

        var (firstStatus, first) = await RefreshAsync(initial.RefreshToken, ct);
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.NotNull(first);

        var (secondStatus, second) = await RefreshAsync(initial.RefreshToken, ct);

        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.NotNull(second);
        Assert.Equal(first.RefreshToken, second.RefreshToken);
        Assert.Equal(first.AccessToken, second.AccessToken);
        // ExpiresIn is the remaining lifetime, so it need not be identical.
        var state = Assert.Single(await fixture.ReadSessionsAsync(initial.UserId, ct));
        Assert.Equal(2, state.Generation);
        Assert.Equal(SecretHash(first.RefreshToken), state.CurrentHash);
        Assert.Null(state.RevokedAt);
    }

    [Fact]
    public async Task Refresh_OlderGeneration_RevokesSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var initial = await RegisterAsync(ct);

        var (firstStatus, first) = await RefreshAsync(initial.RefreshToken, ct);
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.NotNull(first);

        var (secondStatus, second) = await RefreshAsync(first.RefreshToken, ct);
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.NotNull(second);

        // Generation 1 is now older than the allowed previous generation 2.
        var (reuseStatus, _) = await RefreshAsync(initial.RefreshToken, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, reuseStatus);

        var state = Assert.Single(await fixture.ReadSessionsAsync(initial.UserId, ct));
        Assert.Equal(3, state.Generation);
        Assert.NotNull(state.RevokedAt);

        var (afterRevocationStatus, _) = await RefreshAsync(second.RefreshToken, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevocationStatus);
    }

    [Fact]
    public async Task Refresh_ConcurrentRequests_CommitOnlyOneGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        var initial = await RegisterAsync(ct);

        // The two HTTP calls may serialize, or overlap at EF SaveChanges.
        // Both OK (same cached token), or OK + Conflict, are valid outcomes.
        var firstTask = RefreshAsync(initial.RefreshToken, ct);
        var secondTask = RefreshAsync(initial.RefreshToken, ct);
        var results = await Task.WhenAll(firstTask, secondTask);

        Assert.Contains(results, r => r.Status == HttpStatusCode.OK);
        Assert.All(results, r => Assert.True(
            r.Status is HttpStatusCode.OK or HttpStatusCode.Conflict,
            $"Unexpected refresh status: {r.Status}"));

        var accepted = results.Where(r => r.Status == HttpStatusCode.OK)
            .Select(r => r.Body!.RefreshToken)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // A 200 response may only expose the token from the committed exchange.
        Assert.Single(accepted);

        var state = Assert.Single(await fixture.ReadSessionsAsync(initial.UserId, ct));
        Assert.Equal(2, state.Generation);
        Assert.Equal(SecretHash(accepted[0]), state.CurrentHash);
        Assert.Null(state.RevokedAt);
    }
}

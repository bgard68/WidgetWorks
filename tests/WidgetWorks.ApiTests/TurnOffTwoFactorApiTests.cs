using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using OtpNet;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// Turning two-factor off over HTTP, against real PostgreSQL: a session alone does not do it, a code
/// does, wrong codes count towards the sign-in lock, and the administrator's reset still needs none.
/// </summary>
[Collection(ApiCollection.Name)]
public class TurnOffTwoFactorApiTests(ApiFixture api)
{
    private const int AttemptsBeforeLock = 5;

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"code\":null,\"recoveryCode\":null}")]
    [InlineData("{\"code\":\"\"}")]
    public async Task Without_a_code_it_is_refused_counted_and_stays_on(string? json)
    {
        using var account = await EnrolledAsync();
        using var body = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json");

        var response = await account.Client.PostAsync("/2fa/disable", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.StartsWith("Enter a code from your authenticator app", await ErrorAsync(response));
        Assert.Equal((true, 1), await StateAsync(account));

        // The session that asked is still good: a refusal signs nobody out.
        Assert.Equal(HttpStatusCode.OK, (await account.Client.GetAsync("/account/profile")).StatusCode);
    }

    [Fact]
    public async Task A_current_authenticator_code_turns_it_off_and_ends_every_session()
    {
        using var account = await EnrolledAsync();

        var response = await account.Client.PostAsJsonAsync("/2fa/disable", new { code = NextCode(account.Secret) });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal((false, 0), await StateAsync(account));
        Assert.Equal(HttpStatusCode.Unauthorized, (await account.Client.GetAsync("/account/profile")).StatusCode);

        // A password is enough again.
        using var client = api.Client();
        var plain = await ApiFixture.LoginAsync(client, account.Email);
        Assert.False(string.IsNullOrEmpty(plain.GetProperty("accessToken").GetString()));
    }

    [Fact]
    public async Task An_unused_recovery_code_turns_it_off_but_a_used_one_does_not()
    {
        using var account = await EnrolledAsync();
        using var client = api.Client();
        var challengeToken = await ChallengeAsync(client, account.Email);
        (await client.PostAsJsonAsync("/auth/2fa/recovery",
            new { challengeToken, recoveryCode = account.RecoveryCodes[0] })).EnsureSuccessStatusCode();

        var used = await account.Client.PostAsJsonAsync("/2fa/disable", new { recoveryCode = account.RecoveryCodes[0] });
        Assert.Equal(HttpStatusCode.BadRequest, used.StatusCode);
        Assert.Equal("Invalid recovery code.", await ErrorAsync(used));
        Assert.Equal((true, 1), await StateAsync(account));

        var unused = await account.Client.PostAsJsonAsync("/2fa/disable", new { recoveryCode = account.RecoveryCodes[1] });
        Assert.Equal(HttpStatusCode.NoContent, unused.StatusCode);
        Assert.Equal((false, 0), await StateAsync(account));
    }

    [Fact]
    public async Task An_authenticator_code_that_signed_somebody_in_does_not_also_turn_it_off()
    {
        using var account = await EnrolledAsync();

        var response = await account.Client.PostAsJsonAsync("/2fa/disable", new { code = account.SignInCode });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal((true, 1), await StateAsync(account));
    }

    [Fact]
    public async Task Wrong_codes_lock_the_account_for_signing_in_as_well()
    {
        using var account = await EnrolledAsync();
        for (var i = 0; i < AttemptsBeforeLock; i++)
        {
            var wrong = await account.Client.PostAsJsonAsync("/2fa/disable", new { recoveryCode = "not-a-code" });
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        }

        var right = await account.Client.PostAsJsonAsync("/2fa/disable", new { recoveryCode = account.RecoveryCodes[1] });
        Assert.Equal(HttpStatusCode.BadRequest, right.StatusCode);
        Assert.Contains("temporarily locked", await ErrorAsync(right));
        Assert.True((await StateAsync(account)).Enabled);

        using var client = api.Client();
        var signIn = await client.PostAsJsonAsync("/auth/login", new { email = account.Email, password = ApiFixture.Password });
        Assert.Equal(HttpStatusCode.Unauthorized, signIn.StatusCode);
    }

    [Fact]
    public async Task An_administrator_resets_it_without_a_code_and_the_trail_says_who()
    {
        using var account = await EnrolledAsync();
        await using var db = new NpgsqlConnection(api.ConnectionString);
        var id = await db.ExecuteScalarAsync<Guid>("select id from users where email = @Email", new { account.Email });

        using var admin = await PrivateAdministratorAsync(db);

        (await admin.PostAsync($"/admin/users/{id}/reset-2fa", null)).EnsureSuccessStatusCode();

        Assert.False((await StateAsync(account)).Enabled);
        var actions = (await db.QueryAsync<string>(
            "select action from audit_events where user_id = @id and action in ('2fa.reset_by_admin', '2fa.disabled')",
            new { id })).ToList();
        Assert.Equal(["2fa.reset_by_admin"], actions);
    }

    [Fact]
    public async Task The_published_administrator_cannot_take_a_second_factor_away()
    {
        using var account = await EnrolledAsync();
        using var admin = await api.SignedInAsync(ApiFixture.AdminEmail);
        await using var db = new NpgsqlConnection(api.ConnectionString);
        var id = await db.ExecuteScalarAsync<Guid>("select id from users where email = @Email", new { account.Email });

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"/admin/users/{id}/reset-2fa", null)).StatusCode);

        Assert.True((await StateAsync(account)).Enabled);
    }

    [Fact]
    public async Task Ending_sessions_lifts_a_lock_for_a_private_administrator_but_not_for_the_published_one()
    {
        using var account = await EnrolledAsync();
        await using var db = new NpgsqlConnection(api.ConnectionString);
        var id = await db.ExecuteScalarAsync<Guid>("select id from users where email = @Email", new { account.Email });
        Task<bool> LockedAsync() => db.ExecuteScalarAsync<bool>(
            "select coalesce(locked_until > now(), false) from users where id = @id", new { id });
        for (var attempt = 0; attempt < AttemptsBeforeLock; attempt++)
        {
            await account.Client.PostAsJsonAsync("/2fa/disable", new { recoveryCode = "not-one" });
        }

        Assert.True(await LockedAsync());

        using var published = await api.SignedInAsync(ApiFixture.AdminEmail);
        (await published.PostAsync($"/admin/users/{id}/revoke-sessions", null)).EnsureSuccessStatusCode();
        Assert.True(await LockedAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await account.Client.GetAsync("/account/profile")).StatusCode);

        using var staff = await PrivateAdministratorAsync(db);
        (await staff.PostAsync($"/admin/users/{id}/revoke-sessions", null)).EnsureSuccessStatusCode();
        Assert.False(await LockedAsync());
    }

    // ---- helpers -------------------------------------------------------------------------

    /// <summary>An administrator of the shop's own, not the sign-in that the demo publishes.</summary>
    private async Task<HttpClient> PrivateAdministratorAsync(NpgsqlConnection db)
    {
        var (fresh, email) = await api.FreshCustomerAsync();
        using var _fresh = fresh;
        await db.ExecuteAsync("update users set role = 'Administrator' where email = @email", new { email });
        return await api.SignedInAsync(email);
    }

    private sealed record Enrolled(
        string Email, string Secret, IReadOnlyList<string> RecoveryCodes, string SignInCode, HttpClient Client) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    /// <summary>A customer with two-factor on, signed in with it.</summary>
    private async Task<Enrolled> EnrolledAsync()
    {
        var (fresh, email) = await api.FreshCustomerAsync();
        using var _fresh = fresh;
        var enroll = await (await fresh.PostAsync("/2fa/enroll", null)).Content.ReadFromJsonAsync<JsonElement>();
        var secret = enroll.GetProperty("secretBase32").GetString()!;
        var confirm = await fresh.PostAsJsonAsync("/2fa/enroll/confirm", new { code = CodeAt(secret, DateTime.UtcNow) });
        confirm.EnsureSuccessStatusCode();
        var recoveryCodes = (await confirm.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();

        var client = api.Client();
        var signInCode = CodeAt(secret, DateTime.UtcNow);
        var signIn = await client.PostAsJsonAsync(
            "/auth/2fa", new { challengeToken = await ChallengeAsync(client, email), code = signInCode });
        signIn.EnsureSuccessStatusCode();
        var session = await signIn.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", session.GetProperty("accessToken").GetString());
        return new Enrolled(email, secret, recoveryCodes, signInCode, client);
    }

    /// <summary>
    /// The code for the following thirty seconds. The verifier allows for a clock one step ahead, and
    /// this one is still unspent after the current code has signed somebody in.
    /// </summary>
    private static string NextCode(string secret) => CodeAt(secret, DateTime.UtcNow.AddSeconds(30));

    private static string CodeAt(string secret, DateTime moment)
        => new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp(moment);

    private static async Task<string> ChallengeAsync(HttpClient client, string email)
        => (await ApiFixture.LoginAsync(client, email)).GetProperty("challengeToken").GetString()!;

    private static async Task<string> ErrorAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;

    private async Task<(bool Enabled, int Failures)> StateAsync(Enrolled account)
    {
        await using var db = new NpgsqlConnection(api.ConnectionString);
        return await db.QuerySingleAsync<(bool, int)>(
            "select two_factor_enabled, failed_access_count from users where email = @Email", new { account.Email });
    }
}

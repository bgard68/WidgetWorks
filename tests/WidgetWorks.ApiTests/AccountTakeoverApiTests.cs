using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OtpNet;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Infrastructure.Security;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// The ways someone who should be locked out of an account could stay in it, driven over HTTP against
/// real PostgreSQL.
///
/// Most of these are races, and a race asserted by luck passes on a quiet machine whether or not the
/// code is right. So where an ordering matters it is forced: <see cref="GatedPasswordHasher"/> holds a
/// sign-in at exactly the point where it has read the account and not yet written anything back. The
/// remaining ones fire genuinely parallel requests and assert something that must hold every time.
/// </summary>
[Collection(ApiCollection.Name)]
public class AccountTakeoverApiTests(ApiFixture api)
{
    private const string NewPassword = "An0ther!Passw0rd";

    // ---- a stale copy of the account must not be written back ----------------------------

    [Fact]
    public async Task A_password_change_survives_a_wrong_sign_in_that_was_already_under_way()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        await using var gated = new GatedHost(api);

        var stale = await gated.StartLoginAndHoldAsync(email, "Wr0ng!Passw0rd");
        (await ChangePasswordAsync(owner)).EnsureSuccessStatusCode();
        gated.Hasher.Release();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stale).StatusCode);

        using var client = api.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await TryLoginAsync(client, email, ApiFixture.Password)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TryLoginAsync(client, email, NewPassword)).StatusCode);

        // The access token from before the change stays dead too: the old stamp did not come back.
        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.GetAsync("/account/profile")).StatusCode);
    }

    [Fact]
    public async Task Securing_an_account_survives_a_wrong_sign_in_that_was_already_under_way()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        await using var gated = new GatedHost(api);

        var stale = await gated.StartLoginAndHoldAsync(email, "Wr0ng!Passw0rd");
        (await owner.PostAsync("/auth/secure-account", null)).EnsureSuccessStatusCode();
        gated.Hasher.Release();
        await stale;

        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.GetAsync("/account/profile")).StatusCode);
    }

    [Fact]
    public async Task A_sign_in_with_the_old_password_that_overlaps_the_change_leaves_no_usable_session()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        await using var gated = new GatedHost(api);

        // The thief knows the old password, and presses "sign in" a moment before the owner changes it.
        var thief = await gated.StartLoginAndHoldAsync(email, ApiFixture.Password);
        (await ChangePasswordAsync(owner)).EnsureSuccessStatusCode();
        gated.Hasher.Release();
        var response = await thief;

        if (response.StatusCode == HttpStatusCode.OK)
        {
            var tokens = await response.Content.ReadFromJsonAsync<JsonElement>();
            using var client = api.Client();
            Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, tokens)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, await ProfileStatusAsync(tokens));
        }
    }

    [Fact]
    public async Task A_password_change_by_a_thief_cannot_land_on_top_of_the_owners_reset()
    {
        var (thief, email) = await api.FreshCustomerAsync();
        using var _thief = thief;
        await using var gated = new GatedHost(api);

        // Held after the thief's request has read the account and is checking the old password.
        using var viaGate = gated.Client();
        viaGate.DefaultRequestHeaders.Authorization = thief.DefaultRequestHeaders.Authorization;
        gated.Hasher.HoldNext();
        var overwrite = ChangePasswordAsync(viaGate, "Th1ef!Passw0rd");
        await gated.Hasher.Reached;

        await gated.ResetPasswordByEmailAsync(email, NewPassword);
        gated.Hasher.Release();

        Assert.Equal(HttpStatusCode.BadRequest, (await overwrite).StatusCode);
        using var client = api.Client();
        Assert.Equal(HttpStatusCode.OK, (await TryLoginAsync(client, email, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await TryLoginAsync(client, email, "Th1ef!Passw0rd")).StatusCode);
    }

    // ---- lockout -------------------------------------------------------------------------

    [Fact]
    public async Task Parallel_wrong_passwords_lock_the_account()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        using var client = api.Client();

        var guesses = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => TryLoginAsync(client, email, $"Wr0ng!Passw0rd{i}")));
        Assert.All(guesses, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));

        var afterwards = await TryLoginAsync(client, email, ApiFixture.Password);
        Assert.Equal(HttpStatusCode.Unauthorized, afterwards.StatusCode);
        Assert.Contains("locked", await ErrorAsync(afterwards));
    }

    [Fact]
    public async Task The_right_password_is_refused_when_the_account_locked_while_it_was_being_checked()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        await using var gated = new GatedHost(api);

        // One guess of a large parallel burst happens to be right. It read the account before the lock
        // existed; accepting it would make the lock only as strong as the burst is small.
        var lucky = await gated.StartLoginAndHoldAsync(email, ApiFixture.Password);
        using var client = api.Client();
        for (var i = 0; i < 5; i++)
        {
            await TryLoginAsync(client, email, "Wr0ng!Passw0rd");
        }

        gated.Hasher.Release();
        var response = await lucky;
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("locked", await ErrorAsync(response));
    }

    // ---- refresh rotation ----------------------------------------------------------------

    [Fact]
    public async Task One_refresh_token_used_twice_at_once_never_becomes_two_sessions()
    {
        using var client = api.Client();
        for (var round = 0; round < 10; round++)
        {
            var (owner, email) = await api.FreshCustomerAsync();
            using var _owner = owner;
            var session = await ApiFixture.LoginAsync(client, email);

            var both = await Task.WhenAll(RefreshAsync(client, session), RefreshAsync(client, session));

            Assert.Equal(1, both.Count(r => r.StatusCode == HttpStatusCode.OK));

            // One of the two is a copy, and nothing says which, so the family ends: the same answer a
            // replay a second later already gets.
            var winner = both.Single(r => r.StatusCode == HttpStatusCode.OK);
            var next = await winner.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, next)).StatusCode);
        }
    }

    [Fact]
    public async Task A_thief_refreshing_in_a_loop_does_not_survive_secure_my_account()
    {
        using var client = api.Client();
        for (var round = 0; round < 15; round++)
        {
            var (owner, email) = await api.FreshCustomerAsync();
            using var _owner = owner;
            var stolen = await ApiFixture.LoginAsync(client, email);

            var turns = 0;
            var loop = Task.Run(async () =>
            {
                var current = stolen;
                while (true)
                {
                    var response = await RefreshAsync(client, current);
                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        return current;
                    }

                    current = await response.Content.ReadFromJsonAsync<JsonElement>();
                    if (Interlocked.Increment(ref turns) > 2000)
                    {
                        return current;   // still being served: the assertions below say so
                    }
                }
            });

            while (Volatile.Read(ref turns) < 3)
            {
                await Task.Yield();
            }

            (await owner.PostAsync("/auth/secure-account", null)).EnsureSuccessStatusCode();
            var last = await loop;

            Assert.Equal(0, await ActiveSessionsAsync(email));

            // Not even the fifteen minutes an access token would give: it must carry the old stamp.
            Assert.Equal(HttpStatusCode.Unauthorized, await ProfileStatusAsync(last));
        }
    }

    [Fact]
    public async Task Logging_out_with_a_token_that_was_already_rotated_ends_the_session_that_replaced_it()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        using var client = api.Client();
        var first = await ApiFixture.LoginAsync(client, email);
        var second = await (await RefreshAsync(client, first)).Content.ReadFromJsonAsync<JsonElement>();

        await client.PostAsJsonAsync("/auth/logout", new { refreshToken = first.GetProperty("refreshToken").GetString() });

        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, second)).StatusCode);
    }

    [Fact]
    public async Task A_spent_refresh_token_coming_back_is_recorded_once()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        using var client = api.Client();
        var copied = await ApiFixture.LoginAsync(client, email);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(client, copied)).StatusCode);

        // Repeating it finds nothing left to end, so it cannot be used to fill the audit log.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, copied)).StatusCode);
        }

        Assert.Equal(1, await ReuseEventsAsync(email));
    }

    [Fact]
    public async Task A_device_that_was_signed_out_is_not_recorded_as_a_theft()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        using var client = api.Client();
        var otherDevice = await ApiFixture.LoginAsync(client, email);
        (await ChangePasswordAsync(owner)).EnsureSuccessStatusCode();

        // What every other device does next, honestly, on its own.
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, otherDevice)).StatusCode);

        Assert.Equal(0, await ReuseEventsAsync(email));
    }

    // ---- reset links ---------------------------------------------------------------------

    [Fact]
    public async Task One_reset_link_used_many_times_at_once_sets_one_password()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        await using var mail = new GatedHost(api);
        using var client = mail.Client();
        var token = await mail.RequestResetLinkAsync(email);

        var uses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            client.PostAsJsonAsync("/auth/reset-password", new { token, newPassword = $"Par4llel!Passw0rd{i}" })));

        var winner = Assert.Single(Enumerable.Range(0, 6), i => uses[i].IsSuccessStatusCode);
        Assert.All(uses.Where(r => !r.IsSuccessStatusCode), r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Equal(HttpStatusCode.OK, (await TryLoginAsync(client, email, $"Par4llel!Passw0rd{winner}")).StatusCode);
    }

    [Fact]
    public async Task The_first_google_sign_in_cancels_a_reset_link_that_was_never_used()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        await using var google = new GatedHost(api);
        using var client = google.Client();
        var token = await google.RequestResetLinkAsync(email);

        await google.GoogleSignInAsync(client, email);

        var late = await client.PostAsJsonAsync("/auth/reset-password", new { token, newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await TryLoginAsync(client, email, NewPassword)).StatusCode);
    }

    // ---- first Google link ---------------------------------------------------------------

    [Fact]
    public async Task The_first_google_sign_in_ends_a_password_planted_on_the_address_beforehand()
    {
        // A stranger registers the victim's address. Registration never proves they own it.
        var (planted, email) = await api.FreshCustomerAsync();
        using var _planted = planted;
        using var client = api.Client();
        var plantedSession = await ApiFixture.LoginAsync(client, email);

        await using var google = new GatedHost(api);
        using var victim = google.Client();
        var signedIn = await google.GoogleSignInAsync(victim, email);

        Assert.Equal(HttpStatusCode.OK, await ProfileStatusAsync(signedIn));
        Assert.Equal(HttpStatusCode.Unauthorized, (await TryLoginAsync(client, email, ApiFixture.Password)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await planted.GetAsync("/account/profile")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, plantedSession)).StatusCode);
    }

    [Fact]
    public async Task The_first_google_sign_in_removes_an_authenticator_planted_on_the_address_beforehand()
    {
        // The stranger turned two-factor on as well, so any password the victim chose later would have
        // been answered with a demand for the stranger's code.
        var planted = await EnrolledAsync();

        await using var google = new GatedHost(api);
        using var victim = google.Client();
        await google.GoogleSignInAsync(victim, planted.Email);

        Assert.Equal(0, await ScalarAsync<long>(
            @"select (select count(*) from two_factor_secrets s where s.user_id = u.id)
                   + (select count(*) from recovery_codes c where c.user_id = u.id)
              from users u where u.email = @Email",
            new { planted.Email }));

        await google.ResetPasswordByEmailAsync(planted.Email, NewPassword);
        var signedIn = await ApiFixture.LoginAsync(victim, planted.Email, NewPassword);
        Assert.Equal(HttpStatusCode.OK, await ProfileStatusAsync(signedIn));   // a session, not a challenge

        // And the owner can set up their own.
        victim.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", signedIn.GetProperty("accessToken").GetString());
        Assert.Equal(HttpStatusCode.OK, (await victim.PostAsync("/2fa/enroll", null)).StatusCode);
    }

    [Fact]
    public async Task An_honest_owner_who_links_google_can_return_and_set_a_password_again()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        (await owner.PutAsJsonAsync("/account/profile", new { displayName = "Jay" })).EnsureSuccessStatusCode();

        await using var google = new GatedHost(api);
        using var client = google.Client();
        await google.GoogleSignInAsync(client, email);

        // Set a password again through the ordinary reset link.
        await google.ResetPasswordByEmailAsync(email, NewPassword);
        Assert.Equal(HttpStatusCode.OK, (await TryLoginAsync(client, email, NewPassword)).StatusCode);

        // Only the FIRST link clears anything. Coming back through Google keeps the password, the
        // session that password opened, and the name they chose.
        var byPassword = await ApiFixture.LoginAsync(client, email, NewPassword);
        var again = await google.GoogleSignInAsync(client, email);
        Assert.Equal(HttpStatusCode.OK, await ProfileStatusAsync(again));
        Assert.Equal(HttpStatusCode.OK, await ProfileStatusAsync(byPassword));
        Assert.Equal(HttpStatusCode.OK, (await TryLoginAsync(client, email, NewPassword)).StatusCode);
        Assert.Equal("Jay", await ScalarAsync<string>("select display_name from users where email = @email", new { email }));
    }

    [Fact]
    public async Task A_different_google_account_with_the_same_address_is_refused_and_changes_nothing()
    {
        // An address can pass to someone else: a company reissues it, or a domain changes hands.
        // Google then vouches for the address under a new id.
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        await using var google = new GatedHost(api);
        using var client = google.Client();
        await google.GoogleSignInAsync(client, email);
        await google.ResetPasswordByEmailAsync(email, NewPassword);
        var session = await ApiFixture.LoginAsync(client, email, NewPassword);

        var response = await client.PostAsJsonAsync("/auth/google", new { idToken = $"{email}|sub-someone-else" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("different Google account", await ErrorAsync(response));
        Assert.Equal("sub-" + email, await ScalarAsync<string>("select google_sub from users where email = @email", new { email }));
        Assert.Equal(HttpStatusCode.OK, await ProfileStatusAsync(session));
        Assert.Equal(HttpStatusCode.OK, (await TryLoginAsync(client, email, NewPassword)).StatusCode);
    }

    [Fact]
    public async Task A_shared_demo_account_cannot_be_taken_over_through_google()
    {
        await using var google = new GatedHost(api);
        using var client = google.Client();

        var response = await client.PostAsJsonAsync("/auth/google", new { idToken = ApiFixture.ManagerEmail });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(await ScalarAsync<string?>(
            "select google_sub from users where email = @email", new { email = ApiFixture.ManagerEmail }));
        Assert.Equal(HttpStatusCode.OK,
            (await TryLoginAsync(client, ApiFixture.ManagerEmail, ApiFixture.Password)).StatusCode);
    }

    // ---- two-factor ----------------------------------------------------------------------

    [Theory]
    [InlineData("/auth/2fa", "code")]
    [InlineData("/auth/2fa/recovery", "recoveryCode")]
    public async Task Wrong_second_factors_lock_the_account_even_between_right_passwords(string route, string field)
    {
        var account = await EnrolledAsync();
        using var client = api.Client();

        for (var i = 0; i < 5; i++)
        {
            // A right password before every guess. If that cleared the count, a thief who has the
            // password could guess codes for ever.
            var challenge = await ChallengeAsync(client, account.Email);
            var wrong = await client.PostAsJsonAsync(route, new Dictionary<string, string?>
            {
                ["challengeToken"] = challenge,
                [field] = "not-a-code",
            });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        Assert.True(await ScalarAsync<bool>(
            "select locked_until > now() from users where email = @Email", new { account.Email }));
    }

    [Fact]
    public async Task A_locked_account_refuses_the_right_second_factor()
    {
        var account = await EnrolledAsync();
        using var client = api.Client();
        var challenge = await ChallengeAsync(client, account.Email);

        // Parallel, because that is how the password count was got round.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            client.PostAsJsonAsync("/auth/2fa", new { challengeToken = challenge, code = "not-a-code" })));

        var totp = await client.PostAsJsonAsync("/auth/2fa",
            new { challengeToken = challenge, code = CurrentCode(account.Secret) });
        var recovery = await client.PostAsJsonAsync("/auth/2fa/recovery",
            new { challengeToken = challenge, recoveryCode = account.RecoveryCode });

        Assert.Equal(HttpStatusCode.Unauthorized, totp.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, recovery.StatusCode);

        // Refused before it was looked at, so the owner still has it when the lock ends.
        Assert.Equal(10, await ScalarAsync<long>(
            @"select count(*) from recovery_codes c join users u on u.id = c.user_id
              where u.email = @Email and c.used_at is null",
            new { account.Email }));
    }

    [Fact]
    public async Task A_two_factor_code_signs_in_once()
    {
        var account = await EnrolledAsync();
        using var client = api.Client();
        var challenge = await ChallengeAsync(client, account.Email);
        var code = CurrentCode(account.Secret);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            client.PostAsJsonAsync("/auth/2fa", new { challengeToken = challenge, code })));

        Assert.Equal(1, attempts.Count(r => r.StatusCode == HttpStatusCode.OK));
    }

    [Fact]
    public async Task A_missing_second_factor_is_refused_rather_than_an_error()
    {
        var account = await EnrolledAsync();
        using var client = api.Client();
        var challenge = await ChallengeAsync(client, account.Email);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/auth/2fa", new { challengeToken = challenge })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/auth/2fa/recovery", new { challengeToken = challenge })).StatusCode);
    }

    [Fact]
    public async Task A_stolen_session_cannot_replace_an_authenticator_that_is_in_use()
    {
        var account = await EnrolledAsync();
        using var client = api.Client();
        var signedIn = await SecondFactorAsync(client, account);

        using var thief = api.Client();
        thief.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", signedIn.GetProperty("accessToken").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await thief.PostAsync("/2fa/enroll", null)).StatusCode);

        // Confirming again would hand out ten fresh recovery codes, and this route is not throttled.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await thief.PostAsJsonAsync("/2fa/enroll/confirm", new { code = CurrentCode(account.Secret) })).StatusCode);

        // The owner's authenticator is untouched: same secret, still confirmed, same recovery codes.
        Assert.Equal(account.Secret, await ScalarAsync<string>(
            "select s.secret from two_factor_secrets s join users u on u.id = s.user_id where u.email = @Email and s.is_confirmed",
            new { account.Email }));
        var challenge = await ChallengeAsync(client, account.Email);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/auth/2fa/recovery",
            new { challengeToken = challenge, recoveryCode = account.RecoveryCode })).StatusCode);
    }

    [Theory]
    [InlineData("GET", "/account/profile")]
    [InlineData("GET", "/orders")]
    [InlineData("POST", "/2fa/disable")]
    [InlineData("POST", "/auth/secure-account")]
    public async Task A_sign_in_still_waiting_for_its_second_factor_opens_nothing(string method, string path)
    {
        var account = await EnrolledAsync();
        using var client = api.Client();
        using var halfSignedIn = api.Client();
        halfSignedIn.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await ChallengeAsync(client, account.Email));

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await halfSignedIn.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(await ScalarAsync<bool>(
            "select two_factor_enabled from users where email = @Email", new { account.Email }));
    }

    [Theory]
    [InlineData("reset", "/auth/2fa")]
    [InlineData("reset", "/auth/2fa/recovery")]
    [InlineData("secure", "/auth/2fa")]
    [InlineData("secure", "/auth/2fa/recovery")]
    public async Task A_half_finished_sign_in_does_not_survive_locking_everyone_out(string how, string route)
    {
        var account = await EnrolledAsync();
        await using var mail = new GatedHost(api);
        using var client = api.Client();
        using var owner = api.Client();
        var session = await SecondFactorAsync(owner, account);
        owner.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", session.GetProperty("accessToken").GetString());

        // The thief typed the stolen password and is now looking at the prompt for a code.
        var challengeToken = await ChallengeAsync(client, account.Email);

        if (how == "reset")
        {
            await mail.ResetPasswordByEmailAsync(account.Email, NewPassword);
        }
        else
        {
            (await owner.PostAsync("/auth/secure-account", null)).EnsureSuccessStatusCode();
        }

        var response = await client.PostAsJsonAsync(route, new
        {
            challengeToken,
            code = NextCode(account.Secret),
            recoveryCode = account.RecoveryCode,
        });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        // The refusal cost the owner nothing, and a sign-in started now goes through.
        var password = how == "reset" ? NewPassword : ApiFixture.Password;
        var fresh = (await ApiFixture.LoginAsync(client, account.Email, password)).GetProperty("challengeToken").GetString();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/auth/2fa/recovery",
            new { challengeToken = fresh, recoveryCode = account.RecoveryCode })).StatusCode);
    }

    [Fact]
    public async Task Turning_two_factor_on_ends_the_sessions_that_never_proved_it()
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        using var client = api.Client();
        var elsewhere = await ApiFixture.LoginAsync(client, email);

        var enroll = await (await owner.PostAsync("/2fa/enroll", null)).Content.ReadFromJsonAsync<JsonElement>();
        var code = CurrentCode(enroll.GetProperty("secretBase32").GetString()!);
        (await owner.PostAsJsonAsync("/2fa/enroll/confirm", new { code })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, await ProfileStatusAsync(elsewhere));
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, elsewhere)).StatusCode);
        Assert.Equal(0, await ActiveSessionsAsync(email));
    }

    [Fact]
    public async Task Turning_two_factor_off_ends_the_other_sessions()
    {
        var account = await EnrolledAsync();
        using var client = api.Client();
        var elsewhere = await SecondFactorAsync(client, account);
        using var owner = api.Client();
        owner.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", elsewhere.GetProperty("accessToken").GetString());

        Assert.Equal(HttpStatusCode.NoContent,
            (await owner.PostAsJsonAsync("/2fa/disable", new { recoveryCode = account.RecoveryCode })).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, elsewhere)).StatusCode);
        Assert.Equal(0, await ActiveSessionsAsync(account.Email));
    }

    [Fact]
    public async Task Turning_off_two_factor_that_was_never_on_signs_no_other_demo_visitor_out()
    {
        // Everyone who tries the demo shares this account, and the route takes no proof.
        using var client = api.Client();
        var visitor = await ApiFixture.LoginAsync(client, ApiFixture.CustomerEmail);
        using var another = await api.SignedInAsync(ApiFixture.CustomerEmail);

        Assert.Equal(HttpStatusCode.NoContent, (await another.PostAsync("/2fa/disable", null)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, await ProfileStatusAsync(visitor));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(client, visitor)).StatusCode);
    }

    // ---- small faults --------------------------------------------------------------------

    [Theory]
    [InlineData("{\"email\":\"EMAIL\"}")]
    [InlineData("{\"email\":\"EMAIL\",\"password\":null}")]
    public async Task A_missing_password_gives_the_same_answer_whether_or_not_the_account_exists(string body)
    {
        var (owner, email) = await api.FreshCustomerAsync();
        using var _owner = owner;
        using var client = api.Client();

        async Task<(HttpStatusCode, string)> Send(string address)
        {
            using var content = new StringContent(body.Replace("EMAIL", address), System.Text.Encoding.UTF8, "application/json");
            var response = await client.PostAsync("/auth/login", content);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        var known = await Send(email);
        var unknown = await Send($"nobody-{Guid.NewGuid():N}@widgetworks.test");

        Assert.Equal(HttpStatusCode.Unauthorized, known.Item1);
        Assert.Equal(unknown, known);
    }

    [Fact]
    public async Task Changing_a_shared_demo_password_is_refused_with_a_reason()
    {
        using var demo = await api.SignedInAsync(ApiFixture.CustomerEmail);

        var response = await ChangePasswordAsync(demo);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("demo account", await ErrorAsync(response));

        // And the visitor who tried is not signed out for it.
        Assert.Equal(HttpStatusCode.OK, (await demo.GetAsync("/account/profile")).StatusCode);
    }

    // ---- helpers -------------------------------------------------------------------------

    private sealed record Enrolled(string Email, string Secret, string RecoveryCode);

    private static string CurrentCode(string secretBase32)
        => new Totp(Base32Encoding.ToBytes(secretBase32)).ComputeTotp(DateTime.UtcNow);

    /// <summary>
    /// The code for the following thirty seconds. The verifier allows for a clock one step ahead, and
    /// this one is still unspent when the current code has already signed somebody in.
    /// </summary>
    private static string NextCode(string secretBase32)
        => new Totp(Base32Encoding.ToBytes(secretBase32)).ComputeTotp(DateTime.UtcNow.AddSeconds(30));

    private async Task<Enrolled> EnrolledAsync()
    {
        var (client, email) = await api.FreshCustomerAsync();
        using var _client = client;
        var enroll = await (await client.PostAsync("/2fa/enroll", null)).Content.ReadFromJsonAsync<JsonElement>();
        var secret = enroll.GetProperty("secretBase32").GetString()!;
        var confirm = await client.PostAsJsonAsync("/2fa/enroll/confirm", new { code = CurrentCode(secret) });
        confirm.EnsureSuccessStatusCode();
        var codes = (await confirm.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCodes");
        return new Enrolled(email, secret, codes[0].GetString()!);
    }

    private static async Task<string> ChallengeAsync(HttpClient client, string email)
        => (await ApiFixture.LoginAsync(client, email)).GetProperty("challengeToken").GetString()!;

    private static async Task<JsonElement> SecondFactorAsync(HttpClient client, Enrolled account)
    {
        var challengeToken = await ChallengeAsync(client, account.Email);
        var response = await client.PostAsJsonAsync("/auth/2fa", new { challengeToken, code = CurrentCode(account.Secret) });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<HttpResponseMessage> TryLoginAsync(HttpClient client, string email, string password)
        => client.PostAsJsonAsync("/auth/login", new { email, password });

    private static Task<HttpResponseMessage> ChangePasswordAsync(HttpClient client, string newPassword = NewPassword)
        => client.PostAsJsonAsync("/account/password", new { currentPassword = ApiFixture.Password, newPassword });

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, JsonElement session)
        => client.PostAsJsonAsync("/auth/refresh", new { refreshToken = session.GetProperty("refreshToken").GetString() });

    private async Task<HttpStatusCode> ProfileStatusAsync(JsonElement session)
    {
        using var client = api.Client();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", session.GetProperty("accessToken").GetString());
        return (await client.GetAsync("/account/profile")).StatusCode;
    }

    private static async Task<string> ErrorAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;

    private Task<long> ActiveSessionsAsync(string email)
        => ScalarAsync<long>(
            @"select count(*) from refresh_tokens t join users u on u.id = t.user_id
              where u.email = @email and t.revoked_at is null",
            new { email });

    private Task<long> ReuseEventsAsync(string email)
        => ScalarAsync<long>(
            @"select count(*) from audit_events a join users u on u.id = a.user_id
              where u.email = @email and a.action = 'session.refresh_reuse'",
            new { email });

    private async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var db = new NpgsqlConnection(api.ConnectionString);
        return (await db.ExecuteScalarAsync<T>(sql, args))!;
    }

    /// <summary>
    /// A second host on the same database whose password check can be paused, whose Google validator
    /// takes the posted token as the verified address, and whose mail can be read back.
    /// </summary>
    private sealed class GatedHost : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _parent;
        private readonly WebApplicationFactory<Program> _host;
        private readonly CapturingEmailSender _mail = new();

        public GatedHost(ApiFixture api)
        {
            _parent = api.FactoryWith();
            _host = _parent.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            {
                services.AddSingleton<IPasswordHasher>(Hasher);
                services.AddSingleton<IEmailSender>(_mail);
                services.AddSingleton<IGoogleTokenValidator, TrustingGoogleValidator>();
            }));
        }

        public GatedPasswordHasher Hasher { get; } = new();

        public HttpClient Client() => _host.CreateClient();

        /// <summary>Returns once the sign-in has read the account and is checking the password.</summary>
        public async Task<Task<HttpResponseMessage>> StartLoginAndHoldAsync(string email, string password)
        {
            var client = Client();
            Hasher.HoldNext();
            var login = TryLoginAsync(client, email, password);
            await Hasher.Reached;
            return login;
        }

        public async Task<JsonElement> GoogleSignInAsync(HttpClient client, string email)
        {
            var response = await client.PostAsJsonAsync("/auth/google", new { idToken = email });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        /// <summary>Asks for a reset link and returns the token in it.</summary>
        public async Task<string> RequestResetLinkAsync(string email)
        {
            using var client = Client();
            (await client.PostAsJsonAsync("/auth/forgot-password", new { email })).EnsureSuccessStatusCode();
            var body = _mail.Sent.Last(m => m.To == email && m.TextBody.Contains("token=")).TextBody;
            return Regex.Match(body, @"token=([^\s""<&]+)").Groups[1].Value;
        }

        public async Task ResetPasswordByEmailAsync(string email, string newPassword)
        {
            var token = await RequestResetLinkAsync(email);
            using var client = Client();
            (await client.PostAsJsonAsync("/auth/reset-password", new { token, newPassword })).EnsureSuccessStatusCode();
        }

        public async ValueTask DisposeAsync()
        {
            Hasher.Release();
            await _host.DisposeAsync();
            await _parent.DisposeAsync();
        }
    }

    /// <summary>The real bcrypt hasher, with one check that can be held open.</summary>
    private sealed class GatedPasswordHasher : IPasswordHasher
    {
        private readonly BcryptPasswordHasher _inner = new();
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _gate = new(initialState: true);
        private int _holdNext;

        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void HoldNext()
        {
            _gate.Reset();
            Volatile.Write(ref _holdNext, 1);
        }

        public void Release() => _gate.Set();

        public string Hash(string password) => _inner.Hash(password);

        public bool Verify(string password, string hash)
        {
            if (Interlocked.Exchange(ref _holdNext, 0) == 1)
            {
                _reached.TrySetResult();
                Assert.True(_gate.Wait(TimeSpan.FromSeconds(30)), "The held password check was never released.");
            }

            return _inner.Verify(password, hash);
        }
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        private readonly ConcurrentQueue<EmailMessage> _sent = new();

        public IEnumerable<EmailMessage> Sent => _sent;

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            _sent.Enqueue(message);
            return Task.CompletedTask;
        }
    }

    /// <summary>Takes "address" or "address|google id" as proof of both.</summary>
    private sealed class TrustingGoogleValidator : IGoogleTokenValidator
    {
        public Task<GoogleIdentity?> ValidateAsync(string idToken, CancellationToken ct)
        {
            var parts = idToken.Split('|');
            var subject = parts.Length > 1 ? parts[1] : "sub-" + parts[0];
            return Task.FromResult<GoogleIdentity?>(new GoogleIdentity(subject, parts[0], true, "Google Name"));
        }
    }
}

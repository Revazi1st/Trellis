#if (IncludeUI)
using System.Net;
using System.Text.Json;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.Api.Contracts.Common;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The typed client for what a signed-in user does to their own account: the password, step-up, the sessions and
/// two-factor sign-in. Every call carries the bearer (each endpoint acts on the caller) and none an
/// <c>Idempotency-Key</c>: the API stores a keyed request's answer to replay it, and several of these answers are a
/// token pair or recovery codes. A refused change keeps the API's field errors, which the form shows under their
/// inputs. No password, code or token value reaches an assertion's message.
/// </summary>
public sealed class AccountApiClientTests
{
    private const string ChangePasswordPath = "/api/v1/auth/change-password";

    /// <summary>
    /// Each member of the client: the request it sends (method, path) and the members of its body, none when it sends
    /// none. The answers are the shapes the API writes for a success.
    /// </summary>
    public static TheoryData<string, string, string, string> Members() => new()
    {
        { nameof(IAccountApiClient.GetStepUpAsync), "GET", "/api/v1/auth/step-up", "" },
        { nameof(IAccountApiClient.ReauthenticateAsync), "POST", "/api/v1/auth/reauthenticate", "password,twoFactorCode,recoveryCode" },
        { nameof(IAccountApiClient.RevokeSessionsAsync), "POST", "/api/v1/auth/revoke-all", "" },
        { nameof(IAccountApiClient.GetTwoFactorAsync), "GET", "/api/v1/auth/two-factor", "" },
        { nameof(IAccountApiClient.SetUpTwoFactorAsync), "POST", "/api/v1/auth/two-factor/setup", "" },
        { nameof(IAccountApiClient.ConfirmTwoFactorAsync), "POST", "/api/v1/auth/two-factor/confirm", "code,password" },
        { nameof(IAccountApiClient.RegenerateRecoveryCodesAsync), "POST", "/api/v1/auth/two-factor/recovery-codes", "password" },
        { nameof(IAccountApiClient.DisableTwoFactorAsync), "POST", "/api/v1/auth/two-factor/disable", "" },
    };

    [Fact]
    public async Task Changing_the_password_sends_the_bearer_and_no_idempotency_key()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var ui = new UiHarness();
        string access = TestJwt.ExpiringAt(ui.Clock.GetUtcNow().AddMinutes(15));
        await ui.Tokens.SetTokensAsync(access, "refresh-1");
        ui.Api.Always(_ => Responses.Json(new TokenResponse(TestJwt.ExpiringAt(ui.Clock.GetUtcNow().AddMinutes(15), subject: "user-1"), "refresh-2", 900)));

        ApiResult<TokenResponse> result = await ui.AccountApi.ChangePasswordAsync(new ChangePasswordRequest("the-current-one", "the-new-one"), ct);

        result.IsSuccess.ShouldBeTrue("a 200 with a token pair is the change that worked");
        (result.Value?.RefreshToken == "refresh-2").ShouldBeTrue("the client hands back the new pair the API answered");
        RecordedRequest request = ui.Api.Requests.ShouldHaveSingleItem("one request, and no refresh: the access token is valid");
        request.Method.ShouldBe("POST");
        request.Path.ShouldBe(ChangePasswordPath);
        (request.Authorization == $"Bearer {access}").ShouldBeTrue("the request carries the signed-in user's access token as its bearer");
        request.IdempotencyKey.ShouldBeNull("a request whose answer is a token pair sends no Idempotency-Key: the API would store the pair to replay it");
        using JsonDocument body = JsonDocument.Parse(request.Body.ShouldNotBeNull("the request has a body"));
        body.RootElement.EnumerateObject().Select(static property => property.Name).ShouldBe(["currentPassword", "newPassword"],
            "the body is the contract's two fields, and never the form's confirmation");
        (body.RootElement.GetProperty("currentPassword").GetString() == "the-current-one").ShouldBeTrue("the current password is sent as typed");
        (body.RootElement.GetProperty("newPassword").GetString() == "the-new-one").ShouldBeTrue("the new password is sent as typed");
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task Every_member_sends_the_bearer_and_no_idempotency_key(string member, string method, string path, string bodyMembers)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var ui = new UiHarness();
        string access = TestJwt.ExpiringAt(ui.Clock.GetUtcNow().AddMinutes(15));
        await ui.Tokens.SetTokensAsync(access, "refresh-1");
        string pair = TestJwt.ExpiringAt(ui.Clock.GetUtcNow().AddMinutes(15));
        ui.Api.Always(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/auth/step-up" => Responses.Json(new StepUpStatusResponse(true, true, 600, ["password"])),
            "/api/v1/auth/reauthenticate" => Responses.Json(new TokenResponse(pair, "refresh-2", 900)),
            "/api/v1/auth/two-factor" => Responses.Json(new TwoFactorStatusResponse(false, 0, false)),
            "/api/v1/auth/two-factor/setup" => Responses.Json(new TwoFactorSetupResponse("ABCDEFGHIJKLMNOP", "otpauth://totp/Trellis:someone?issuer=Trellis")),
            "/api/v1/auth/two-factor/confirm" => Responses.Json(new TwoFactorEnabledResponse(new TokenResponse(pair, "refresh-2", 900), ["CODE-ONE", "CODE-TWO"])),
            "/api/v1/auth/two-factor/recovery-codes" => Responses.Json(new RecoveryCodesResponse(["CODE-ONE", "CODE-TWO"])),
            _ => Responses.Status(HttpStatusCode.NoContent),
        });

        bool succeeded = member switch
        {
            nameof(IAccountApiClient.GetStepUpAsync) => (await ui.AccountApi.GetStepUpAsync(ct)).IsSuccess,
            nameof(IAccountApiClient.ReauthenticateAsync) => (await ui.AccountApi.ReauthenticateAsync(new ReauthenticateRequest("the-current-one", "123456"), ct)).IsSuccess,
            nameof(IAccountApiClient.RevokeSessionsAsync) => (await ui.AccountApi.RevokeSessionsAsync(ct)).IsSuccess,
            nameof(IAccountApiClient.GetTwoFactorAsync) => (await ui.AccountApi.GetTwoFactorAsync(ct)).IsSuccess,
            nameof(IAccountApiClient.SetUpTwoFactorAsync) => (await ui.AccountApi.SetUpTwoFactorAsync(ct)).IsSuccess,
            nameof(IAccountApiClient.ConfirmTwoFactorAsync) => (await ui.AccountApi.ConfirmTwoFactorAsync(new ConfirmTwoFactorRequest("123456", "the-current-one"), ct)).IsSuccess,
            nameof(IAccountApiClient.RegenerateRecoveryCodesAsync) => (await ui.AccountApi.RegenerateRecoveryCodesAsync(new RegenerateRecoveryCodesRequest("the-current-one"), ct)).IsSuccess,
            nameof(IAccountApiClient.DisableTwoFactorAsync) => (await ui.AccountApi.DisableTwoFactorAsync(ct)).IsSuccess,
            _ => throw new ArgumentOutOfRangeException(nameof(member), member, "no call for this member"),
        };

        succeeded.ShouldBeTrue($"{member}: the API's success is the client's");
        RecordedRequest request = ui.Api.Requests.ShouldHaveSingleItem($"{member}: one request, and no refresh: the access token is valid");
        (request.Method, request.Path).ShouldBe((method, path), $"{member} sends its own operation");
        (request.Authorization == $"Bearer {access}").ShouldBeTrue($"{member}: the request carries the signed-in user's access token as its bearer");
        request.IdempotencyKey.ShouldBeNull($"{member}: no Idempotency-Key, so the API stores no answer to replay");
        if (bodyMembers.Length == 0)
        {
            string.IsNullOrEmpty(request.Body).ShouldBeTrue($"{member} sends no body");
        }
        else
        {
            using JsonDocument body = JsonDocument.Parse(request.Body.ShouldNotBeNull($"{member} sends a body"));
            body.RootElement.EnumerateObject().Select(static property => property.Name).ShouldBe(bodyMembers.Split(','), $"{member}'s body is the contract's members");
        }
    }

    [Theory]
    [InlineData("currentPassword", "Auth.CurrentPasswordIncorrect", "The current password is incorrect.")]
    [InlineData("newPassword", "Auth.PasswordRejected", "The password must contain an upper-case letter.")]
    public async Task A_refused_change_keeps_each_field_error_for_the_form(string field, string code, string description)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var ui = new UiHarness();
        await ui.Tokens.SetTokensAsync(TestJwt.ExpiringAt(ui.Clock.GetUtcNow().AddMinutes(15)), "refresh-1");
        string problem = JsonSerializer.Serialize(new
        {
            type = $"urn:problem-type:{code}",
            title = "Validation failed",
            status = 400,
            detail = description,
            code,
            errors = new[] { new { field, code, description } },
        });
        ui.Api.Always(_ => Responses.Problem(HttpStatusCode.BadRequest, problem));

        ApiResult<TokenResponse> result = await ui.AccountApi.ChangePasswordAsync(new ChangePasswordRequest("the-current-one", "the-new-one"), ct);

        result.IsSuccess.ShouldBeFalse();
        result.StatusCode.ShouldBe(400);
        result.Problem.ShouldNotBeNull().Code.ShouldBe(code);
        FieldError error = result.Errors.ShouldHaveSingleItem("the API's one field error is kept for the form");
        error.Field.ShouldBe(field, "ServerValidation puts the error under the input of the property this names");
        error.Description.ShouldBe(description);
        ui.Api.Requests.ShouldHaveSingleItem("a refused change is not sent again");
    }
}
#endif

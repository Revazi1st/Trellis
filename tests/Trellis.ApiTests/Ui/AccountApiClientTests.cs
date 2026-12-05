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
/// The typed client for what a signed-in user does to their own account. Its one call changes the password:
/// it carries the bearer (the endpoint acts on the caller) and no <c>Idempotency-Key</c>, because the API stores
/// a keyed request's answer to replay it and this answer is a token pair. A refused change keeps the API's field
/// errors, which the form shows under their inputs. No password or token value reaches an assertion's message.
/// </summary>
public sealed class AccountApiClientTests
{
    private const string ChangePasswordPath = "/api/v1/auth/change-password";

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

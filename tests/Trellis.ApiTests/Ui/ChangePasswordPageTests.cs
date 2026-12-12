#if (IncludeUI)
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.UI.Common.Forms;
using Trellis.UI.Common.Pages;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The change-password page (<c>/account/password</c>) as a signed-in user sees it: one heading, the three
/// password fields each inside its label, a hidden user name for a password manager, one submit button; a
/// signed-out visitor sent to sign-in with the page to return to; the sentence its own return address asks
/// for, shown once and only to a signed-in user; one change at a time, its new pair handed to the session
/// host; when the answer to a change was lost, the sentence that the password may have changed; and the form inside
/// the step-up gate, whose status call is the only request the page makes before a change, and whose prompt comes
/// back when a change is refused for an old sign-in.
/// Rendered by the framework's static <c>HtmlRenderer</c> over the real <c>AddSharedUi</c> graph and a scripted
/// API, a submit sent as <c>EditForm</c> sends a valid one (<see cref="RecordingComponentActivator"/>). No
/// password reaches an assertion's message.
/// </summary>
public sealed partial class ChangePasswordPageTests
{
    private const string Address = "account/password";
    private const string ChangePasswordPath = "/api/v1/auth/change-password";
    private const string StepUpPath = "/api/v1/auth/step-up";

    private const string MayHaveChanged = "Your password may have been changed. If the current one no longer works, sign in with the new one.";

    private const string HandOverFailed = "Your password was changed, but this browser could not be signed in again. Sign out, then sign in with the new password.";

    // A canned problem body, named for the answer: a name that reads as a password makes a code scanner take it for one.
    private const string RefusedAsIncorrect =
        """{"type":"urn:problem-type:Auth.CurrentPasswordIncorrect","title":"Validation failed","status":400,"detail":"The current password is incorrect.","code":"Auth.CurrentPasswordIncorrect","errors":[{"field":"currentPassword","code":"Auth.CurrentPasswordIncorrect","description":"The current password is incorrect."}]}""";

    private const string StepUpRefusal =
        """{"type":"urn:problem-type:Auth.StepUpRequired","title":"Unauthorized","status":401,"detail":"Confirm that it is you: sign in again to continue.","code":"Auth.StepUpRequired"}""";

    private const string NotChanged =
        """{"type":"urn:problem-type:Auth.PasswordChangeFailed","title":"Server failure","status":500,"detail":"The password could not be changed. Try again later.","code":"Auth.PasswordChangeFailed"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_page_is_one_heading_three_labelled_password_fields_and_a_hidden_user_name()
    {
        await using PageHost host = await PageHost.OpenAsync(Address);

        AnswerTheGate(host);
        string html = await host.RenderAsync<ChangePassword>();

        Heading().Matches(html).Select(static match => match.Groups["text"].Value).ShouldBe(["Change password"], "the page has one h1");
        LabelledInput().Matches(html).Select(static match => (match.Groups["text"].Value.Trim(), AttributeOf(match.Groups["input"].Value, "autocomplete")))
            .ShouldBe(
            [
                ("Current password", "current-password"),
                ("New password", "new-password"),
                ("Confirm new password", "new-password"),
            ],
            "three fields, each inside its label, with the autocomplete a password manager reads");
        string[] inputs = [.. Input().Matches(html).Select(static match => match.Value)];
        string[] passwords = [.. inputs.Where(static input => AttributeOf(input, "autocomplete") is "current-password" or "new-password")];
        passwords.Length.ShouldBe(3);
        passwords.Select(static input => AttributeOf(input, "type")).ShouldAllBe(type => type == "password", "a password is never shown as it is typed");
        passwords.ShouldAllBe(input => !input.Contains("maxlength", StringComparison.OrdinalIgnoreCase),
            "no maxlength on a password input: a browser cuts a pasted value to it without saying so");
        string userName = inputs.Where(static input => AttributeOf(input, "autocomplete") == "username")
            .ShouldHaveSingleItem("one user-name input, for a password manager: which account the new password belongs to");
        AttributeOf(userName, "type").ShouldBe("text");
        HasFlag(userName, "hidden").ShouldBeTrue("the user-name input is hidden by its attribute, never by a style");
        HasFlag(userName, "readonly").ShouldBeTrue("the user-name input is read-only");
        Button().Matches(html).Select(static match => (AttributeOf(match.Value, "type"), match.Groups["text"].Value.Trim()))
            .ShouldBe([("submit", "Change password")], "one button, the form's submit");
        host.Api.Requests.Select(static request => request.Path).ShouldBe([StepUpPath], "opening the page asks the API only whether the sign-in is recent enough");
    }

    [Fact]
    public async Task A_signed_out_visitor_is_sent_to_sign_in_with_the_page_to_return_to()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, signedIn: false);

        AnswerTheGate(host);
        _ = await host.RenderAsync<ChangePassword>(); // the markup is not this fact's subject

        host.Navigation.Navigations.ShouldBe(["login?returnUrl=account%2Fpassword"], "a protected page sends a signed-out visitor to sign-in, once");
        host.Api.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("account/password?changed=1", true, "Password changed.")]
    [InlineData("account/password", true, null)]
    [InlineData("account/password?changed=yes", true, null)]
    [InlineData("account/password?changed=1", false, null)]
    public async Task Opened_after_a_change_the_page_says_so_once_and_only_to_a_signed_in_user(string address, bool signedIn, string? said)
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            address, signedIn: signedIn, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        INotificationService notifier = host.Services.GetRequiredService<INotificationService>();

        AnswerTheGate(host);
        _ = await host.RenderAsync<ChangePassword>(); // the markup is not this fact's subject

        // After a hand-over the document has just loaded: the layout's live region must be in the page before the
        // sentence enters it, so nothing is said while the page first renders.
        notifier.Current.ShouldBeNull($"{address}: nothing is said while the page first renders");
        // What an interactive renderer calls once the browser has applied the render; the static renderer never does.
        await AfterRenderAsync(host, components);

        Notification? shown = notifier.Current;
        if (said is null)
        {
            shown.ShouldBeNull($"{address}, {(signedIn ? "signed in" : "signed out")}: nothing is announced");
        }
        else
        {
            shown.ShouldNotBeNull($"{address}, signed in: the page says the change worked").Message.ShouldBe(said);
        }

        if (!signedIn)
        {
            host.Navigation.Navigations.ShouldBe(["login?returnUrl=account%2Fpassword%3Fchanged%3D1"], "signed out, the page only sends the visitor to sign-in");
        }

        notifier.Dismiss();
        await AfterRenderAsync(host, components);
        notifier.Current.ShouldBeNull($"{address}: a later render says nothing again");
    }

    [Fact]
    public async Task A_second_submit_while_the_change_is_at_the_API_changes_once_and_hands_the_new_pair_to_the_session_host()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            Address, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        var hold = new Hold();
        host.Api.Respond = async (_, cancellationToken) =>
        {
            await hold.WaitAsync(cancellationToken);
            return Responses.Json(new TokenResponse(access, "refresh-2", 900));
        };
        AnswerTheGate(host);
        _ = await host.RenderAsync<ChangePassword>(); // the markup is not this fact's subject
        EditForm form = components.Created.OfType<EditForm>().ShouldHaveSingleItem("the page has one form");

        Task first = host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Task second = host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        hold.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        host.Api.CountTo(ChangePasswordPath).ShouldBe(1, "a submit while the change is at the API sends no second change");
        host.Navigation.Navigations.ShouldBe(["account/password?changed=1"], "the session host takes the user back to the page, which then says so");
        (await host.Services.GetRequiredService<ITokenStore>().GetRefreshTokenAsync() == "refresh-2").ShouldBeTrue(
            "the new pair went to the session host, which in a process that holds its own tokens stores it");
    }

    [Theory]
    [InlineData("no answer", true)]
    [InlineData("a 500", true)]
    [InlineData("a 400 at the current password", false)]
    public async Task A_change_whose_answer_was_lost_says_the_password_may_have_been_changed(string answer, bool mayHaveChanged)
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            Address, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        host.Api.Respond = answer switch
        {
            "no answer" => static (_, _) => throw new HttpRequestException("planted: the connection dropped before the answer arrived"),
            "a 500" => static (_, _) => Task.FromResult(Responses.Problem(HttpStatusCode.InternalServerError, NotChanged)),
            _ => static (_, _) => Task.FromResult(Responses.Problem(HttpStatusCode.BadRequest, RefusedAsIncorrect)),
        };
        AnswerTheGate(host);
        _ = await host.RenderAsync<ChangePassword>(); // the markup before the submit is not this fact's subject
        EditForm form = components.Created.OfType<EditForm>().ShouldHaveSingleItem("the page has one form");

        await host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());

        string html = await host.CurrentHtmlAsync();
        host.Api.CountTo(ChangePasswordPath).ShouldBe(1);
        host.Navigation.Navigations.ShouldBeEmpty($"{answer}: a change that did not answer a pair stays on the page");
        Alert().Matches(html).ShouldHaveSingleItem($"{answer}: one alert says what failed");
        // Inside the alert itself: only what the alert holds is announced.
        string alert = AlertText().Matches(html).ShouldHaveSingleItem().Groups["text"].Value;
        alert.Contains(MayHaveChanged, StringComparison.Ordinal).ShouldBe(mayHaveChanged, mayHaveChanged
            ? $"{answer}: the change may stand although the page never heard so, so the alert says how to find out: {alert}"
            : $"{answer}: the API refused the change, so nothing changed and the alert says nothing of the kind: {alert}");
        (html.Split(MayHaveChanged, StringSplitOptions.None).Length - 1).ShouldBe(
            mayHaveChanged ? 1 : 0, $"{answer}: the sentence is in the alert and nowhere else on the page");
        if (!mayHaveChanged)
        {
            LabelledInput().Matches(html)
                .Single(static match => AttributeOf(match.Groups["input"].Value, "autocomplete") == "current-password").Value
                .ShouldContain("The current password is incorrect.", Case.Sensitive, "the API's field error sits under its own input");
        }
    }

    /// <summary>
    /// A host that holds its own tokens (the default session host) navigates in place, so the page stays the same
    /// component: the first change reaches the flagged address, the second is made on it and is told by the new
    /// pair's auth state alone. Each says "Password changed." and frees the button; a page left at "Changing…"
    /// would hold its user for good.
    /// </summary>
    [Fact]
    public async Task In_a_host_that_navigates_in_place_each_change_says_so_and_frees_the_button()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            Address, navigatesInPlace: true, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        INotificationService notifier = host.Services.GetRequiredService<INotificationService>();
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        host.Api.Respond = (_, _) => Task.FromResult(Responses.Json(new TokenResponse(access, "refresh-2", 900)));
        AnswerTheGate(host);
        _ = await host.RenderAsync<ChangePassword>(); // the markup before the submit is not this fact's subject
        await AfterRenderAsync(host, components);
        notifier.Current.ShouldBeNull("nothing is said before a change");
        EditForm form = components.Created.OfType<EditForm>().ShouldHaveSingleItem("the page has one form");

        for (int change = 1; change <= 2; change++)
        {
            await host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
            await AfterRenderAsync(host, components);

            notifier.Current.ShouldNotBeNull($"change {change}: the page says the change worked").Message.ShouldBe("Password changed.");
            Match button = Button().Matches(await host.CurrentHtmlAsync()).ShouldHaveSingleItem();
            button.Groups["text"].Value.Trim().ShouldBe("Change password", $"change {change}: the button reads as before a change");
            HasFlag(button.Value, "disabled").ShouldBeFalse($"change {change}: the button is free again: {button.Value}");
            notifier.Dismiss();
        }

        host.Api.CountTo(ChangePasswordPath).ShouldBe(2);
        host.Navigation.Navigations.ShouldBe(["account/password?changed=1", "account/password?changed=1"], "each change comes back to the page with its flag");
    }

    /// <summary>
    /// The API changed the password and the hand-over of the new pair then failed (the browser never answered, its
    /// script failed, the circuit went offline): the page says the change stood and how to sign in, empties the
    /// form and frees the button. A press that sent the old password again would be told it is wrong and cost a
    /// lockout strike, so the emptied form refuses it before the API is asked.
    /// </summary>
    [Theory]
    [InlineData("the browser did not answer")]
    [InlineData("the script failed")]
    [InlineData("the circuit is offline")]
    public async Task A_hand_over_that_fails_after_the_change_says_the_password_was_changed_and_frees_the_button(string failure)
    {
        var components = new RecordingComponentActivator();
        var sessionHost = new FailingSessionHost(failure switch
        {
            "the browser did not answer" => new TimeoutException("planted: the browser did not answer the last step of the sign-in"),
            "the script failed" => new JSException("planted: the session form's script did not load"),
            _ => new InvalidOperationException("planted: the circuit's connection is offline"),
        });
        await using PageHost host = await PageHost.OpenAsync(Address, configureServices: services =>
        {
            services.AddSingleton<IComponentActivator>(components);
            services.AddScoped<ISessionHost>(_ => sessionHost);
        });
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        host.Api.Respond = (_, _) => Task.FromResult(Responses.Json(new TokenResponse(access, "refresh-2", 900)));
        AnswerTheGate(host);
        _ = await host.RenderAsync<ChangePassword>(); // the markup before the submit is not this fact's subject
        EditForm form = components.Created.OfType<EditForm>().ShouldHaveSingleItem("the page has one form");
        ChangePasswordForm typed = form.Model.ShouldBeOfType<ChangePasswordForm>();
        typed.CurrentPassword = "an old one";
        typed.NewPassword = typed.ConfirmNewPassword = "a new one";
        EditContext checks = form.EditContext.ShouldNotBeNull();
        (await ValidAsync(host, checks)).ShouldBeTrue($"{failure}: what was typed passes the form's own checks, so the press is sent");

        await host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());

        string html = await host.CurrentHtmlAsync();
        sessionHost.Started.ShouldBe(1, $"{failure}: the page handed the new pair over once");
        AlertText().Matches(html).Select(static match => match.Groups["text"].Value).ShouldHaveSingleItem($"{failure}: one alert")
            .ShouldBe(HandOverFailed, $"{failure}: the alert says the change stood and how to sign in");
        string button = Button().Matches(html).ShouldHaveSingleItem().Value;
        HasFlag(button, "disabled").ShouldBeFalse($"{failure}: the button is free again: {button}");
        typed.CurrentPassword.ShouldBeEmpty($"{failure}: the form no longer holds the old password");
        (await ValidAsync(host, checks)).ShouldBeFalse($"{failure}: the emptied form refuses a press, so the old password is not sent again");
        host.Api.CountTo(ChangePasswordPath).ShouldBe(1, $"{failure}: one change was sent and no other");
        await AfterRenderAsync(host, components);
        host.Services.GetRequiredService<INotificationService>().Current.ShouldBeNull($"{failure}: no success is announced for a hand-over that failed");
        sessionHost.Ended.ShouldBe(0, $"{failure}: the page ends no session; the old one normally dies at its next refresh");
    }

    /// <summary>
    /// The sign-in grew old between the gate's check and the press: the API refuses the change with
    /// <c>Auth.StepUpRequired</c>, and the page brings the gate's prompt back in place of the form, with no alert of
    /// its own and the button free for when the form returns.
    /// </summary>
    [Fact]
    public async Task A_change_refused_for_an_old_sign_in_brings_the_prompt_back()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            Address, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        host.Api.Respond = static (_, _) => Task.FromResult(Responses.Problem(HttpStatusCode.Unauthorized, StepUpRefusal));
        AnswerTheGate(host);
        _ = await host.RenderAsync<ChangePassword>(); // the form before the submit is not this fact's subject
        EditForm form = components.Created.OfType<EditForm>().ShouldHaveSingleItem("the page has one form");

        await host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());

        string html = await host.CurrentHtmlAsync();
        host.Api.CountTo(ChangePasswordPath).ShouldBe(1);
        WebUtility.HtmlDecode(html).ShouldContain("Confirm it's you", Case.Sensitive, "the gate's prompt is back");
        LabelledInput().Matches(html).Select(static match => AttributeOf(match.Groups["input"].Value, "autocomplete"))
            .ShouldBe(["current-password"], "the prompt asks for the password alone, and the change's three fields are gone");
        host.Navigation.Navigations.ShouldBeEmpty("the page stays where it is");
    }

    /// <summary>
    /// The gate around the form asks the step-up status first: every fact answers it with a recent sign-in, password
    /// only, and leaves every other request to the answer the fact set before.
    /// </summary>
    private static void AnswerTheGate(PageHost host)
    {
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> rest = host.Api.Respond;
        host.Api.Respond = (request, cancellationToken) => string.Equals(request.RequestUri!.AbsolutePath, StepUpPath, StringComparison.Ordinal)
            ? Task.FromResult(Responses.Json(new StepUpStatusResponse(true, true, 600, ["password"])))
            : rest(request, cancellationToken);
    }

    /// <summary>
    /// What an interactive renderer does once the browser has applied a render of the page: it calls the page's
    /// after-render step. The static renderer the facts use never does, so a fact calls it where a browser would.
    /// </summary>
    private static Task AfterRenderAsync(PageHost host, RecordingComponentActivator components)
        => host.InvokeAsync(() => ((IHandleAfterRender)components.Created.OfType<ChangePassword>().Single()).OnAfterRenderAsync());

    /// <summary>What a press asks first: the form's own checks, run where a component's state may change.</summary>
    private static async Task<bool> ValidAsync(PageHost host, EditContext checks)
    {
        bool valid = false;
        await host.InvokeAsync(() =>
        {
            valid = checks.Validate();
            return Task.CompletedTask;
        });
        return valid;
    }

    /// <summary>The value of <paramref name="name"/> in a start tag; null when the tag has no such attribute with a value.</summary>
    private static string? AttributeOf(string tag, string name)
        => Regex.Match(tag, string.Concat(@"\s", Regex.Escape(name), "=\"(?<value>[^\"]*)\""), RegexOptions.None, TimeSpan.FromSeconds(1)) is { Success: true } match
            ? match.Groups["value"].Value
            : null;

    /// <summary>True when the start tag carries the attribute <paramref name="name"/> with no value (a flag such as <c>hidden</c>).</summary>
    private static bool HasFlag(string tag, string name)
        => Regex.IsMatch(tag, string.Concat(@"\s", Regex.Escape(name), @"(?=[\s/>])"), RegexOptions.None, TimeSpan.FromSeconds(1));

    [GeneratedRegex(@"<h1\b[^>]*>(?<text>.*?)</h1>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Heading();

    /// <summary>A label's own text and the input that follows it inside the label.</summary>
    [GeneratedRegex(@"<label\b[^>]*>(?<text>[^<]*)(?<input><input\b[^>]*>).*?</label>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LabelledInput();

    [GeneratedRegex(@"<input\b[^>]*>", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Input();

    [GeneratedRegex(@"<button\b[^>]*>(?<text>.*?)</button>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Button();

    [GeneratedRegex(@"<p class=""error"" role=""alert"">", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Alert();

    /// <summary>The text of the form's alert: what a screen reader announces.</summary>
    [GeneratedRegex(@"<p class=""error"" role=""alert"">(?<text>.*?)</p>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AlertText();

    /// <summary>A session host whose hand-over fails with <paramref name="failure"/>, as the web host's can after the API answered.</summary>
    private sealed class FailingSessionHost(Exception failure) : ISessionHost
    {
        public int Started { get; private set; }

        public int Ended { get; private set; }

        public Task StartSessionAsync(string accessToken, string refreshToken, string? returnUrl, CancellationToken cancellationToken = default)
        {
            Started++;
            return Task.FromException(failure);
        }

        public Task EndSessionAsync(CancellationToken cancellationToken = default)
        {
            Ended++;
            return Task.CompletedTask;
        }
    }
}
#endif

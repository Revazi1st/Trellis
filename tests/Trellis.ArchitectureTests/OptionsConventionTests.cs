using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using Trellis.Application;
using Trellis.Application.Abstractions;
using Trellis.Infrastructure;
using Trellis.Infrastructure.Email;
using Trellis.Persistence;
using Trellis.ServiceDefaults;
using Xunit;

namespace Trellis.ArchitectureTests;

/// <summary>
/// The options rule (.claude/rules/persistence.md, infrastructure.md): every configuration-bound
/// <c>*Options</c> type states its limits as DataAnnotations next to the property, and the host that
/// uses it checks them at boot — never a <c>Get&lt;T&gt;() ?? new T()</c> that turns a typo into
/// silently-defaulted behaviour (a zero sweep interval that hot-loops, an empty signing key).
/// </summary>
public sealed partial class OptionsConventionTests
{
    private const string SigningKey = "architecture-tests-signing-key-0123456789abcdef";

    /// <summary>A protection key of 40 characters, built at run time: no literal here reads as a key.</summary>
    private static readonly string SecondFactorKey = string.Concat("architecture-tests-second-factor-", new string('k', 7));

    /// <summary>
    /// The files under <c>src/</c> and <c>tools/</c> that may state a limit with <c>RangeAttribute</c> and a type
    /// argument, keyed by repository-relative path, each with its reason. Empty on purpose: that attribute converts
    /// its bounds on its first use without a lock, and a <see cref="TimeSpan"/> limit is <c>TimeSpanRange</c>.
    /// </summary>
    private static readonly Dictionary<string, string> TypedRangeAllowlist = new(StringComparer.Ordinal);

    private static readonly Assembly[] OptionsAssemblies =
    [
        Architecture.SharedKernelAssembly,
        Architecture.ApplicationAssembly,
        Architecture.InfrastructureAssembly,
        Architecture.PersistenceAssembly,
        Architecture.ApiAssembly,
        typeof(Api.Common.DependencyInjection).Assembly,
    ];

    /// <summary>The configuration-bound options types of the inner rings and the API host.</summary>
    public static TheoryData<Type> OptionsTypes() => [.. DiscoverOptionsTypes()];

    [Fact]
    public void The_scan_finds_the_options_types_it_is_meant_to_police()
        => DiscoverOptionsTypes().Select(static type => type.Name).ShouldContain("RetentionOptions", StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(OptionsTypes))]
    public void Every_options_type_declares_its_limits_as_validation_attributes(Type optionsType)
        => optionsType.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Any(static property => property.GetCustomAttributes<ValidationAttribute>(inherit: true).Any())
            .ShouldBeTrue($"{optionsType.FullName} has no ValidationAttribute: put [Required]/[Range]/... next to the properties it binds");

    [Fact]
    public async Task The_api_host_registers_a_validator_for_every_options_type()
    {
        await using BuiltHost host = BuiltHost.Of(typeof(Program).Assembly, ValidArguments());

        DiscoverOptionsTypes()
            .Where(optionsType => !host.Services.GetServices(typeof(IValidateOptions<>).MakeGenericType(optionsType)).Any())
            .Select(static optionsType => optionsType.FullName)
            .ShouldBeEmpty("the API host binds these without validating them: add ValidateDataAnnotations() (and ValidateOnStart() in the host), "
                           + "or, for a section read only while a setting selects it, a validator of its own (see ValidatedOnlyWhenSelected)");
    }

    /// <summary>
    /// The exception to "bind with <c>ValidateDataAnnotations()</c>": a section the host reads only while a
    /// setting selects it. <c>ValidateDataAnnotations()</c> would demand the SMTP relay from a deployment that
    /// keeps the logging stand-in, so <see cref="SmtpOptions"/> has its own <c>IValidateOptions</c>, which
    /// applies the same annotations only while <c>Email:Provider</c> is <c>Smtp</c>. The rows below prove both
    /// halves at boot: a bad relay stops the API while selected, and is ignored otherwise.
    /// </summary>
    [Fact]
    public async Task A_section_read_only_when_selected_is_validated_by_its_own_validator_not_by_data_annotations()
    {
        await using BuiltHost host = BuiltHost.Of(typeof(Program).Assembly, ValidArguments());

        object[] validators = [.. host.Services.GetServices<IValidateOptions<SmtpOptions>>()];

        validators.ShouldNotBeEmpty("Email:Smtp is still checked, by its own validator, while Email:Provider is Smtp");
        validators.ShouldNotContain(
            static validator => validator is DataAnnotationValidateOptions<SmtpOptions>,
            "ValidateDataAnnotations() would check Email:Smtp whatever the provider; the relay's validator applies the annotations itself");
    }

    /// <summary>With <c>Email:Provider=Smtp</c>, each relay mistake stops the API at boot and the message says what to fix.</summary>
    [Theory]
    [InlineData("Email:Smtp:Host is required when Email:Provider is Smtp.", new[] { "--Email:Smtp:Host=" })]
    [InlineData("Email:Smtp:FromAddress is required when Email:Provider is Smtp.", new[] { "--Email:Smtp:FromAddress=" })]
    [InlineData("Email:Smtp:Port must be between 1 and 65535.", new[] { "--Email:Smtp:Port=0" })]
    [InlineData("Email:Smtp:Port 465 is implicit TLS", new[] { "--Email:Smtp:Port=465" })]
    [InlineData("Email:Smtp:FromAddress is not an e-mail address", new[] { "--Email:Smtp:FromAddress=billing" })]
    [InlineData("Email:Smtp:UserName and Email:Smtp:Password go together", new[] { "--Email:Smtp:UserName=relay" })]
    [InlineData("Email:Smtp:UseStartTls=false would send the relay credentials in clear",
        new[] { "--Email:Smtp:UseStartTls=false", "--Email:Smtp:UserName=relay", "--Email:Smtp:Password=not-a-secret" })]
    public async Task An_invalid_relay_stops_the_api_at_boot_while_Smtp_is_selected(string expected, string[] settings)
    {
        await using BuiltHost host = BuiltHost.Of(typeof(Program).Assembly, [.. SmtpArguments(), .. settings]);

        OptionsValidationException exception = Should.Throw<OptionsValidationException>(
            () => host.Services.GetRequiredService<IStartupValidator>().Validate());

        exception.Message.ShouldContain(expected);
    }

    [Fact]
    public async Task A_valid_relay_passes_boot_while_Smtp_is_selected()
    {
        await using BuiltHost host = BuiltHost.Of(typeof(Program).Assembly, SmtpArguments());

        Should.NotThrow(() => host.Services.GetRequiredService<IStartupValidator>().Validate());
    }

    [Theory]
    [InlineData("Logging")]
    [InlineData("None")]
    public async Task The_relay_is_not_checked_while_another_provider_is_selected(string provider)
    {
        await using BuiltHost host = BuiltHost.Of(
            typeof(Program).Assembly,
            [.. ValidArguments(), $"--Email:Provider={provider}", "--Email:Smtp:Host=", "--Email:Smtp:Port=465"]);

        Should.NotThrow(() => host.Services.GetRequiredService<IStartupValidator>().Validate());
    }

    [Fact]
    public async Task The_api_host_passes_its_boot_validation_with_valid_configuration()
    {
        await using BuiltHost host = BuiltHost.Of(typeof(Program).Assembly, ValidArguments());

        Should.NotThrow(() => host.Services.GetRequiredService<IStartupValidator>().Validate());
    }

    /// <summary>
    /// One out-of-range key on the API's command line stops the boot, and the message names it. The
    /// per-property limits are DataAnnotations; a cross-field rule (registered next to the binding) states
    /// its own message, passed as <paramref name="expected"/> when it is more than the key.
    /// </summary>
    [Theory]
    [InlineData("Retention", "SweepInterval", "00:00:00")]
    [InlineData("Retention", "SweepInterval", "-00:00:01")]
    [InlineData("Retention", "InitialDelay", "-00:00:01")]
    [InlineData("Retention", "ProcessedOutboxAge", "00:00:00")]
    [InlineData("Retention", "DeadLetteredOutboxAge", "-1.00:00:00")]
    [InlineData("Retention", "IdempotencyKeyAge", "00:00:00")]
    [InlineData("Retention", "DeadRefreshTokenAge", "00:00:01")]
    [InlineData("Outbox", "BatchSize", "0")]
    [InlineData("Outbox", "PollInterval", "00:00:00")]
    // In range on its own (1 s .. 1 day) but below the default BaseRetryDelay of 30 s: only the cross-field rule rejects it.
    [InlineData("Outbox", "MaxRetryDelay", "00:00:10", "Outbox:MaxRetryDelay must be >= Outbox:BaseRetryDelay")]
    [InlineData("Telemetry", "SlowUseCaseThreshold", "00:00:00")]
    [InlineData("Telemetry", "SlowUseCaseThreshold", "1.00:00:00")]
    [InlineData("Authentication", "StepUpMinutes", "0")]
    [InlineData("Authentication", "StepUpMinutes", "1441")]
    // A protection key of 31 characters: only the rule beside the binding refuses it.
    [InlineData("Authentication:SecondFactor", "ProtectionKeys:0", "0123456789012345678901234567890",
        "Authentication:SecondFactor:ProtectionKeys: every key must be 32 characters or more.")]
    [InlineData("Authentication:SecondFactor", "Issuer", "Trellis:Accounts", "Authentication:SecondFactor:Issuer must not contain a colon.")]
    // Role names are case-sensitive: the catalogue's role is Administrator.
    [InlineData("Authentication:SecondFactor", "RequiredForRoles:0", "administrator",
        "Authentication:SecondFactor:RequiredForRoles names a role that is not in the role catalogue")]
    public async Task An_out_of_range_setting_stops_the_api_at_boot_naming_the_key(string section, string key, string value, string? expected = null)
    {
        await using BuiltHost host = BuiltHost.Of(typeof(Program).Assembly, [.. ValidArguments(), $"--{section}:{key}={value}"]);

        OptionsValidationException exception = Should.Throw<OptionsValidationException>(
            () => host.Services.GetRequiredService<IStartupValidator>().Validate());

        exception.Message.ShouldContain(expected ?? $"{section}:{key}");
    }

    /// <summary>
    /// The protection key of the second factor is required: an API with none refuses to boot, naming the key, as it does
    /// without a signing key (a host that could enrol would otherwise have nothing to protect the secrets with).
    /// </summary>
    [Fact]
    public async Task An_api_without_a_second_factor_protection_key_stops_at_boot_naming_the_key()
    {
        string[] withoutTheKey = [.. ValidArguments().Where(static argument => !argument.StartsWith("--Authentication:SecondFactor:", StringComparison.Ordinal))];
        await using BuiltHost host = BuiltHost.Of(typeof(Program).Assembly, withoutTheKey);

        OptionsValidationException exception = Should.Throw<OptionsValidationException>(
            () => host.Services.GetRequiredService<IStartupValidator>().Validate());

        exception.Message.ShouldContain("Authentication:SecondFactor:ProtectionKeys needs at least one key.");
    }

    /// <summary>The control of the role row above: a role of the catalogue, spelled as it is there, boots.</summary>
    [Fact]
    public async Task A_role_of_the_catalogue_may_require_a_second_factor()
    {
        await using BuiltHost host = BuiltHost.Of(
            typeof(Program).Assembly, [.. ValidArguments(), "--Authentication:SecondFactor:RequiredForRoles:0=Administrator"]);

        Should.NotThrow(() => host.Services.GetRequiredService<IStartupValidator>().Validate());
    }

    /// <summary>
    /// What every host must be able to construct (spec 9.6.4): the migration job, which the AppHost starts in Development,
    /// validates its whole container when it is built, and it binds no authentication section of its own beyond the
    /// placeholder signing key. So a service <c>IdentityService</c> takes must be registered where <c>IdentityService</c> is
    /// (<c>AddPersistence</c>), never by a call only the API makes (<c>AddSecondFactor</c>). The job's three calls, with its
    /// stand-in for the caller and an empty configuration, are built here with <c>ValidateOnBuild</c> and
    /// <c>ValidateScopes</c>, as the Development host builds them; the fact beside it holds the job's <c>Program.cs</c> to
    /// exactly those calls. (The job's real <c>Program</c> is not built here: a reference to it would put its
    /// <c>appsettings.json</c> in place of the API's in this project's output, which every boot row above reads.)
    /// </summary>
    [Fact]
    public async Task The_migration_job_builds_its_container_in_Development_with_no_authentication_setting()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [$"ConnectionStrings:{ServiceNames.Database}"] = "Host=localhost;Database=architecture_tests",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging();
        services.AddMetrics();
        services.AddApplication();
        services.AddInfrastructure(configuration);
        services.AddSingleton<ICurrentUser, StandInCurrentUser>();
#if (UseMultitenancy)
        services.AddSingleton<ITenantContext, SystemTenantContext>();
#endif
        services.AddPersistence(configuration.GetConnectionString(ServiceNames.Database)!);

        await using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using AsyncServiceScope scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<IIdentityService>().ShouldNotBeNull();
    }

    /// <summary>
    /// The fact above builds the job's registrations as this list names them; this one holds the job to the list: of the
    /// calls that register a ring or a host's services, <c>tools/Trellis.MigrationService/Program.cs</c> makes exactly
    /// these, in this order, and none that only the API makes.
    /// </summary>
    [Fact]
    public void The_migration_job_registers_the_application_the_infrastructure_and_the_persistence_and_nothing_of_the_api()
    {
        string program = File.ReadAllText(Path.Combine(RepositorySource.Root.FullName, "tools", "Trellis.MigrationService", "Program.cs"));

        HostRegistration().Matches(program).Select(static match => match.Groups["name"].Value)
            .ShouldBe(["AddApplication", "AddInfrastructure", "AddPersistence"]);
    }

    /// <summary>
    /// Hosts under <c>tools/</c> are not referenced by this project, so their options are checked in
    /// source: each <c>*Options</c> class declares a validation attribute, and its project binds it with
    /// <c>ValidateDataAnnotations()</c> and <c>ValidateOnStart()</c> in the same registration.
    /// </summary>
    [Fact]
    public void Every_options_type_in_a_tools_host_is_annotated_and_validated_at_boot()
    {
        var violations = new List<string>();
        SourceFile[] files = [.. RepositorySource.CSharpFiles("tools")];

        foreach (SourceFile file in files)
        {
            foreach (Match declaration in OptionsClassDeclaration().Matches(file.Code))
            {
                string name = declaration.Groups["name"].Value;

                if (!ValidationAttributeUsage().IsMatch(file.Code))
                {
                    violations.Add($"{file.RelativePath}: {name} declares no validation attribute");
                }

                int projectEnd = file.RelativePath.IndexOf('/', "tools/".Length);
                string project = projectEnd < 0 ? "tools" : file.RelativePath[..projectEnd];
                bool validatedAtBoot = files
                    .Where(other => other.RelativePath.StartsWith(project + "/", StringComparison.Ordinal))
                    .SelectMany(other => Registrations(other.Code, name))
                    .Any(static registration => registration.Contains(".ValidateDataAnnotations()", StringComparison.Ordinal)
                                                && registration.Contains(".ValidateOnStart()", StringComparison.Ordinal));

                if (!validatedAtBoot)
                {
                    violations.Add($"{file.RelativePath}: {name} is not registered with AddOptions<{name}>()...ValidateDataAnnotations().ValidateOnStart()");
                }
            }
        }

        violations.ShouldBeEmpty();
    }

    /// <summary>
    /// Control for the list the fact above reads by name (a tools host is read as text, its assembly is not loaded):
    /// it knows the attributes an options class here is written with, <c>TimeSpanRange</c> included, which is the
    /// only way left to state a <see cref="TimeSpan"/> limit, and not an attribute that validates nothing.
    /// </summary>
    [Theory]
    [InlineData("[Required]", true)]
    [InlineData("[ Range(1, 50, ErrorMessage = \"Outbox:BatchSize must be between {1} and {2}.\")]", true)]
    [InlineData("[TimeSpanRange(\"00:00:01\", \"01:00:00\")]", true)]
    [InlineData("[Obsolete]", false)]
    [InlineData("[JsonPropertyName(\"range\")]", false)]
    public void The_tools_host_scan_knows_a_validation_attribute_by_its_name(string code, bool known)
        => ValidationAttributeUsage().IsMatch(code).ShouldBe(known);

    /// <summary>
    /// No limit is a <c>RangeAttribute</c> built with a type (<c>[Range(typeof(TimeSpan), "00:00:01", "01:00:00")]</c>):
    /// that constructor keeps the two strings, converts them on the attribute's first use and writes the converted
    /// values back without a lock, and one attribute instance serves every host in the process. Two hosts that
    /// validate the same options type for the first time at once, as parallel test fixtures do, can read a bound
    /// half-converted, and one fails to start with an <see cref="InvalidCastException"/> (dotnet/runtime#1143 and
    /// #110917, which the runtime keeps). The numeric constructors (<c>[Range(1, 50)]</c>) start converted and pass.
    /// Not only options: a form or request model validated on many threads at once meets the same race, so the
    /// scan reads every <c>.cs</c> and <c>.razor</c> file under <c>src/</c> and <c>tools/</c>.
    /// It reads text, so it does not follow the attribute under an alias, a class derived from it that hands the
    /// type on (<c>: base(typeof(TimeSpan), minimum, maximum)</c>), or a type held in a variable: none of those
    /// is a way round the race, only round this scan.
    /// </summary>
    [Fact]
    public void No_limit_is_a_RangeAttribute_built_with_a_type()
    {
        List<SourceFile> scanned =
        [
            .. RepositorySource.CSharpFiles("src", "tools"),
            .. RepositorySource.RazorAndCssFiles("src", "tools").Where(static file => file.RelativePath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)),
        ];

        scanned.ShouldNotBeEmpty("the typed-range scan found no file under src/ or tools/; is the repository root right?");
        SourceScan.StaleEntries(scanned, TypedRangeAllowlist, TypedRangesIn).ShouldBeEmpty();
        SourceScan.Violations(scanned, TypedRangeAllowlist, TypedRangesIn).ShouldBeEmpty(
            "RangeAttribute with a type argument converts its bounds on first use without a lock, so two threads validating at once "
            + "(two hosts starting in one process, as parallel test fixtures do) can throw: "
            + "state a TimeSpan limit with [TimeSpanRange(\"00:00:01\", \"01:00:00\", ErrorMessage = \"Section:Key must be between {1} and {2}.\")] "
            + "(Trellis.SharedKernel.Validation), a number with the int or double constructor; a project that does not see the SharedKernel "
            + "(the UI, ServiceDefaults, Api.Contracts) keeps a copy of that attribute held to the same rows by a test, never a new reference; "
            + "a deliberate exception goes on TypedRangeAllowlist with its reason");
    }

    /// <summary>
    /// Positive control for the typed-range scan, which expects zero hits outside its allowlist: the attribute with a
    /// type is found however it is spelled (short or long name, qualified, constructed, the type named or placed last,
    /// across lines in a Razor <c>@code</c> block);
    /// the numeric constructors and <c>TimeSpanRange</c> are not. Each row is assembled from two literals, so the
    /// control holds the forbidden text whole nowhere, should the scan ever read <c>tests/</c>.
    /// </summary>
    [Theory]
    [InlineData("[Range(type", "of(TimeSpan), \"00:00:01\", \"01:00:00\")]", true)]
    [InlineData("[Range( type", "of( TimeSpan ), \"00:00:01\", \"01:00:00\", ParseLimitsInInvariantCulture = true)]", true)]
    [InlineData("[RangeAttribute(type", "of(decimal), \"0\", \"100\")]", true)]
    [InlineData("[System.ComponentModel.DataAnnotations.Range(type", "of(DateTime), \"2000-01-01\", \"2100-01-01\")]", true)]
    [InlineData("var range = new RangeAttribute(type", "of(TimeSpan), minimum, maximum);", true)]
    [InlineData("[Range(type: type", "of(TimeSpan), minimum: \"00:00:01\", maximum: \"01:00:00\")]", true)]
    [InlineData("[Range(minimum: \"00:00:01\", maximum: \"01:00:00\", type: type", "of(TimeSpan))]", true)]
    [InlineData("@code { [Range(\n        type", "of(decimal), \"0\", \"100\")] public decimal Amount { get; set; } }", true)]
    [InlineData("[Range(1, ", "50, ErrorMessage = \"Outbox:MaxAttempts must be between {1} and {2}.\")]", false)]
    [InlineData("[Range(0d, ", "double.MaxValue)] public decimal Amount { get; init; }", false)]
    [InlineData("[TimeSpanRange(\"00:00:01\", ", "\"01:00:00\", ErrorMessage = \"Outbox:BaseRetryDelay must be between {1} and {2}.\")]", false)]
    [InlineData("var kind = type", "of(RangeAttribute);", false)]
    public void The_typed_range_scan_flags_the_attribute_built_with_a_type_and_not_a_numeric_or_a_TimeSpan_range(string head, string tail, bool flagged)
        => TypedRangesIn(new SourceFile("Planted.cs", head + tail)).Any().ShouldBe(flagged);

    private static IEnumerable<int> TypedRangesIn(SourceFile file) => TypedRange().Matches(file.Code).Select(static match => match.Index);

    /// <summary>Each <c>AddOptions&lt;name&gt;()</c> statement in <paramref name="code"/>, up to its semicolon.</summary>
    private static IEnumerable<string> Registrations(string code, string name)
    {
        string call = $"AddOptions<{name}>()";
        for (int start = code.IndexOf(call, StringComparison.Ordinal); start >= 0; start = code.IndexOf(call, start + call.Length, StringComparison.Ordinal))
        {
            int end = code.IndexOf(';', start);
            yield return end < 0 ? code[start..] : code[start..end];
        }
    }

    private static Type[] DiscoverOptionsTypes()
        => [.. OptionsAssemblies
            .SelectMany(static assembly => assembly.GetTypes())
            .Where(static type => type is { IsClass: true, IsAbstract: false }
                                  && type.Name.EndsWith("Options", StringComparison.Ordinal)
                                  && !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)];

    private static string[] ValidArguments() =>
    [
        "--environment=Production",
        $"--ConnectionStrings:{ServiceNames.Database}=Host=localhost;Database=architecture_tests",
#if (UseRedis)
        $"--ConnectionStrings:{ServiceNames.Cache}=localhost:6379",
#endif
        $"--Authentication:SigningKey={SigningKey}",
        $"--Authentication:SecondFactor:ProtectionKeys:0={SecondFactorKey}",
    ];

    /// <summary>The valid arguments plus a valid relay, selected: a row then breaks one setting.</summary>
    private static string[] SmtpArguments() =>
    [
        .. ValidArguments(),
        "--Email:Provider=Smtp",
        "--Email:Smtp:Host=smtp.example.com",
        "--Email:Smtp:FromAddress=billing@example.com",
    ];

    [GeneratedRegex(@"\.Services\.(?<name>Add(?:Application|Infrastructure|Persistence|OutboundIntegrations|SecondFactor|Passkeys|OutboxProcessing|DataRetention|ApiCommon|ApiAuthentication))\(", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HostRegistration();

    [GeneratedRegex(@"\bclass\s+(?<name>\w+Options)\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OptionsClassDeclaration();

    [GeneratedRegex(@"\[\s*(?:Required|Range|TimeSpanRange|MinLength|MaxLength|StringLength|Length|EmailAddress|Url|RegularExpression|EnumDataType|AllowedValues|DeniedValues)\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ValidationAttributeUsage();

    /// <summary>
    /// <c>Range</c> or <c>RangeAttribute</c> (a word of its own, so <c>TimeSpanRange</c> is not it) opening an argument
    /// list that names a type before it closes: a <c>typeof</c> at the first level of the parentheses, first or not.
    /// </summary>
    [GeneratedRegex(@"\bRange(?:Attribute)?\s*\([^()]*?\btypeof\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TypedRange();

    /// <summary>The migration job's caller: nobody, as its own stand-in says.</summary>
    private sealed class StandInCurrentUser : ICurrentUser
    {
        public Guid? UserId => null;

        public string? UserName => "system";

        public CurrentSession? Session => null;
    }

    /// <summary>
    /// An application's real host — its own <c>Program</c>, its own registrations, its own configuration —
    /// built but never started, the way <c>WebApplicationFactory</c> does it: a host announces itself on
    /// the "Microsoft.Extensions.Hosting" <see cref="DiagnosticListener"/> once its container is built,
    /// and the observer keeps it and aborts <c>Main</c> right there with <see cref="HostAbortedException"/>.
    /// </summary>
    private sealed class BuiltHost : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IAsyncDisposable
    {
        // Listeners are process-wide; only the build this capture started (same async flow) is taken.
        private static readonly AsyncLocal<BuiltHost?> Current = new();

        private readonly List<IDisposable> _subscriptions = [];
        private IHost? _host;

        public IServiceProvider Services => _host!.Services;

        public static BuiltHost Of(Assembly entryAssembly, string[] args)
        {
            MethodInfo entryPoint = entryAssembly.EntryPoint
                ?? throw new InvalidOperationException($"{entryAssembly.GetName().Name} has no entry point.");

            var capture = new BuiltHost();
            Current.Value = capture;
            capture._subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(capture));
            try
            {
                entryPoint.Invoke(null, [args]);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is HostAbortedException)
            {
                // Expected: thrown by OnNext below once the host was built.
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            }
            finally
            {
                Current.Value = null;
                lock (capture._subscriptions)
                {
                    capture._subscriptions.ForEach(static subscription => subscription.Dispose());
                }
            }

            return capture._host is not null
                ? capture
                : throw new InvalidOperationException($"{entryAssembly.GetName().Name}'s Main returned without building a host.");
        }

        public void OnNext(DiagnosticListener value)
        {
            if (string.Equals(value.Name, "Microsoft.Extensions.Hosting", StringComparison.Ordinal))
            {
                lock (_subscriptions)
                {
                    _subscriptions.Add(value.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (Current.Value == this
                && string.Equals(value.Key, "HostBuilt", StringComparison.Ordinal)
                && value.Value is IHost host)
            {
                _host = host;
                throw new HostAbortedException();
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public async ValueTask DisposeAsync()
        {
            if (_host is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else
            {
                _host?.Dispose();
            }
        }
    }
}

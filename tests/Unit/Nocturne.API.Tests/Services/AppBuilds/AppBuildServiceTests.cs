using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nocturne.API.Services.AppBuilds;
using Nocturne.Core.Contracts.AppBuilds;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.AppBuilds;

namespace Nocturne.API.Tests.Services.AppBuilds;

[Trait("Category", "Unit")]
public class AppBuildServiceTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Subject = Guid.NewGuid();
    private static readonly Guid OtherOwner = Guid.NewGuid();

    private readonly FakeGitHub _github = new();
    private readonly InMemoryLinks _links = new();
    private readonly RecordingLogger _log = new();
    private readonly AppBuildInstallState _state;

    public AppBuildServiceTests()
    {
        _state = new AppBuildInstallState(new EphemeralDataProtectionProvider(), new MemoryCache(new MemoryCacheOptions()), TimeProvider.System);
    }

    private AppBuildService CreateService(GitHubBuildAppOptions? options = null)
    {
        var accessor = new Mock<ITenantAccessor>();
        accessor.SetupGet(a => a.TenantId).Returns(Tenant);
        var effective = options ?? _github.Options;
        return new AppBuildService(_links, _github.CreateClient(_log.For<GitHubBuildAppClient>(), effective), _state,
            Options.Create(effective), accessor.Object, _github.Time, _log.For<AppBuildService>());
    }

    private string StateFor(Guid? tenant = null, Guid? subject = null, string target = "aaps") =>
        _state.Protect(tenant ?? Tenant, "alice", subject ?? Subject, target);

    private void Linked(string? repository = FakeGitHub.Repository, params string[] adminRepositories) =>
        _links.Rows["aaps"] = new AppBuildLink("aaps", FakeGitHub.InstallationId, "alice", false, repository,
            adminRepositories.Length > 0 ? adminRepositories : [FakeGitHub.Repository], Subject,
            FakeGitHub.LinkerLogin, FakeGitHub.LinkerId, default, default);

    [Fact]
    public async Task Without_configuration_the_feature_reports_unconfigured_and_every_action_refuses()
    {
        var service = CreateService(new GitHubBuildAppOptions());
        Linked();

        var status = await service.StatusAsync(Subject, default);

        status.Configured.Should().BeFalse();
        status.Targets.Should().ContainSingle(t => t.Id == "aaps");
        status.Links.Should().BeEmpty();

        var refusals = new Func<Task>[]
        {
            () => Task.FromResult(service.BeginLink("aaps", Subject, null)),
            () => service.CompleteLinkAsync("code", FakeGitHub.InstallationId, StateFor(), Subject, default),
            () => service.ListRepositoriesAsync("aaps", default),
            () => service.ChooseRepositoryAsync("aaps", FakeGitHub.Repository, Subject, default),
            () => service.GetSecretKeyAsync("aaps", default),
            () => service.PutSecretAsync("aaps", "KEYSTORE_SET", Sealed(), Subject, default),
            () => service.DispatchAsync("aaps", new DispatchAppBuildRequest(), Subject, default),
            () => service.ListRunsAsync("aaps", default),
            () => service.GetRunAsync("aaps", 77, default),
            () => service.UnlinkAsync("aaps", default),
        };
        foreach (var refusal in refusals)
            await refusal.Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.NotConfigured);
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_private_key_that_does_not_parse_leaves_the_feature_unconfigured_and_logs_why_without_the_key()
    {
        var malformed = new GitHubBuildAppOptions
        {
            Slug = "nocturne-builds",
            ClientId = "Iv23client",
            ClientSecret = "client-secret",
            PrivateKey = "-----BEGIN RSA PRIVATE KEY-----\nTOPSECRETKEYMATERIAL\n-----END RSA PRIVATE KEY-----",
        };
        var service = CreateService(malformed);
        Linked();

        (await service.StatusAsync(Subject, default)).Configured.Should().BeFalse();
        await FluentActions.Awaiting(() => service.DispatchAsync("aaps", new DispatchAppBuildRequest(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.NotConfigured);

        _log.Messages.Should().ContainSingle(m => m.Contains("GitHub:BuildApp:PrivateKey"));
        _log.Messages.Should().NotContain(m => m.Contains("TOPSECRETKEYMATERIAL"));
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public void Begin_link_returns_the_install_url_with_the_state_and_a_private_template_url()
    {
        var start = CreateService().BeginLink("aaps", Subject, "alice");

        start.InstallUrl.Should().StartWith("https://github.com/apps/nocturne-builds/installations/new?state=");
        var state = Uri.UnescapeDataString(start.InstallUrl[(start.InstallUrl.IndexOf("state=", StringComparison.Ordinal) + 6)..]);
        _state.TryRead(state)!.Subject.Should().Be(Subject);
        start.CreateRepositoryUrl.Should().Be(
            "https://github.com/new?template_owner=nightscout&template_name=aaps-builder&owner=%40me&name=my-aaps&visibility=private");
    }

    [Fact]
    public async Task A_callback_links_the_installation_and_the_one_repository_the_user_administers()
    {
        _github.OnUserFlow(FakeGitHub.InstallationId).OnUserRepositories((FakeGitHub.Repository, true), ("bob/shared", false));

        var target = await CreateService().CompleteLinkAsync("code", FakeGitHub.InstallationId, StateFor(), Subject, default);

        target.Should().Be("aaps");
        var link = _links.Rows["aaps"];
        link.InstallationId.Should().Be(FakeGitHub.InstallationId);
        link.AccountLogin.Should().Be("alice");
        link.RepositoryFullName.Should().Be(FakeGitHub.Repository);
        link.AdminRepositories.Should().Equal(FakeGitHub.Repository);
        link.LinkedBySubjectId.Should().Be(Subject);
        link.LinkerGitHubLogin.Should().Be(FakeGitHub.LinkerLogin);
        link.LinkerGitHubId.Should().Be(FakeGitHub.LinkerId);
        _log.Messages.Should().NotContain(m => m.Contains("ghu_") || m.Contains("ghs_") || m.Contains("client-secret"));
        _github.Requests.Single(r => r.Path.StartsWith($"/user/installations/{FakeGitHub.InstallationId}/repositories", StringComparison.Ordinal))
            .Authorization.Should().Be("Bearer ghu_user", "admin rights are the authorizing user's, read with their own token");
        _github.Requests.Should().Contain(r => r.Method == HttpMethod.Delete && r.Path == "/applications/Iv23client/token",
            "the user token is revoked once the installation is confirmed");
    }

    [Fact]
    public async Task A_user_who_sees_the_installation_but_administers_none_of_its_repositories_is_refused()
    {
        _github.OnUserFlow(FakeGitHub.InstallationId).OnUserRepositories((FakeGitHub.Repository, false));

        await FluentActions.Awaiting(() => CreateService().CompleteLinkAsync("code", FakeGitHub.InstallationId, StateFor(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.NoAdminRepository);
        _links.Rows.Should().BeEmpty();
        _github.Requests.Should().Contain(r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task A_callback_for_an_installation_the_user_cannot_reach_is_refused()
    {
        _github.OnUserFlow(9999);

        await FluentActions.Awaiting(() => CreateService().CompleteLinkAsync("code", FakeGitHub.InstallationId, StateFor(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.InstallationNotYours);
        _links.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_callback_with_several_administered_repositories_leaves_the_choice_to_the_linker()
    {
        _github.OnUserFlow(FakeGitHub.InstallationId).OnUserRepositories((FakeGitHub.Repository, true), ("alice/other", true));

        await CreateService().CompleteLinkAsync("code", FakeGitHub.InstallationId, StateFor(), Subject, default);

        _links.Rows["aaps"].RepositoryFullName.Should().BeNull();
        _links.Rows["aaps"].AdminRepositories.Should().Equal(FakeGitHub.Repository, "alice/other");
        (await CreateService().StatusAsync(Subject, default)).Links.Single().State.Should().Be(AppBuildLinkState.RepositoryNotChosen);
    }

    [Theory]
    [InlineData("other-tenant")]
    [InlineData("other-subject")]
    [InlineData("unknown-target")]
    [InlineData("garbage")]
    public async Task A_callback_whose_state_does_not_bind_this_tenant_and_subject_is_refused_before_GitHub(string variant)
    {
        var state = variant switch
        {
            "other-tenant" => StateFor(tenant: Guid.NewGuid()),
            "other-subject" => StateFor(subject: Guid.NewGuid()),
            "unknown-target" => StateFor(target: "trio"),
            _ => "garbage",
        };

        await FluentActions.Awaiting(() => CreateService().CompleteLinkAsync("code", FakeGitHub.InstallationId, state, Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.InvalidState);
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replayed_state_is_refused()
    {
        _github.OnUserFlow(FakeGitHub.InstallationId);
        var state = StateFor();
        await CreateService().CompleteLinkAsync("code", FakeGitHub.InstallationId, state, Subject, default);

        await FluentActions.Awaiting(() => CreateService().CompleteLinkAsync("code-2", FakeGitHub.InstallationId, state, Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.InvalidState);
    }

    [Fact]
    public async Task A_ready_repository_reports_the_allowed_secrets_it_holds_and_who_linked_it()
    {
        Linked();
        _github.OnRepository().OnSecrets("KEYSTORE_SET", "UNRELATED");
        var service = CreateService();

        var link = (await service.StatusAsync(Subject, default)).Links.Single();

        link.State.Should().Be(AppBuildLinkState.Ready);
        link.LinkedByCaller.Should().BeTrue();
        link.Validation!.LinkerIsAdmin.Should().BeTrue();
        link.Validation!.SecretsSet.Should().Equal("KEYSTORE_SET");
        link.Validation.MissingRequiredSecrets.Should().BeEmpty();
        (await service.StatusAsync(OtherOwner, default)).Links.Single().LinkedByCaller.Should().BeFalse();
    }

    [Fact]
    public async Task A_repository_without_the_required_secret_reports_it_missing()
    {
        Linked();
        _github.OnRepository().OnSecrets();

        var link = (await CreateService().StatusAsync(Subject, default)).Links.Single();

        link.State.Should().Be(AppBuildLinkState.SecretsMissing);
        link.Validation!.MissingRequiredSecrets.Should().Equal("KEYSTORE_SET");
    }

    [Fact]
    public async Task A_stored_repository_name_that_is_not_an_owner_and_name_never_reaches_a_GitHub_path()
    {
        Linked(repository: "alice/../../app/installations", adminRepositories: ["alice/../../app/installations"]);

        var link = (await CreateService().StatusAsync(Subject, default)).Links.Single();

        link.State.Should().Be(AppBuildLinkState.Unreachable);
        link.Error.Should().Be(AppBuildException.RepositoryNotFound);
        _github.Requests.Should().BeEmpty();
    }

    public static TheoryData<bool, bool, string?, AppBuildRepositoryProblem> InvalidRepositories => new()
    {
        { false, false, "nightscout/aaps-builder", AppBuildRepositoryProblem.NotPrivate },
        { true, true, "nightscout/aaps-builder", AppBuildRepositoryProblem.IsTemplate },
        { true, false, "someone/aaps-builder", AppBuildRepositoryProblem.WrongTemplate },
        { true, false, null, AppBuildRepositoryProblem.WrongTemplate },
    };

    [Theory]
    [MemberData(nameof(InvalidRepositories))]
    public async Task An_invalid_repository_gets_no_secret_and_no_dispatch(
        bool isPrivate, bool isTemplate, string? template, AppBuildRepositoryProblem problem)
    {
        Linked();
        _github.OnRepository(isPrivate, isTemplate, template).OnSecrets();
        var service = CreateService();

        (await service.StatusAsync(Subject, default)).Links.Single().Validation!.Problems.Should().Contain(problem);
        await FluentActions.Awaiting(() => service.PutSecretAsync("aaps", "KEYSTORE_SET", Sealed(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RepositoryInvalid);
        await FluentActions.Awaiting(() => service.DispatchAsync("aaps", new DispatchAppBuildRequest(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RepositoryInvalid);
        await FluentActions.Awaiting(() => service.GetSecretKeyAsync("aaps", default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RepositoryInvalid);

        _github.Requests.Should().NotContain(r => r.Method == HttpMethod.Put || r.Path.EndsWith("/dispatches", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_secret_outside_the_targets_allow_list_is_refused_before_GitHub()
    {
        Linked();

        await FluentActions.Awaiting(() => CreateService().PutSecretAsync("aaps", "GDRIVE_OAUTH2", Sealed(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.SecretNotAllowed);
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sealed_secret_is_relayed_unchanged()
    {
        Linked();
        _github.OnRepository().On(HttpMethod.Put, $"/repos/{FakeGitHub.Repository}/actions/secrets/KEYSTORE_SET",
            _ => new HttpResponseMessage(HttpStatusCode.Created));

        await CreateService().PutSecretAsync("aaps", "KEYSTORE_SET", Sealed(), Subject, default);

        var body = JsonDocument.Parse(_github.Requests.Single(r => r.Method == HttpMethod.Put).Body!).RootElement;
        body.GetProperty("encrypted_value").GetString().Should().Be(Sealed().EncryptedValue);
        body.GetProperty("key_id").GetString().Should().Be("568250167242549743");
    }

    [Fact]
    public async Task An_encrypted_value_that_is_not_base64_is_refused()
    {
        Linked();

        await FluentActions.Awaiting(() => CreateService().PutSecretAsync("aaps", "KEYSTORE_SET",
                new SealedAppBuildSecret { EncryptedValue = "plain text keystore", KeyId = "1" }, Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.InputInvalid);
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_the_person_who_linked_may_choose_the_repository_write_a_secret_or_start_a_build()
    {
        Linked();
        _github.OnRepository().OnInstallationRepositories(FakeGitHub.Repository).OnSecrets();
        var service = CreateService();

        var refusals = new Func<Task>[]
        {
            () => service.ChooseRepositoryAsync("aaps", FakeGitHub.Repository, OtherOwner, default),
            () => service.PutSecretAsync("aaps", "KEYSTORE_SET", Sealed(), OtherOwner, default),
            () => service.DispatchAsync("aaps", new DispatchAppBuildRequest(), OtherOwner, default),
        };
        foreach (var refusal in refusals)
            await refusal.Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.NotLinker);
        _github.Requests.Should().BeEmpty();

        (await service.StatusAsync(OtherOwner, default)).Links.Should().ContainSingle();
        (await service.UnlinkAsync("aaps", default)).UninstallUrl.Should().NotBeEmpty();
        _links.Rows.Should().BeEmpty("unlinking only forgets the link, so any owner may do it");
    }

    [Theory]
    [InlineData("write", FakeGitHub.LinkerId)]
    [InlineData("admin", 4242)]
    public async Task A_linker_who_no_longer_administers_the_repository_gets_no_secret_and_no_dispatch(string permission, long userId)
    {
        Linked();
        _github.OnRepository().OnSecrets("KEYSTORE_SET").OnLinkerPermission(permission, userId);
        var service = CreateService();

        var link = (await service.StatusAsync(Subject, default)).Links.Single();
        link.State.Should().Be(AppBuildLinkState.LinkerNotAdmin);
        link.Validation!.LinkerIsAdmin.Should().BeFalse();

        await FluentActions.Awaiting(() => service.PutSecretAsync("aaps", "KEYSTORE_SET", Sealed(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.LinkerNotAdmin);
        await FluentActions.Awaiting(() => service.DispatchAsync("aaps", new DispatchAppBuildRequest(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.LinkerNotAdmin);
        _github.Requests.Should().NotContain(r => r.Method == HttpMethod.Put || r.Path.EndsWith("/dispatches", StringComparison.Ordinal));
        _github.Requests.Where(r => r.Path.EndsWith("/permission", StringComparison.Ordinal))
            .Should().OnlyContain(r => r.Authorization == "Bearer ghs_installation", "the role is read with the installation token");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, AppBuildException.GitHubUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, AppBuildException.GitHubRateLimited)]
    public async Task A_role_check_GitHub_cannot_answer_refuses_the_secret_write_and_the_dispatch(HttpStatusCode status, string expected)
    {
        Linked();
        _github.OnRepository().On(HttpMethod.Get,
            $"/repos/{FakeGitHub.Repository}/collaborators/{FakeGitHub.LinkerLogin}/permission", _ => new HttpResponseMessage(status));
        var service = CreateService();

        await FluentActions.Awaiting(() => service.PutSecretAsync("aaps", "KEYSTORE_SET", Sealed(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(expected);
        await FluentActions.Awaiting(() => service.DispatchAsync("aaps", new DispatchAppBuildRequest(), Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(expected);
        _github.Requests.Should().NotContain(r => r.Method == HttpMethod.Put || r.Path.EndsWith("/dispatches", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("variant", "fullRelease; rm -rf /")]
    [InlineData("variant", "someVariant")]
    [InlineData("version", "../../etc")]
    [InlineData("version", "")]
    [InlineData("branch", "main")]
    public async Task A_dispatch_input_the_target_does_not_allow_is_refused_before_GitHub(string name, string value)
    {
        Linked();

        await FluentActions.Awaiting(() => CreateService().DispatchAsync("aaps",
                new DispatchAppBuildRequest { Inputs = new() { [name] = value } }, Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.InputInvalid);
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dispatch_fills_defaults_and_targets_the_default_branch()
    {
        Linked();
        _github.OnRepository().On(HttpMethod.Post, $"/repos/{FakeGitHub.Repository}/actions/workflows/build.yml/dispatches",
            _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var result = await CreateService().DispatchAsync("aaps",
            new DispatchAppBuildRequest { Inputs = new() { ["version"] = "3.3.2.1" } }, Subject, default);

        result.RunsUrl.Should().Be("https://github.com/alice/my-aaps/actions/workflows/build.yml");
        var body = JsonDocument.Parse(_github.Requests.Single(r => r.Path.EndsWith("/dispatches", StringComparison.Ordinal)).Body!).RootElement;
        body.GetProperty("ref").GetString().Should().Be("main");
        body.GetProperty("inputs").GetProperty("version").GetString().Should().Be("3.3.2.1");
        body.GetProperty("inputs").GetProperty("variant").GetString().Should().Be("fullRelease");
    }

    [Fact]
    public async Task Choosing_a_repository_outside_the_linkers_administered_set_is_refused()
    {
        Linked(repository: null, adminRepositories: [FakeGitHub.Repository]);
        _github.OnInstallationRepositories(FakeGitHub.Repository, "alice/other");
        var service = CreateService();

        (await service.ListRepositoriesAsync("aaps", default)).Select(r => r.FullName).Should().Equal(FakeGitHub.Repository);
        await FluentActions.Awaiting(() => service.ChooseRepositoryAsync("aaps", "alice/other", Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RepositoryNotInInstallation);
        await FluentActions.Awaiting(() => service.ChooseRepositoryAsync("aaps", "mallory/other", Subject, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RepositoryNotInInstallation);

        await service.ChooseRepositoryAsync("aaps", FakeGitHub.Repository, Subject, default);
        _links.Rows["aaps"].RepositoryFullName.Should().Be(FakeGitHub.Repository);
    }

    [Theory]
    [InlineData("completed", "success", AppBuildRunState.Succeeded)]
    [InlineData("completed", "failure", AppBuildRunState.Failed)]
    [InlineData("completed", "timed_out", AppBuildRunState.Failed)]
    [InlineData("completed", "startup_failure", AppBuildRunState.Failed)]
    [InlineData("completed", "action_required", AppBuildRunState.Failed)]
    [InlineData("completed", "a_conclusion_GitHub_adds_later", AppBuildRunState.Failed)]
    [InlineData("completed", "cancelled", AppBuildRunState.Cancelled)]
    [InlineData("completed", "stale", AppBuildRunState.Cancelled)]
    [InlineData("completed", "skipped", AppBuildRunState.Cancelled)]
    [InlineData("completed", "neutral", AppBuildRunState.Cancelled)]
    [InlineData("completed", null, AppBuildRunState.Unknown)]
    [InlineData("in_progress", null, AppBuildRunState.Running)]
    [InlineData("queued", null, AppBuildRunState.Queued)]
    [InlineData("waiting", null, AppBuildRunState.Queued)]
    [InlineData("requested", null, AppBuildRunState.Queued)]
    [InlineData("pending", null, AppBuildRunState.Queued)]
    [InlineData("action_required", null, AppBuildRunState.Queued)]
    [InlineData(null, null, AppBuildRunState.Queued)]
    public void A_run_state_is_derived_from_GitHubs_status_and_conclusion(string? status, string? conclusion, AppBuildRunState expected) =>
        AppBuildService.RunState(status, conclusion, settling: false).Should().Be(expected);

    [Fact]
    public void Completed_with_no_conclusion_reads_as_running_only_while_the_run_is_settling_and_nothing_else_changes()
    {
        AppBuildService.RunState("completed", null, settling: true).Should().Be(AppBuildRunState.Running);
        AppBuildService.JobState("completed", null, settling: true).Should().Be(AppBuildJobState.Running);

        var others = new (string? Status, string? Conclusion)[]
        {
            ("completed", "success"), ("completed", "failure"), ("completed", "cancelled"), ("completed", "skipped"),
            ("in_progress", null), ("queued", null), (null, null),
        };
        foreach (var (status, conclusion) in others)
        {
            AppBuildService.JobState(status, conclusion, settling: true).Should().Be(AppBuildService.JobState(status, conclusion, settling: false));
            AppBuildService.RunState(status, conclusion, settling: true).Should().Be(AppBuildService.RunState(status, conclusion, settling: false));
        }
    }

    [Theory]
    [InlineData(30, AppBuildRunState.Running, AppBuildJobState.Running)]
    [InlineData(119, AppBuildRunState.Running, AppBuildJobState.Running)]
    [InlineData(120, AppBuildRunState.Unknown, AppBuildJobState.Unknown)]
    [InlineData(6000, AppBuildRunState.Unknown, AppBuildJobState.Unknown)]
    public async Task A_run_GitHub_ended_without_a_conclusion_is_running_for_two_minutes_after_its_last_change_and_unknown_after(
        int secondsSinceChange, AppBuildRunState expectedRun, AppBuildJobState expectedJob)
    {
        Linked();
        var changed = _github.Time.GetUtcNow().AddSeconds(-secondsSinceChange).ToString("O");
        object Run() => new
        {
            id = 77L, run_number = 1, status = "completed", conclusion = (string?)null, path = ".github/workflows/build.yml",
            created_at = "2026-12-01T08:00:00Z", updated_at = changed, html_url = "https://github.com/alice/my-aaps/actions/runs/77",
        };
        _github.On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/77", _ => FakeGitHub.Json(HttpStatusCode.OK, Run()))
            .On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/workflows/build.yml/runs?per_page=10",
                _ => FakeGitHub.Json(HttpStatusCode.OK, new { total_count = 1, workflow_runs = new[] { Run() } }))
            .OnRunJobs(77, new
            {
                id = 500L, name = "AAPS / Check", status = "completed", conclusion = (string?)null,
                started_at = "2026-12-01T08:00:10Z", completed_at = changed,
                steps = new object[] { new { name = "Set up job", status = "completed", conclusion = (string?)null, number = 1 } },
            })
            .OnRunArtifacts(77);
        var service = CreateService();

        var details = await service.GetRunAsync("aaps", 77, default);
        var listed = (await service.ListRunsAsync("aaps", default)).Single();

        details.Run.State.Should().Be(expectedRun);
        listed.State.Should().Be(expectedRun);
        var job = details.Jobs.Single();
        job.State.Should().Be(expectedJob);
        job.Steps.Single().State.Should().Be(expectedJob);
        job.StartedAt.Should().NotBeNull("a runner took it: it has a step");
        job.CompletedAt.Should().BeNull("an end time under a badge that does not say it ended reads as a contradiction");
    }

    [Theory]
    [InlineData("completed", "success", AppBuildJobState.Succeeded)]
    [InlineData("completed", "failure", AppBuildJobState.Failed)]
    [InlineData("completed", "timed_out", AppBuildJobState.Failed)]
    [InlineData("completed", "startup_failure", AppBuildJobState.Failed)]
    [InlineData("completed", "action_required", AppBuildJobState.Failed)]
    [InlineData("completed", "a_conclusion_GitHub_adds_later", AppBuildJobState.Failed)]
    [InlineData("completed", "cancelled", AppBuildJobState.Cancelled)]
    [InlineData("completed", "stale", AppBuildJobState.Cancelled)]
    [InlineData("completed", "skipped", AppBuildJobState.Skipped)]
    [InlineData("completed", "neutral", AppBuildJobState.Skipped)]
    [InlineData("completed", null, AppBuildJobState.Unknown)]
    [InlineData("in_progress", null, AppBuildJobState.Running)]
    [InlineData("queued", null, AppBuildJobState.Queued)]
    [InlineData("waiting", null, AppBuildJobState.Queued)]
    [InlineData("requested", null, AppBuildJobState.Queued)]
    [InlineData("pending", null, AppBuildJobState.Queued)]
    [InlineData("action_required", null, AppBuildJobState.Queued)]
    [InlineData(null, null, AppBuildJobState.Queued)]
    public void A_job_or_step_state_is_derived_from_GitHubs_status_and_conclusion_and_skipped_stays_skipped(
        string? status, string? conclusion, AppBuildJobState expected) =>
        AppBuildService.JobState(status, conclusion, settling: false).Should().Be(expected);

    [Fact]
    public async Task A_runs_details_are_its_jobs_with_their_steps_and_its_artifacts_with_GitHub_download_pages()
    {
        Linked();
        _github.OnRun(77)
            .OnRunJobs(77,
                new
                {
                    id = 500L, name = "AAPS / Check", status = "completed", conclusion = "success",
                    started_at = "2026-12-01T08:00:10Z", completed_at = "2026-12-01T08:00:40Z",
                    html_url = "https://github.com/alice/my-aaps/actions/runs/77/job/500",
                    steps = new object[] { new { name = "Check the signing key", status = "completed", conclusion = "success", number = 1 } },
                },
                new
                {
                    id = 501L, name = "AAPS / Build AAPS 4.0.1", status = "in_progress", conclusion = (string?)null,
                    started_at = "2026-12-01T08:01:00Z", completed_at = (string?)null,
                    html_url = "https://github.com/alice/my-aaps/actions/runs/77/job/501",
                    steps = new object[]
                    {
                        new { name = "Upload APKs to Google Drive", status = "completed", conclusion = "skipped", number = 3 },
                        new { name = "Build APKs", status = "completed", conclusion = "success", number = 1 },
                        new { name = "Upload phone APK (download it from this page)", status = "in_progress", conclusion = (string?)null, number = 2 },
                        new { name = "Post Build APKs", status = "queued", conclusion = (string?)null, number = 4 },
                    },
                })
            .OnRunArtifacts(77,
                new { id = 9001L, name = "aaps-4.0.1.apk", size_in_bytes = 154_658_755L, expired = false, created_at = "2026-12-01T08:19:00Z", expires_at = "2026-12-15T08:19:00Z" },
                new { id = 9002L, name = "aaps-wear-4.0.1.apk", size_in_bytes = 58_786_602L, expired = true, created_at = "2026-12-01T08:19:30Z", expires_at = "2026-12-15T08:19:30Z" });

        var details = await CreateService().GetRunAsync("aaps", 77, default);

        details.Run.Should().BeEquivalentTo(new AppBuildRun
        {
            Id = 77,
            RunNumber = 12,
            Title = "Build AAPS 4.0.1 (fullRelease)",
            State = AppBuildRunState.Succeeded,
            Status = "completed",
            Conclusion = "success",
            CreatedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            UpdatedAt = new DateTime(2026, 12, 1, 8, 21, 0, DateTimeKind.Utc),
            HtmlUrl = "https://github.com/alice/my-aaps/actions/runs/77",
        });

        details.Jobs.Select(job => (job.Id, job.Name, job.State)).Should().Equal(
            (500, "AAPS / Check", AppBuildJobState.Succeeded),
            (501, "AAPS / Build AAPS 4.0.1", AppBuildJobState.Running));
        details.Jobs[0].StartedAt.Should().Be(new DateTime(2026, 12, 1, 8, 0, 10, DateTimeKind.Utc));
        details.Jobs[0].CompletedAt.Should().Be(new DateTime(2026, 12, 1, 8, 0, 40, DateTimeKind.Utc));
        details.Jobs[1].CompletedAt.Should().BeNull();
        details.Jobs[1].HtmlUrl.Should().Be("https://github.com/alice/my-aaps/actions/runs/77/job/501");
        details.Jobs[1].Steps.Select(step => (step.Number, step.Name, step.State)).Should().Equal(
            (1, "Build APKs", AppBuildJobState.Succeeded),
            (2, "Upload phone APK (download it from this page)", AppBuildJobState.Running),
            (3, "Upload APKs to Google Drive", AppBuildJobState.Skipped),
            (4, "Post Build APKs", AppBuildJobState.Queued));

        details.Artifacts.Should().BeEquivalentTo(new[]
        {
            new AppBuildRunArtifact
            {
                Id = 9001,
                Name = "aaps-4.0.1.apk",
                SizeInBytes = 154_658_755,
                Expired = false,
                CreatedAt = new DateTime(2026, 12, 1, 8, 19, 0, DateTimeKind.Utc),
                ExpiresAt = new DateTime(2026, 12, 15, 8, 19, 0, DateTimeKind.Utc),
                DownloadUrl = "https://github.com/alice/my-aaps/actions/runs/77/artifacts/9001",
            },
            new AppBuildRunArtifact
            {
                Id = 9002,
                Name = "aaps-wear-4.0.1.apk",
                SizeInBytes = 58_786_602,
                Expired = true,
                CreatedAt = new DateTime(2026, 12, 1, 8, 19, 30, DateTimeKind.Utc),
                ExpiresAt = new DateTime(2026, 12, 15, 8, 19, 30, DateTimeKind.Utc),
                DownloadUrl = null,
            },
        }, options => options.WithStrictOrdering());

        var requests = _github.Requests.Where(r => !r.Path.EndsWith("/access_tokens", StringComparison.Ordinal))
            .Select(r => (r.Method, r.Path)).ToList();
        requests[0].Should().Be((HttpMethod.Get, "/repos/alice/my-aaps/actions/runs/77"), "the run's workflow is checked before anything else of it is read");
        requests.Skip(1).Should().BeEquivalentTo(
            new[]
            {
                (HttpMethod.Get, FakeGitHub.RunJobsPath(77)),
                (HttpMethod.Get, FakeGitHub.RunArtifactsPath(77)),
            },
            "Nocturne reads the listing only: it never asks GitHub for an artifact's bytes or its signed download address");
    }

    [Fact]
    public async Task A_run_with_no_jobs_and_no_artifacts_yet_has_empty_lists()
    {
        Linked();
        _github.OnRun(77, status: "queued", conclusion: null).OnRunJobs(77).OnRunArtifacts(77);

        var details = await CreateService().GetRunAsync("aaps", 77, default);

        details.Run.State.Should().Be(AppBuildRunState.Queued);
        details.Jobs.Should().BeEmpty();
        details.Artifacts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("queued", null, AppBuildJobState.Queued)]
    [InlineData("waiting", null, AppBuildJobState.Queued)]
    [InlineData("completed", "skipped", AppBuildJobState.Skipped)]
    [InlineData("completed", "neutral", AppBuildJobState.Skipped)]
    [InlineData("completed", "cancelled", AppBuildJobState.Cancelled)]
    [InlineData("completed", "failure", AppBuildJobState.Failed)]
    [InlineData("completed", "startup_failure", AppBuildJobState.Failed)]
    [InlineData("completed", "success", AppBuildJobState.Succeeded)]
    public async Task A_job_no_runner_took_has_no_times_though_GitHub_stamps_them(
        string status, string? conclusion, AppBuildJobState expected)
    {
        Linked();
        _github.OnRun(77, status: "in_progress", conclusion: null)
            .OnRunJobs(77, new
            {
                id = 500L, name = "AAPS / Check", status, conclusion,
                started_at = "2026-12-01T08:00:10Z",
                completed_at = status == "completed" ? "2026-12-01T08:00:10Z" : null,
                steps = Array.Empty<object>(),
            })
            .OnRunArtifacts(77);

        var job = (await CreateService().GetRunAsync("aaps", 77, default)).Jobs.Single();

        job.State.Should().Be(expected);
        job.StartedAt.Should().BeNull();
        job.CompletedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("in_progress", null, AppBuildJobState.Running)]
    [InlineData("completed", "success", AppBuildJobState.Succeeded)]
    [InlineData("completed", "failure", AppBuildJobState.Failed)]
    [InlineData("completed", "cancelled", AppBuildJobState.Cancelled)]
    public async Task A_job_a_runner_took_keeps_its_times(string status, string? conclusion, AppBuildJobState expected)
    {
        Linked();
        _github.OnRun(77, status: "in_progress", conclusion: null)
            .OnRunJobs(77, new
            {
                id = 500L, name = "AAPS / Check", status, conclusion,
                started_at = "2026-12-01T08:00:10Z",
                completed_at = status == "completed" ? "2026-12-01T08:00:40Z" : null,
                steps = Steps(),
            })
            .OnRunArtifacts(77);

        var job = (await CreateService().GetRunAsync("aaps", 77, default)).Jobs.Single();

        job.State.Should().Be(expected);
        job.StartedAt.Should().Be(new DateTime(2026, 12, 1, 8, 0, 10, DateTimeKind.Utc));
        job.CompletedAt.Should().Be(status == "completed" ? new DateTime(2026, 12, 1, 8, 0, 40, DateTimeKind.Utc) : null);
    }

    [Theory]
    [InlineData(30, AppBuildJobState.Running)]
    [InlineData(600, AppBuildJobState.Unknown)]
    [InlineData(null, AppBuildJobState.Unknown)]
    public async Task A_job_that_ended_without_a_conclusion_is_timed_from_its_own_end_in_a_run_that_changed_long_ago(
        int? secondsSinceJobEnded, AppBuildJobState expected)
    {
        Linked();
        var now = _github.Time.GetUtcNow();
        _github.On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/77", _ => FakeGitHub.Json(HttpStatusCode.OK, new
        {
            id = 77L, run_number = 1, status = "in_progress", conclusion = (string?)null, path = ".github/workflows/build.yml",
            created_at = now.AddHours(-3).ToString("O"), updated_at = now.AddHours(-2).ToString("O"),
            html_url = "https://github.com/alice/my-aaps/actions/runs/77",
        })).OnRunJobs(77, new
        {
            id = 500L, name = "AAPS / Check", status = "completed", conclusion = (string?)null,
            started_at = now.AddHours(-2).ToString("O"),
            completed_at = secondsSinceJobEnded is { } seconds ? now.AddSeconds(-seconds).ToString("O") : null,
            steps = new object[] { new { name = "Set up job", status = "completed", conclusion = (string?)null, number = 1 } },
        }).OnRunArtifacts(77);

        var details = await CreateService().GetRunAsync("aaps", 77, default);

        details.Run.State.Should().Be(AppBuildRunState.Running);
        details.Jobs.Single().State.Should().Be(expected);
        details.Jobs.Single().Steps.Single().State.Should().Be(expected);
    }

    [Fact]
    public async Task A_running_job_has_its_start_time_before_its_first_step_is_listed_and_never_an_end_time()
    {
        Linked();
        _github.OnRun(77, status: "in_progress", conclusion: null)
            .OnRunJobs(77, new
            {
                id = 500L, name = "AAPS / Check", status = "in_progress", conclusion = (string?)null,
                started_at = "2026-12-01T08:00:10Z", completed_at = "2026-12-01T08:00:40Z",
            })
            .OnRunArtifacts(77);

        var job = (await CreateService().GetRunAsync("aaps", 77, default)).Jobs.Single();

        job.StartedAt.Should().Be(new DateTime(2026, 12, 1, 8, 0, 10, DateTimeKind.Utc));
        job.CompletedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_job_GitHub_says_ended_before_it_started_has_no_end_time()
    {
        Linked();
        _github.OnRun(77)
            .OnRunJobs(77, new
            {
                id = 500L, name = "AAPS / Check", status = "completed", conclusion = "failure",
                started_at = "2026-12-01T08:00:40Z", completed_at = "2026-12-01T08:00:10Z", steps = Steps(),
            })
            .OnRunArtifacts(77);

        var job = (await CreateService().GetRunAsync("aaps", 77, default)).Jobs.Single();

        job.StartedAt.Should().NotBeNull();
        job.CompletedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_file_made_before_the_latest_attempt_started_is_marked_and_kept_with_its_download()
    {
        Linked();
        _github.On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/77", _ => FakeGitHub.Json(HttpStatusCode.OK, new
        {
            id = 77L, run_number = 1, run_attempt = 2, status = "completed", conclusion = "failure", path = ".github/workflows/build.yml",
            created_at = "2026-12-01T08:00:00Z", run_started_at = "2026-12-02T09:00:00Z", updated_at = "2026-12-02T09:05:00Z",
            html_url = "https://github.com/alice/my-aaps/actions/runs/77",
        })).OnRunJobs(77).OnRunArtifacts(77,
            new { id = 9001L, name = "aaps-4.0.1.apk", size_in_bytes = 100L, expired = false, created_at = "2026-12-01T08:19:00Z" },
            new { id = 9002L, name = "build-log.txt", size_in_bytes = 5L, expired = false, created_at = "2026-12-02T09:04:00Z" },
            new { id = 9003L, name = "undated.txt", size_in_bytes = 5L, expired = false, created_at = (string?)null });

        var artifacts = (await CreateService().GetRunAsync("aaps", 77, default)).Artifacts;

        artifacts.Select(artifact => (artifact.Name, artifact.FromEarlierAttempt)).Should().Equal(
            ("aaps-4.0.1.apk", true), ("build-log.txt", false), ("undated.txt", false));
        artifacts[0].DownloadUrl.Should().Be("https://github.com/alice/my-aaps/actions/runs/77/artifacts/9001");
    }

    private FakeGitHub OnSecondAttempt(string? startedAt = "2026-12-02T09:00:00Z") =>
        _github.On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/77", _ => FakeGitHub.Json(HttpStatusCode.OK, new
        {
            id = 77L, run_number = 1, run_attempt = 2, status = "completed", conclusion = "success", path = ".github/workflows/build.yml",
            created_at = "2026-12-01T08:00:00Z", run_started_at = startedAt, updated_at = "2026-12-02T09:05:00Z",
            html_url = "https://github.com/alice/my-aaps/actions/runs/77",
        }));

    [Fact]
    public async Task After_only_the_failed_jobs_ran_again_the_job_that_made_an_earlier_file_is_still_listed_beside_it()
    {
        Linked();
        OnSecondAttempt().OnRunJobs(77,
            new
            {
                id = 500L, name = "AAPS / Build", status = "completed", conclusion = "success", run_attempt = 1,
                started_at = "2026-12-01T08:01:00Z", completed_at = "2026-12-01T08:20:00Z", steps = Steps(),
            },
            new
            {
                id = 600L, name = "AAPS / Publish", status = "completed", conclusion = "success", run_attempt = 2,
                started_at = "2026-12-02T09:00:10Z", completed_at = "2026-12-02T09:04:00Z", steps = Steps(),
            })
            .OnRunArtifacts(77,
                new { id = 9001L, name = "aaps-4.0.1.apk", size_in_bytes = 100L, expired = false, created_at = "2026-12-01T08:19:00Z" });

        var details = await CreateService().GetRunAsync("aaps", 77, default);

        details.Artifacts.Single().FromEarlierAttempt.Should().BeTrue();
        details.Jobs.Select(job => job.Name).Should().Equal(["AAPS / Build", "AAPS / Publish"],
            "so the page cannot say that the steps shown did not make the file");
    }

    [Fact]
    public async Task Of_one_name_made_by_two_attempts_the_later_file_is_listed_and_not_marked()
    {
        Linked();
        OnSecondAttempt().OnRunJobs(77).OnRunArtifacts(77,
            new { id = 9009L, name = "aaps-4.0.1.apk", size_in_bytes = 100L, expired = false, created_at = "2026-12-01T08:19:00Z" },
            new { id = 9002L, name = "aaps-4.0.1.apk", size_in_bytes = 200L, expired = false, created_at = "2026-12-02T09:03:00Z" },
            new { id = 9003L, name = "aaps-wear-4.0.1.apk", size_in_bytes = 50L, expired = false, created_at = "2026-12-01T08:19:30Z" });

        var artifacts = (await CreateService().GetRunAsync("aaps", 77, default)).Artifacts;

        artifacts.Select(artifact => (artifact.Id, artifact.FromEarlierAttempt)).Should().Equal((9002, false), (9003, true));
    }

    [Theory]
    [InlineData("2026-12-02T09:00:00Z", "2026-12-02T09:00:00Z", false)]
    [InlineData("2026-12-02T08:59:59Z", "2026-12-02T09:00:00Z", true)]
    [InlineData("2026-12-02T19:59:59+11:00", "2026-12-02T09:00:00Z", true)]
    [InlineData("2026-12-02T20:00:01+11:00", "2026-12-02T09:00:00Z", false)]
    [InlineData("2026-12-01T08:19:00Z", null, false)]
    public async Task A_file_is_from_an_earlier_attempt_only_when_made_before_the_instant_the_latest_one_started(
        string createdAt, string? attemptStartedAt, bool expected)
    {
        Linked();
        OnSecondAttempt(attemptStartedAt).OnRunJobs(77).OnRunArtifacts(77,
            new { id = 9001L, name = "aaps-4.0.1.apk", size_in_bytes = 100L, expired = false, created_at = createdAt });

        (await CreateService().GetRunAsync("aaps", 77, default)).Artifacts.Single().FromEarlierAttempt.Should().Be(expected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task A_file_of_a_run_with_one_attempt_is_never_marked_as_from_an_earlier_one(int? attempt)
    {
        Linked();
        _github.On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/77", _ => FakeGitHub.Json(HttpStatusCode.OK, new
        {
            id = 77L, run_number = 1, run_attempt = attempt, status = "completed", conclusion = "success", path = ".github/workflows/build.yml",
            created_at = "2026-12-01T08:00:00Z", run_started_at = "2026-12-02T09:00:00Z", updated_at = "2026-12-02T09:05:00Z",
            html_url = "https://github.com/alice/my-aaps/actions/runs/77",
        })).OnRunJobs(77).OnRunArtifacts(77,
            new { id = 9001L, name = "aaps-4.0.1.apk", size_in_bytes = 100L, expired = false, created_at = "2026-12-01T08:19:00Z" });

        (await CreateService().GetRunAsync("aaps", 77, default)).Artifacts.Single().FromEarlierAttempt.Should().BeFalse();
    }

    [Fact]
    public void Of_one_name_a_file_GitHub_still_has_comes_before_a_deleted_newer_one()
    {
        var older = new GitHubArtifact(1, "a.apk", 1, false, null, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        var newerExpired = new GitHubArtifact(2, "a.apk", 1, true, null, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));

        AppBuildService.BestByName([newerExpired, older]).Should().Equal(older);
        AppBuildService.BestByName([newerExpired]).Should().Equal(newerExpired);
    }

    [Fact]
    public void Of_one_name_with_equal_or_no_creation_times_the_higher_id_is_kept_whatever_the_order()
    {
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var low = new GitHubArtifact(1, "a.apk", 1, false, null, at);
        var high = new GitHubArtifact(2, "a.apk", 1, false, null, at);
        var undatedLow = new GitHubArtifact(3, "b.apk", 1, false, null, null);
        var undatedHigh = new GitHubArtifact(4, "b.apk", 1, false, null, null);
        var dated = new GitHubArtifact(1, "c.apk", 1, false, null, at);
        var undated = new GitHubArtifact(9, "c.apk", 1, false, null, null);

        AppBuildService.BestByName([low, high]).Should().Equal(high);
        AppBuildService.BestByName([high, low]).Should().Equal(high);
        AppBuildService.BestByName([undatedLow, undatedHigh]).Should().Equal(undatedHigh);
        AppBuildService.BestByName([undatedHigh, undatedLow]).Should().Equal(undatedHigh);
        AppBuildService.BestByName([undated, dated]).Should().Equal([dated], "a file with no creation time counts as oldest");
    }

    [Fact]
    public void Files_with_no_name_are_all_kept()
    {
        var first = new GitHubArtifact(1, null, 1, false, null, null);
        var second = new GitHubArtifact(2, null, 1, false, null, null);
        var empty = new GitHubArtifact(3, "", 1, false, null, null);

        AppBuildService.BestByName([first, second, empty]).Should().Equal(first, second, empty);
    }

    private static object[] Steps() => [new { name = "Set up job", status = "completed", conclusion = "success", number = 1 }];

    [Fact]
    public async Task A_file_uploaded_by_more_than_one_attempt_is_listed_once_as_the_one_created_last()
    {
        Linked();
        _github.OnRun(77).OnRunJobs(77).OnRunArtifacts(77,
            new { id = 9005L, name = "aaps-4.0.1.apk", size_in_bytes = 100L, expired = false, created_at = "2026-12-01T08:19:00Z", expires_at = "2026-12-15T08:19:00Z" },
            new { id = 9001L, name = "aaps-wear-4.0.1.apk", size_in_bytes = 50L, expired = false, created_at = "2026-12-01T08:19:30Z", expires_at = "2026-12-15T08:19:30Z" },
            new { id = 9003L, name = "aaps-4.0.1.apk", size_in_bytes = 200L, expired = false, created_at = "2026-12-02T10:00:00Z", expires_at = "2026-12-16T10:00:00Z" },
            new { id = 9004L, name = "aaps-4.0.1.apk", size_in_bytes = 300L, expired = true, created_at = "2026-11-30T10:00:00Z", expires_at = "2026-12-14T10:00:00Z" });

        var artifacts = (await CreateService().GetRunAsync("aaps", 77, default)).Artifacts;

        artifacts.Select(artifact => (artifact.Id, artifact.Name, artifact.SizeInBytes)).Should().Equal(
            (9003, "aaps-4.0.1.apk", 200),
            (9001, "aaps-wear-4.0.1.apk", 50));
        artifacts[0].DownloadUrl.Should().Be("https://github.com/alice/my-aaps/actions/runs/77/artifacts/9003");
    }

    [Fact]
    public async Task The_jobs_and_the_artifacts_of_a_run_are_read_at_the_same_time()
    {
        Linked();
        var jobsAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var artifactsAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var patience = TimeSpan.FromSeconds(10);
        _github.OnRun(77)
            .OnAsync(HttpMethod.Get, FakeGitHub.RunJobsPath(77), async _ =>
            {
                jobsAsked.SetResult();
                await artifactsAsked.Task.WaitAsync(patience);
                return FakeGitHub.Json(HttpStatusCode.OK, new { total_count = 0, jobs = Array.Empty<object>() });
            })
            .OnAsync(HttpMethod.Get, FakeGitHub.RunArtifactsPath(77), async _ =>
            {
                artifactsAsked.SetResult();
                await jobsAsked.Task.WaitAsync(patience);
                return FakeGitHub.Json(HttpStatusCode.OK, new { total_count = 0, artifacts = Array.Empty<object>() });
            });

        var details = await CreateService().GetRunAsync("aaps", 77, default);

        details.Jobs.Should().BeEmpty();
        details.Artifacts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_GitHub_answers_with_another_id_is_refused_as_not_found_before_its_jobs_or_artifacts_are_read()
    {
        Linked();
        _github.On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/77", _ => FakeGitHub.Json(HttpStatusCode.OK, new
        {
            id = 78L, run_number = 1, status = "completed", conclusion = "success", path = ".github/workflows/build.yml",
            created_at = "2026-12-01T08:00:00Z", updated_at = "2026-12-01T08:21:00Z", html_url = "https://github.com/alice/my-aaps/actions/runs/78",
        })).OnRunJobs(77).OnRunArtifacts(77).OnRunJobs(78).OnRunArtifacts(78);

        await FluentActions.Awaiting(() => CreateService().GetRunAsync("aaps", 77, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RunNotFound);
        _github.Requests.Should().NotContain(r => r.Path.Contains("/jobs", StringComparison.Ordinal) || r.Path.Contains("/artifacts", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".github/workflows/other.yml")]
    [InlineData(".github/workflows/Build.yml")]
    [InlineData(".github/workflows/build.yml@main")]
    [InlineData("build.yml")]
    [InlineData(null)]
    public async Task A_run_of_another_workflow_in_the_repository_is_refused_as_not_found_before_its_jobs_or_artifacts_are_read(string? path)
    {
        Linked();
        if (path is null)
        {
            _github.On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/77", _ => FakeGitHub.Json(HttpStatusCode.OK, new
            {
                id = 77L, run_number = 1, status = "completed", conclusion = "success",
                created_at = "2026-12-01T08:00:00Z", updated_at = "2026-12-01T08:21:00Z", html_url = "https://github.com/alice/my-aaps/actions/runs/77",
            }));
        }
        else
        {
            _github.OnRun(77, path);
        }
        _github.OnRunJobs(77).OnRunArtifacts(77);

        await FluentActions.Awaiting(() => CreateService().GetRunAsync("aaps", 77, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RunNotFound);
        _github.Requests.Should().NotContain(r => r.Path.Contains("/jobs", StringComparison.Ordinal) || r.Path.Contains("/artifacts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_GitHub_does_not_find_in_the_linked_repository_is_refused_as_not_found()
    {
        Linked();
        _github.OnRepository().On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/78", _ => FakeGitHub.NotFound());

        var refusal = await FluentActions.Awaiting(() => CreateService().GetRunAsync("aaps", 78, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RunNotFound);
        refusal.Which.StatusCode.Should().Be(404);
        _github.Requests.Where(r => !r.Path.EndsWith("/access_tokens", StringComparison.Ordinal)).Select(r => r.Path)
            .Should().Equal(["/repos/alice/my-aaps/actions/runs/78", "/repos/alice/my-aaps"],
                "the run is looked up only under the linked repository, and nothing of the run is read after the 404");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, AppBuildException.GitHubRateLimited, 429)]
    [InlineData(HttpStatusCode.InternalServerError, AppBuildException.GitHubUnavailable, 502)]
    [InlineData(HttpStatusCode.BadGateway, AppBuildException.GitHubUnavailable, 502)]
    [InlineData(HttpStatusCode.Forbidden, AppBuildException.GitHubRefused, 502)]
    public async Task A_run_GitHub_does_not_find_is_reported_as_the_failure_of_the_repository_check_when_that_fails(
        HttpStatusCode repositoryAnswer, string expectedCode, int expectedStatus)
    {
        Linked();
        _github
            .On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/78", _ => FakeGitHub.NotFound())
            .On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}", _ => new HttpResponseMessage(repositoryAnswer));

        var refusal = (await FluentActions.Awaiting(() => CreateService().GetRunAsync("aaps", 78, default))
            .Should().ThrowAsync<AppBuildException>()).Which;

        refusal.Code.Should().Be(expectedCode, "nothing says whether the build or the repository is missing");
        refusal.StatusCode.Should().Be(expectedStatus);
        _github.Requests.Should().NotContain(r => r.Path.Contains("/jobs", StringComparison.Ordinal) || r.Path.Contains("/artifacts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_list_cut_at_the_page_cap_is_logged_as_a_warning_and_a_shorter_one_is_not()
    {
        Linked();
        object Job(int id) => new { id = (long)id, name = $"Job {id}", status = "completed", conclusion = "success" };
        _github.OnRun(77).OnRunArtifacts(77);
        for (var page = 1; page <= 10; page++)
            _github.OnRunJobsPage(77, page, Enumerable.Range(page * 100, 100).Select(Job).ToArray());

        var details = await CreateService().GetRunAsync("aaps", 77, default);

        details.Jobs.Should().HaveCount(1000);
        _log.Messages.Should().ContainSingle(m => m.Contains("workflow run jobs") && m.Contains("1000"));
        _github.Requests.Should().NotContain(r => r.Path == FakeGitHub.RunJobsPath(77, 11));

        _log.Messages.Clear();
        _github.OnRunJobsPage(77, 10, Job(1));
        (await CreateService().GetRunAsync("aaps", 77, default)).Jobs.Should().HaveCount(901);
        _log.Messages.Should().NotContain(m => m.Contains("workflow run jobs"));
    }

    [Fact]
    public async Task A_run_read_from_a_repository_GitHub_does_not_find_is_refused_as_the_run_list_refuses_it()
    {
        Linked();
        _github
            .On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/runs/78", _ => FakeGitHub.NotFound())
            .On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}", _ => FakeGitHub.NotFound())
            .On(HttpMethod.Get, $"/repos/{FakeGitHub.Repository}/actions/workflows/build.yml/runs?per_page=10", _ => FakeGitHub.NotFound());
        var service = CreateService();

        var listRefusal = (await FluentActions.Awaiting(() => service.ListRunsAsync("aaps", default))
            .Should().ThrowAsync<AppBuildException>()).Which;
        var runRefusal = (await FluentActions.Awaiting(() => service.GetRunAsync("aaps", 78, default))
            .Should().ThrowAsync<AppBuildException>()).Which;

        runRefusal.Code.Should().Be(AppBuildException.RepositoryNotFound);
        (runRefusal.Code, runRefusal.StatusCode).Should().Be((listRefusal.Code, listRefusal.StatusCode));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task A_run_id_that_is_not_positive_is_refused_before_GitHub(long runId)
    {
        Linked();

        await FluentActions.Awaiting(() => CreateService().GetRunAsync("aaps", runId, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RunNotFound);
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_runs_details_need_a_link_a_chosen_repository_and_a_known_target()
    {
        var service = CreateService();

        await FluentActions.Awaiting(() => service.GetRunAsync("aaps", 77, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.NotLinked);
        await FluentActions.Awaiting(() => service.GetRunAsync("trio", 77, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.UnknownTarget);

        Linked(repository: null);
        await FluentActions.Awaiting(() => service.GetRunAsync("aaps", 77, default))
            .Should().ThrowAsync<AppBuildException>().WithMessage(AppBuildException.RepositoryNotChosen);
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Unlinking_forgets_the_link_and_points_at_the_uninstall_page()
    {
        Linked();

        var result = await CreateService().UnlinkAsync("aaps", default);

        result.UninstallUrl.Should().Be($"https://github.com/settings/installations/{FakeGitHub.InstallationId}");
        _links.Rows.Should().BeEmpty();
        _github.Requests.Should().BeEmpty();
    }

    private static SealedAppBuildSecret Sealed() => new() { EncryptedValue = "c2VhbGVkLWJveA==", KeyId = "568250167242549743" };

    private sealed class InMemoryLinks : IAppBuildLinkRepository
    {
        public Dictionary<string, AppBuildLink> Rows { get; } = [];

        public Task<IReadOnlyList<AppBuildLink>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AppBuildLink>>(Rows.Values.ToList());

        public Task<AppBuildLink?> GetAsync(string targetId, CancellationToken ct) =>
            Task.FromResult(Rows.GetValueOrDefault(targetId));

        public Task SaveAsync(AppBuildLink link, CancellationToken ct)
        {
            Rows[link.TargetId] = link;
            return Task.CompletedTask;
        }

        public Task<bool> SetRepositoryAsync(string targetId, string repositoryFullName, CancellationToken ct)
        {
            if (!Rows.TryGetValue(targetId, out var link)) return Task.FromResult(false);
            Rows[targetId] = link with { RepositoryFullName = repositoryFullName };
            return Task.FromResult(true);
        }

        public Task<bool> DeleteAsync(string targetId, CancellationToken ct) => Task.FromResult(Rows.Remove(targetId));
    }

    private sealed class RecordingLogger
    {
        public List<string> Messages { get; } = [];

        public ILogger<T> For<T>() => new Logger<T>(Messages);

        private sealed class Logger<T>(List<string> messages) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Add(formatter(state, exception));
        }
    }
}

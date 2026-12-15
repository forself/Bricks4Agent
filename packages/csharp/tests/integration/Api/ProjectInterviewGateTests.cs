using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Broker.Services;
using BrokerCore.Data;
using BrokerCore.Models;
using FluentAssertions;
using Integration.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Integration.Tests.Api;

/// <summary>
/// /proj 起手、/revise、訪談回答與 /ok 的 AllowProduction 權限閘，draft 確認（y）時重新檢查權限，
/// /ok 改建立 draft 走 ConfirmDraft（訪談在建置任務建立後才標為 Confirmed，回 n 或 draft 過期後可再 /ok），
/// 以及高階回覆不帶主機絕對路徑。
/// </summary>
public class ProjectInterviewGateTests : IClassFixture<BrokerFixture>
{
    private const string ProductionDeniedReply = "目前你的帳戶不能建立 production 任務";
    private readonly BrokerFixture _fixture;

    public ProjectInterviewGateTests(BrokerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ProjectInterview_BasicUserStart_IsDenied()
    {
        var userId = $"line-proj-basic-{Guid.NewGuid():N}";
        using (await _fixture.SendHighLevelLineTextAsync("hello", userId)) { }

        // Basic 層即使原始旗標打開也一律遮罩
        WithCoordinator(coordinator => coordinator.SetLineUserPermissions(userId, new HighLevelUserPermissionsPatch
        {
            AllowProduction = true
        }));

        using var start = await _fixture.SendHighLevelLineTextAsync("/proj", userId);
        var data = start.RootElement.GetProperty("data");

        data.GetProperty("error").GetString().Should().Be("production_disabled");
        data.GetProperty("reply").GetString().Should().Contain(ProductionDeniedReply)
            .And.NotContain("專案訪談已開始");

        var state = await _fixture.ReadProjectInterviewRequirementsAsync("line", userId);
        state.IsActiveSession.Should().BeFalse();
        state.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.Idle);
    }

    [Fact]
    public async Task ProjectInterview_BasicUserApprove_IsDenied()
    {
        var basicUserId = $"line-proj-basic-ok-{Guid.NewGuid():N}";
        using (await _fixture.SendHighLevelLineTextAsync("hello", basicUserId)) { }
        using var direct = await _fixture.SendHighLevelLineTextAsync("/ok", basicUserId);
        direct.RootElement.GetProperty("data").GetProperty("error").GetString().Should().Be("production_disabled");

        // 走到審查階段後被降為 Basic：/ok 不得建立 draft
        var demotedUserId = $"line-proj-demoted-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(demotedUserId)) { }
        WithCoordinator(coordinator => coordinator.ReviewLineUserRegistration(demotedUserId, "demote"));

        using var approve = await _fixture.SendHighLevelLineTextAsync("/ok", demotedUserId);
        var data = approve.RootElement.GetProperty("data");

        data.GetProperty("error").GetString().Should().Be("production_disabled");
        data.GetProperty("reply").GetString().Should().Contain(ProductionDeniedReply);
        IsNullOrMissing(data, "draft").Should().BeTrue();

        var state = await _fixture.ReadProjectInterviewReviewAsync("line", demotedUserId);
        state.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.AwaitUserReview);
        WithCoordinator(coordinator => coordinator.GetLineDraft(demotedUserId)).Should().BeNull();
    }

    [Fact]
    public async Task ProjectInterview_Approve_CreatesDraft_ThenConfirmCreatesTask()
    {
        var userId = $"line-proj-approve-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }

        using var approve = await _fixture.SendHighLevelLineTextAsync("/ok", userId);
        var approveData = approve.RootElement.GetProperty("data");

        approveData.GetProperty("mode").GetString().Should().Be("production");
        IsNullOrMissing(approveData, "error").Should().BeTrue();
        IsNullOrMissing(approveData, "created_task").Should().BeTrue();
        approveData.GetProperty("reply").GetString().Should().Contain("已建立系統雛形 draft").And.Contain("y");
        approveData.GetProperty("follow_up_messages").EnumerateArray()
            .Select(item => item.GetString())
            .Should().Contain("y");

        var draft = approveData.GetProperty("draft");
        GetProperty(draft, "taskType").GetString().Should().Be("system_scaffold");
        GetProperty(draft, "projectName").GetString().Should().StartWith("AlphaPortal");
        var projectRoot = GetProperty(GetProperty(draft, "managedPaths"), "projectRoot").GetString();
        projectRoot.Should().NotBeNullOrWhiteSpace();
        Directory.Exists(projectRoot).Should().BeFalse("/ok 只建立 draft，回 y 之前不建置");

        var interview = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        interview.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.AwaitBuildConfirmation,
            "the design is approved, but the interview is confirmed only once the build task exists");
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().NotBeNull();

        using var confirm = await _fixture.SendHighLevelLineTextAsync("y", userId);
        var confirmData = confirm.RootElement.GetProperty("data");

        confirmData.GetProperty("atomic_chain_id").GetString().Should().NotBeNullOrWhiteSpace();
        var task = confirmData.GetProperty("created_task");
        task.ValueKind.Should().Be(JsonValueKind.Object);
        GetProperty(task, "taskType").GetString().Should().Be("system_scaffold");
        var taskId = GetProperty(task, "taskId").GetString();
        taskId.Should().NotBeNullOrWhiteSpace();
        confirmData.GetProperty("created_plan").ValueKind.Should().Be(JsonValueKind.Object);
        GetProperty(confirmData.GetProperty("handoff"), "taskId").GetString().Should().Be(taskId);
        confirmData.GetProperty("reply").GetString().Should().Contain("已確認任務");

        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull();
        (await _fixture.ReadProjectInterviewReviewAsync("line", userId)).SessionState.CurrentPhase
            .Should().Be(ProjectInterviewPhase.Confirmed);
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BrokerDb>();
            db.Get<BrokerTask>(taskId!).Should().NotBeNull();
            db.Query<SharedContextEntry>(
                    "SELECT * FROM shared_context_entries WHERE document_id = @docId",
                    new { docId = $"hlm.handoff.{taskId}" })
                .Should().NotBeEmpty();
            db.Query<SharedContextEntry>(
                    "SELECT * FROM shared_context_entries WHERE document_id = @docId",
                    new { docId = HighLevelExecutionIntentStore.BuildDocumentId("line", userId) })
                .Should().NotBeEmpty("升格閘通過後才會寫入 execution intent");
        }
    }

    [Fact]
    public async Task ProjectInterview_Approve_WhenWorkspaceHasSameProject_AsksForNewName()
    {
        var userId = $"line-proj-collide-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        var review = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        var folder = review.SessionState.ProjectFolderName;
        folder.Should().NotBeNullOrWhiteSpace();
        Directory.CreateDirectory(Path.Combine(_fixture.AccessRoot, "line", userId, "projects", folder!));

        using var approve = await _fixture.SendHighLevelLineTextAsync("/ok", userId);
        var approveData = approve.RootElement.GetProperty("data");
        approveData.GetProperty("reply").GetString().Should().Contain("同名專案");
        IsNullOrMissing(approveData, "created_task").Should().BeTrue();
        var draft = WithCoordinator(coordinator => coordinator.GetLineDraft(userId));
        draft.Should().NotBeNull();
        draft!.TaskType.Should().Be("system_scaffold");
        draft.ProjectName.Should().BeNull();

        var newName = $"RenamedPortal{Guid.NewGuid():N}";
        using var named = await _fixture.SendHighLevelLineTextAsync($"#{newName}", userId);
        GetProperty(named.RootElement.GetProperty("data").GetProperty("draft"), "projectName").GetString().Should().Be(newName);

        using var confirm = await _fixture.SendHighLevelLineTextAsync("y", userId);
        var task = confirm.RootElement.GetProperty("data").GetProperty("created_task");
        task.ValueKind.Should().Be(JsonValueKind.Object);
        GetProperty(task, "taskType").GetString().Should().Be("system_scaffold");
    }

    [Fact]
    public async Task DraftConfirmation_AfterDemotion_IsDenied_AndKeepsTheDraft()
    {
        var userId = $"line-proj-demote-y-{Guid.NewGuid():N}";
        await _fixture.EnableLineProductionAsync(userId);
        using (var draft = await _fixture.ConfirmLinePackageAsync($"/建立 完整系統雛形 #DemoteY{Guid.NewGuid():N}"[..40], userId))
        {
            IsNullOrMissing(draft.RootElement.GetProperty("data"), "error").Should().BeTrue();
        }

        WithCoordinator(coordinator => coordinator.ReviewLineUserRegistration(userId, "demote"));
        using var confirm = await _fixture.SendHighLevelLineTextAsync("y", userId);
        var data = confirm.RootElement.GetProperty("data");

        data.GetProperty("error").GetString().Should().Be("production_disabled");
        data.GetProperty("reply").GetString().Should().Contain(ProductionDeniedReply);
        IsNullOrMissing(data, "created_task").Should().BeTrue();
        TasksSubmittedBy(userId).Should().BeEmpty("a demoted user cannot confirm a draft");
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().NotBeNull("the draft stays for when the permission is restored");

        // 權限恢復後同一份 draft 回 y 就能確認。
        WithCoordinator(coordinator => coordinator.ReviewLineUserRegistration(userId, "member"));
        WithCoordinator(coordinator => coordinator.SetLineUserPermissions(userId, new HighLevelUserPermissionsPatch { AllowProduction = true }));
        using var retried = await _fixture.SendHighLevelLineTextAsync("y", userId);
        retried.RootElement.GetProperty("data").GetProperty("created_task").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [Fact]
    public async Task InterviewDraftConfirmation_AfterDemotion_IsDenied()
    {
        var userId = $"line-proj-demote-ok-y-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("/ok", userId)) { }
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().NotBeNull();

        WithCoordinator(coordinator => coordinator.ReviewLineUserRegistration(userId, "demote"));
        using var confirm = await _fixture.SendHighLevelLineTextAsync("y", userId);

        confirm.RootElement.GetProperty("data").GetProperty("error").GetString().Should().Be("production_disabled");
        TasksSubmittedBy(userId).Should().BeEmpty();
        (await _fixture.ReadProjectInterviewReviewAsync("line", userId)).SessionState.CurrentPhase
            .Should().Be(ProjectInterviewPhase.AwaitBuildConfirmation);
    }

    [Fact]
    public async Task InterviewRevisionAndAnswers_AfterDemotion_AreDenied()
    {
        // 審查階段被降級：/revise 不得重新產生審查檔
        var reviewUserId = $"line-proj-demote-rev-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(reviewUserId)) { }
        var before = await _fixture.ReadProjectInterviewReviewAsync("line", reviewUserId);
        WithCoordinator(coordinator => coordinator.ReviewLineUserRegistration(reviewUserId, "demote"));

        using (var revise = await _fixture.SendHighLevelLineTextAsync("/revise", reviewUserId))
        {
            revise.RootElement.GetProperty("data").GetProperty("error").GetString().Should().Be("production_disabled");
        }
        var after = await _fixture.ReadProjectInterviewReviewAsync("line", reviewUserId);
        after.CurrentVersion.Should().Be(before.CurrentVersion, "no new review version is rendered");
        after.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.AwaitUserReview);

        // 訪談中途被降級：之後的回答（會產生並交付審查檔）也被拒，/cancel 仍可用
        var midUserId = $"line-proj-demote-mid-{Guid.NewGuid():N}";
        await _fixture.EnableLineProductionAsync(midUserId);
        using (await _fixture.SendHighLevelLineTextAsync("/proj", midUserId)) { }
        using (await _fixture.SendHighLevelLineTextAsync($"#MidPortal{Guid.NewGuid():N}", midUserId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("2", midUserId)) { }
        WithCoordinator(coordinator => coordinator.ReviewLineUserRegistration(midUserId, "demote"));

        using (var answer = await _fixture.SendHighLevelLineTextAsync("3", midUserId))
        {
            answer.RootElement.GetProperty("data").GetProperty("error").GetString().Should().Be("production_disabled");
        }
        var midState = await _fixture.ReadProjectInterviewReviewAsync("line", midUserId);
        midState.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.NarrowTemplateFamily);
        midState.CurrentProjectDefinition.Should().BeNull("no review artifacts are produced");

        using (var cancel = await _fixture.SendHighLevelLineTextAsync("/cancel", midUserId))
        {
            IsNullOrMissing(cancel.RootElement.GetProperty("data"), "error").Should().BeTrue();
        }
        (await _fixture.ReadProjectInterviewReviewAsync("line", midUserId)).SessionState.CurrentPhase
            .Should().Be(ProjectInterviewPhase.Cancelled);
    }

    [Fact]
    public async Task ApprovedInterview_AfterDecliningTheDraft_CanBeApprovedAgain()
    {
        var userId = $"line-proj-ok-n-ok-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("/ok", userId)) { }

        using (var declined = await _fixture.SendHighLevelLineTextAsync("n", userId))
        {
            declined.RootElement.GetProperty("data").GetProperty("draft_cleared").GetBoolean().Should().BeTrue();
        }
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull();
        (await _fixture.ReadProjectInterviewReviewAsync("line", userId)).SessionState.CurrentPhase
            .Should().Be(ProjectInterviewPhase.AwaitBuildConfirmation);

        using (var again = await _fixture.SendHighLevelLineTextAsync("/ok", userId))
        {
            var data = again.RootElement.GetProperty("data");
            IsNullOrMissing(data, "error").Should().BeTrue("the approved design can be approved again: {0}", data);
            GetProperty(data.GetProperty("draft"), "taskType").GetString().Should().Be("system_scaffold");
        }

        using var confirm = await _fixture.SendHighLevelLineTextAsync("y", userId);
        confirm.RootElement.GetProperty("data").GetProperty("created_task").ValueKind.Should().Be(JsonValueKind.Object);
        (await _fixture.ReadProjectInterviewReviewAsync("line", userId)).SessionState.CurrentPhase
            .Should().Be(ProjectInterviewPhase.Confirmed);
    }

    [Fact]
    public async Task ApprovedInterview_AfterTheDraftExpired_CanBeApprovedAgain()
    {
        var userId = $"line-proj-ok-expire-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("/ok", userId)) { }
        ExpireDraft(userId);

        using (var again = await _fixture.SendHighLevelLineTextAsync("/ok", userId))
        {
            var data = again.RootElement.GetProperty("data");
            IsNullOrMissing(data, "error").Should().BeTrue("the approved design can be approved again: {0}", data);
        }

        using var confirm = await _fixture.SendHighLevelLineTextAsync("y", userId);
        confirm.RootElement.GetProperty("data").GetProperty("created_task").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [Fact]
    public async Task ApprovedInterview_CanStillBeRevised_AndTheOldDraftIsWithdrawn()
    {
        var userId = $"line-proj-ok-revise-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        var approvedVersion = (await _fixture.ReadProjectInterviewReviewAsync("line", userId)).CurrentVersion;
        using (await _fixture.SendHighLevelLineTextAsync("/ok", userId)) { }

        using (var revise = await _fixture.SendHighLevelLineTextAsync("/revise", userId))
        {
            IsNullOrMissing(revise.RootElement.GetProperty("data"), "error").Should().BeTrue();
        }

        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull("y must not build the superseded version");
        var revised = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        revised.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.AwaitUserReview);
        revised.CurrentVersion.Should().BeGreaterThan(approvedVersion);
    }

    [Fact]
    public async Task ExplicitRevision_SupersedesChangedAssertionsAndCreatesANewVersion()
    {
        var userId = $"line-proj-explicit-revise-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        var firstVersion = await _fixture.ReadProjectInterviewReviewAsync("line", userId);

        using var revise = await _fixture.SendHighLevelLineTextAsync(
            "/revise project_scale=tool_page template_family=content_showcase", userId);
        var data = revise.RootElement.GetProperty("data");
        IsNullOrMissing(data, "error").Should().BeTrue();

        var revised = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        revised.CurrentVersion.Should().Be(firstVersion.CurrentVersion + 1);
        revised.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.AwaitUserReview);
        revised.CurrentProjectDefinition!.ProjectScale.Should().Be("tool_page");
        revised.CurrentProjectDefinition.TemplateFamily.Should().Be("content_showcase");
        revised.Assertions.Should().Contain(assertion => assertion.Statement == "project_scale=mini_app" && assertion.Status == AssertionStatus.Superseded);
        revised.Assertions.Should().Contain(assertion => assertion.Statement == "template_family=member_portal" && assertion.Status == AssertionStatus.Superseded);
        revised.Assertions.Should().Contain(assertion => assertion.Statement == "project_scale=tool_page" && assertion.Status == AssertionStatus.Confirmed);
        revised.Assertions.Should().Contain(assertion => assertion.Statement == "template_family=content_showcase" && assertion.Status == AssertionStatus.Confirmed);
    }

    [Fact]
    public async Task InvalidExplicitRevision_KeepsThePriorDocumentAndPendingBuildDraft()
    {
        var userId = $"line-proj-invalid-revise-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("/ok", userId)) { }
        var originalDocument = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        var originalDraft = WithCoordinator(coordinator => coordinator.GetLineDraft(userId));
        originalDraft.Should().NotBeNull();

        using var rejected = await _fixture.SendHighLevelLineTextAsync(
            "/revise project_scale=unknown template_family=content_showcase", userId);
        var rejectedData = rejected.RootElement.GetProperty("data");
        rejectedData.GetProperty("error").GetString().Should().Be("project_interview_revision_invalid");
        rejectedData.GetProperty("reply").GetString().Should().Contain("原設計").And.Contain("draft");

        var unchanged = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        unchanged.CurrentVersion.Should().Be(originalDocument.CurrentVersion);
        unchanged.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.AwaitBuildConfirmation);
        unchanged.Assertions.Should().BeEquivalentTo(originalDocument.Assertions);
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)!.DraftId).Should().Be(originalDraft!.DraftId);

        using var accepted = await _fixture.SendHighLevelLineTextAsync(
            "/revise project_scale=tool_page template_family=content_showcase", userId);
        IsNullOrMissing(accepted.RootElement.GetProperty("data"), "error").Should().BeTrue();
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull("only the successfully revised design replaces its old pending build draft");
    }

    [Fact]
    public async Task ReviseWithText_WithoutAnInterview_StaysAnOrdinaryProductionRequest()
    {
        // 沒有訪談：/revise 文字 與其他 / 前綴的請求一樣建立待確認的 draft，不被當成訪談指令。
        var userId = $"line-revise-no-interview-{Guid.NewGuid():N}";
        await _fixture.EnableLineProductionAsync(userId);

        using (var revise = await _fixture.ConfirmLinePackageAsync("/revise 童話故事", userId))
        {
            var data = revise.RootElement.GetProperty("data");
            IsNullOrMissing(data, "error").Should().BeTrue();
            GetProperty(data.GetProperty("draft"), "taskType").GetString().Should().Be("doc_gen");
            data.GetProperty("reply").GetString().Should().NotContain("/proj").And.NotContain("修訂");
        }

        var draft = WithCoordinator(coordinator => coordinator.GetLineDraft(userId));
        draft.Should().NotBeNull();
        draft!.SourceInterviewVersion.Should().BeNull();
        var state = await _fixture.ReadProjectInterviewRequirementsAsync("line", userId);
        state.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.Idle);
        state.CurrentVersion.Should().Be(0);
    }

    [Fact]
    public async Task ReviseWithText_AfterTheInterviewWasCancelled_StaysAnOrdinaryProductionRequest()
    {
        // 訪談走到審查後取消：文件裡還留著編譯過的版本，但已經沒有可修訂的訪談。
        var userId = $"line-revise-cancelled-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("/cancel", userId)) { }
        var cancelled = await _fixture.ReadProjectInterviewReviewAsync("line", userId);

        using (var revise = await _fixture.ConfirmLinePackageAsync("/revise project_scale=tool_page", userId))
        {
            var data = revise.RootElement.GetProperty("data");
            IsNullOrMissing(data, "error").Should().BeTrue();
            IsNullOrMissing(data, "draft").Should().BeFalse("the text is a production request again");
        }

        var after = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        after.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.Cancelled);
        after.CurrentVersion.Should().Be(cancelled.CurrentVersion);
        after.Assertions.Should().BeEquivalentTo(cancelled.Assertions);
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId))!.SourceInterviewVersion.Should().BeNull();
    }

    [Fact]
    public async Task ReviseWithText_BeforeAnyVersionExists_IsStillAnInterviewAnswer()
    {
        // 訪談進行中但還沒有可修訂的版本：和加入修訂語法之前一樣，當作這個階段的回答（這裡不是有效的選項）。
        var userId = $"line-revise-mid-interview-{Guid.NewGuid():N}";
        await _fixture.EnableLineProductionAsync(userId);
        using (await _fixture.SendHighLevelLineTextAsync("/proj", userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync($"#MidRevise{Guid.NewGuid():N}", userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("2", userId)) { }

        using (var revise = await _fixture.SendHighLevelLineTextAsync("/revise project_scale=tool_page", userId))
        {
            var data = revise.RootElement.GetProperty("data");
            IsNullOrMissing(data, "error").Should().BeTrue();
            data.GetProperty("reply").GetString().Should().Contain("請先選一個明確的模板選項");
        }

        var state = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        state.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.NarrowTemplateFamily);
        state.CurrentProjectDefinition.Should().BeNull();
        state.Assertions.Should().Contain(assertion => assertion.Statement == "project_scale=mini_app" && assertion.Status == AssertionStatus.Confirmed);
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull();
    }

    [Theory]
    [InlineData("/revise 把首頁改成藍色", "修訂格式無效")]
    [InlineData("/revise project_scale", "修訂格式無效")]
    [InlineData("/revise style_profile=dark", "修訂格式無效")]
    [InlineData("/revise project_scale=unknown", "project_scale 只接受")]
    // tool_page 沒有 member_portal：格式正確，錯在組合
    [InlineData("/revise project_scale=tool_page", "project_scale=tool_page 可用的 template_family 為")]
    [InlineData("/revise template_family=no_such_template", "project_scale=mini_app 可用的 template_family 為")]
    public async Task RejectedRevision_WhileAwaitingReview_ReportsTheRevisionError_AndChangesNothing(string message, string expectedReply)
    {
        var userId = $"line-revise-rejected-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        var original = await _fixture.ReadProjectInterviewReviewAsync("line", userId);

        using (var rejected = await _fixture.SendHighLevelLineTextAsync(message, userId))
        {
            var data = rejected.RootElement.GetProperty("data");
            data.GetProperty("error").GetString().Should().Be("project_interview_revision_invalid");
            var reply = data.GetProperty("reply").GetString();
            reply.Should().Contain(expectedReply).And.Contain("原設計");
            if (!expectedReply.Contains("格式"))
                reply.Should().NotContain("格式無效", "the format was fine; the value was not");
            IsNullOrMissing(data, "draft").Should().BeTrue();
        }

        var unchanged = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        unchanged.CurrentVersion.Should().Be(original.CurrentVersion);
        unchanged.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.AwaitUserReview);
        unchanged.Assertions.Should().BeEquivalentTo(original.Assertions);
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull("the text was not turned into a production draft");
    }

    [Fact]
    public async Task ConservativeTemplateChoice_RetainsCandidatesAndCanContinue()
    {
        var userId = $"line-proj-conservative-{Guid.NewGuid():N}";
        await _fixture.EnableLineProductionAsync(userId);
        using (await _fixture.SendHighLevelLineTextAsync("/proj", userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync($"#Conservative{Guid.NewGuid():N}", userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("2", userId)) { }

        using var conservative = await _fixture.SendHighLevelLineTextAsync("4", userId);
        conservative.RootElement.GetProperty("data").GetProperty("reply").GetString()
            .Should().Contain("候選").And.Contain("內容展示型");
        var waiting = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        waiting.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.NarrowTemplateFamily);
        waiting.PendingOptions.Should().NotBeEmpty();

        using var selected = await _fixture.SendHighLevelLineTextAsync("1", userId);
        IsNullOrMissing(selected.RootElement.GetProperty("data"), "error").Should().BeTrue();
        var reviewed = await _fixture.ReadProjectInterviewReviewAsync("line", userId);
        reviewed.SessionState.CurrentPhase.Should().Be(ProjectInterviewPhase.AwaitUserReview);
        reviewed.CurrentProjectDefinition!.TemplateFamily.Should().Be("content_showcase");
    }

    [Fact]
    public async Task CancelledInterview_WithdrawsTheBuildDraft_SoYesAndLaterTextBuildNothing()
    {
        var userId = $"line-proj-ok-cancel-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("/ok", userId)) { }
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().NotBeNull();

        using (var cancel = await _fixture.SendHighLevelLineTextAsync("/cancel", userId))
        {
            var data = cancel.RootElement.GetProperty("data");
            IsNullOrMissing(data, "error").Should().BeTrue();
            data.GetProperty("reply").GetString().Should().Contain("已取消").And.Contain("撤下");
            data.GetProperty("draft_cleared").GetBoolean().Should().BeTrue();
        }

        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull("y must not build a cancelled design");
        (await _fixture.ReadProjectInterviewReviewAsync("line", userId)).SessionState.CurrentPhase
            .Should().Be(ProjectInterviewPhase.Cancelled);

        using (var confirm = await _fixture.SendHighLevelLineTextAsync("y", userId))
        {
            IsNullOrMissing(confirm.RootElement.GetProperty("data"), "created_task").Should().BeTrue();
        }

        using (var text = await _fixture.SendHighLevelLineTextAsync("請再加上一個報表頁", userId))
        {
            var data = text.RootElement.GetProperty("data");
            IsNullOrMissing(data, "draft").Should().BeTrue("plain text no longer refines the withdrawn draft: {0}", data);
            data.GetProperty("reply").GetString().Should().NotContain("已建立系統雛形 draft");
        }

        TasksSubmittedBy(userId).Should().BeEmpty();
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull();
    }

    [Fact]
    public async Task RestartedInterview_WithdrawsThePreviousBuildDraft()
    {
        var userId = $"line-proj-ok-restart-{Guid.NewGuid():N}";
        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("/ok", userId)) { }

        using (await _fixture.SendHighLevelLineTextAsync("/proj", userId)) { }

        WithCoordinator(coordinator => coordinator.GetLineDraft(userId)).Should().BeNull("the new interview supersedes the approved design");
    }

    [Fact]
    public async Task Approve_ReplacingAnotherPendingDraft_SaysSo_AndCancelKeepsOtherDrafts()
    {
        var userId = $"line-proj-ok-replace-{Guid.NewGuid():N}";
        await _fixture.EnableLineProductionAsync(userId);
        using (var docDraft = await _fixture.ConfirmLinePackageAsync("/建立 童話故事", userId))
        {
            GetProperty(docDraft.RootElement.GetProperty("data").GetProperty("draft"), "taskType").GetString().Should().Be("doc_gen");
        }

        using (await _fixture.CompleteProjectInterviewToReviewAsync(userId)) { }
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId))!.TaskType.Should().Be("doc_gen", "starting an interview keeps a draft from another source");

        using var approve = await _fixture.SendHighLevelLineTextAsync("/ok", userId);
        var data = approve.RootElement.GetProperty("data");

        data.GetProperty("reply").GetString().Should().Contain("doc_gen draft").And.Contain("取代").And.Contain("已建立系統雛形 draft");
        GetProperty(data.GetProperty("draft"), "taskType").GetString().Should().Be("system_scaffold");
        WithCoordinator(coordinator => coordinator.GetLineDraft(userId))!.TaskType.Should().Be("system_scaffold");
    }

    [Fact]
    public async Task CancelledInterview_KeepsADraftFromAnotherSource()
    {
        var userId = $"line-proj-cancel-keep-{Guid.NewGuid():N}";
        await _fixture.EnableLineProductionAsync(userId);
        using (await _fixture.ConfirmLinePackageAsync("/建立 童話故事", userId)) { }
        using (await _fixture.SendHighLevelLineTextAsync("/proj", userId)) { }

        using (var cancel = await _fixture.SendHighLevelLineTextAsync("/cancel", userId))
        {
            var data = cancel.RootElement.GetProperty("data");
            data.GetProperty("reply").GetString().Should().NotContain("撤下");
            (data.TryGetProperty("draft_cleared", out var cleared) && cleared.ValueKind == JsonValueKind.True).Should().BeFalse();
        }

        WithCoordinator(coordinator => coordinator.GetLineDraft(userId))!.TaskType.Should().Be("doc_gen");
    }

    private void ExpireDraft(string userId)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BrokerDb>();
        var entry = db.Query<SharedContextEntry>(
                "SELECT * FROM shared_context_entries WHERE document_id = @docId ORDER BY version DESC LIMIT 1",
                new { docId = $"hlm.draft.line.{userId}" })
            .Single();
        var draft = JsonNode.Parse(entry.ContentRef)!.AsObject();
        draft["ExpiresAt"] = DateTime.UtcNow.AddMinutes(-1);
        db.Execute(
            "UPDATE shared_context_entries SET content_ref = @content WHERE entry_id = @entryId",
            new { content = draft.ToJsonString(), entryId = entry.EntryId });
    }

    private List<BrokerTask> TasksSubmittedBy(string userId)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<BrokerDb>()
            .Query<BrokerTask>("SELECT * FROM broker_tasks WHERE submitted_by = @submittedBy", new { submittedBy = $"line:{userId}" });
    }

    private void AssertScaffoldGenerated(List<string> replies)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BrokerDb>();
        var diagnostics = db.Query<ExecutionRequest>("SELECT * FROM execution_requests")
            .Select(request => new { request.CapabilityId, request.ExecutionState, request.PolicyReason, request.ResultPayload });
        replies.Should().Contain(reply => reply.Contains("已生成並封裝系統雛形", StringComparison.Ordinal),
            "execution diagnostics: {0}", JsonSerializer.Serialize(diagnostics));
        var requests = db.Query<ExecutionRequest>("SELECT * FROM execution_requests WHERE capability_id = 'artifact.system_scaffold.generate'");
        requests.Should().NotBeEmpty();
        requests.Should().OnlyContain(request => request.ExecutionState == ExecutionState.Succeeded);
        foreach (var request in requests)
        {
            var approval = db.QueryFirst<ApprovalRequest>("SELECT * FROM approval_requests WHERE request_id = @id", new { id = request.RequestId });
            approval.Should().NotBeNull();
            approval!.Status.Should().Be(ApprovalStatus.Approved);
            approval.ApproverTier.Should().Be(ApproverTier.User);
            approval.ApproverId.Should().Be(request.PrincipalId);
        }
    }

    [Fact]
    public async Task HighLevelReplies_DoNotExposeHostPaths()
    {
        var userId = $"line-proj-paths-{Guid.NewGuid():N}";
        var replies = new List<string>();
        async Task SendAsync(string message)
        {
            using var response = message.StartsWith("/建立", StringComparison.Ordinal)
                ? await _fixture.ConfirmLinePackageAsync(message, userId)
                : await _fixture.SendHighLevelLineTextAsync(message, userId);
            CollectReplies(response.RootElement.GetProperty("data"), replies);
        }

        await _fixture.EnableLineProductionAsync(userId);
        // 斷言要有意義：coordinator 實際使用的根目錄必須就是 fixture 的暫存根目錄
        var actualRoot = WithCoordinator(coordinator => coordinator.GetLineManagedPaths(userId, ensureExists: false))!.AccessRoot;
        Path.GetFullPath(actualRoot).Should().Be(Path.GetFullPath(_fixture.AccessRoot));

        await SendAsync("?profile");
        await SendAsync("/name 路徑檢查");
        await SendAsync($"/id pathcheck{Guid.NewGuid():N}"[..20]);
        await SendAsync("/proj");
        await SendAsync($"#PathInterview{Guid.NewGuid():N}");
        await SendAsync("2");
        await SendAsync("3");
        await SendAsync("/ok");
        await SendAsync("y");
        await SendAsync($"/建立 完整系統雛形 #pathscaffold{Guid.NewGuid():N}");
        await SendAsync("y");
        await SendAsync("?profile");

        replies.Should().NotBeEmpty();
        AssertScaffoldGenerated(replies);
        replies.Should().Contain(reply => reply.Contains("workspace: line/", StringComparison.Ordinal));
        AssertNoHostPath(replies);
    }

    [Fact]
    public async Task PortalReplies_DoNotExposeHostPaths()
    {
        var userId = $"portal-paths-{Guid.NewGuid():N}"[..30];
        using var register = await _fixture.Client.PostAsJsonAsync("/api/v1/portal/auth/register", new
        {
            user_id = userId,
            password = "correct-horse-battery",
            display_name = "Portal Path User"
        });
        register.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookie = ReadPortalCookie(register);
        await _fixture.EnableLineProductionAsync(userId);

        var replies = new List<string>();
        async Task<JsonElement> PortalCommand(string message)
        {
            using var command = new HttpRequestMessage(HttpMethod.Post, "/api/v1/portal/commands")
            {
                Content = JsonContent.Create(new { message })
            };
            command.Headers.Add("Cookie", cookie);
            using var response = await _fixture.Client.SendAsync(command);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var result = json.RootElement.GetProperty("data").GetProperty("result");
            CollectReplies(result, replies);
            return result.Clone();
        }
        await PortalCommand("?profile");
        var preview = await PortalCommand("/建立 完整系統雛形 #portalpaths");
        await PortalCommand($"/工作包 {preview.GetProperty("work_package_token").GetString()} confirm");
        await PortalCommand("y");

        using var results = new HttpRequestMessage(HttpMethod.Get, "/api/v1/portal/results?limit=20");
        results.Headers.Add("Cookie", cookie);
        using var resultsResponse = await _fixture.Client.SendAsync(results);
        resultsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var resultsJson = JsonDocument.Parse(await resultsResponse.Content.ReadAsStringAsync());
        foreach (var item in resultsJson.RootElement.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            replies.Add(item.GetProperty("reply").GetString() ?? string.Empty);
        }

        AssertScaffoldGenerated(replies);
        AssertNoHostPath(replies);
    }

    [Fact]
    public void ArtifactReplyBuilders_UseRelativeNames()
    {
        var projectRoot = Path.Combine(_fixture.AccessRoot, "line", "builder-user", "projects", "demo");
        var packagePath = Path.Combine(_fixture.AccessRoot, "line", "builder-user", "documents", "demo-scaffold.zip");

        var scaffold = HighLevelCoordinator.BuildSystemScaffoldReply(new HighLevelSystemScaffoldResult
        {
            Success = true,
            ProjectRoot = projectRoot,
            PackageFilePath = packagePath
        });
        var code = HighLevelCoordinator.BuildCodeArtifactReply(new HighLevelCodeArtifactResult
        {
            Success = true,
            ProjectRoot = projectRoot,
            EntryFilePath = Path.Combine(projectRoot, "index.html"),
            PackageFilePath = packagePath
        });
        var failed = HighLevelCoordinator.BuildSystemScaffoldReply(new HighLevelSystemScaffoldResult
        {
            Success = false,
            Message = $"cannot write {Path.Combine(projectRoot, "frontend", "app.js")}"
        });

        scaffold.Should().Contain("project_folder: demo").And.Contain("package_file: demo-scaffold.zip");
        code.Should().Contain("project_folder: demo").And.Contain("entry_file: index.html");
        failed.Should().Contain("app.js");
        AssertNoHostPath(new[] { scaffold, code, failed });
    }

    private void AssertNoHostPath(IEnumerable<string> replies)
    {
        var root = _fixture.AccessRoot.TrimEnd('\\', '/');
        var forbidden = new[]
        {
            root,
            root.Replace('\\', '/'),
            Path.GetTempPath().TrimEnd('\\', '/'),
            Path.GetTempPath().TrimEnd('\\', '/').Replace('\\', '/')
        };

        foreach (var reply in replies)
        {
            foreach (var value in forbidden)
            {
                reply.Should().NotContainEquivalentOf(value, "高階回覆不得帶主機絕對路徑");
            }
        }
    }

    private static void CollectReplies(JsonElement data, List<string> replies)
    {
        if (data.TryGetProperty("reply", out var reply) && reply.ValueKind == JsonValueKind.String)
            replies.Add(reply.GetString() ?? string.Empty);

        if (data.TryGetProperty("follow_up_messages", out var followUps) && followUps.ValueKind == JsonValueKind.Array)
            replies.AddRange(followUps.EnumerateArray().Select(item => item.GetString() ?? string.Empty));
    }

    private T WithCoordinator<T>(Func<HighLevelCoordinator, T> action)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        return action(scope.ServiceProvider.GetRequiredService<HighLevelCoordinator>());
    }

    private static JsonElement GetProperty(JsonElement element, string camelCaseName)
    {
        if (element.TryGetProperty(camelCaseName, out var value))
            return value;

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, camelCaseName, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        throw new KeyNotFoundException(camelCaseName);
    }

    private static bool IsNullOrMissing(JsonElement element, string name)
        => !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

    private static string ReadPortalCookie(HttpResponseMessage response)
    {
        response.Headers.TryGetValues("Set-Cookie", out var values).Should().BeTrue();
        var cookie = values!.FirstOrDefault(value => value.StartsWith($"{PortalAuthService.SessionCookieName}=", StringComparison.Ordinal));
        cookie.Should().NotBeNullOrWhiteSpace();
        return cookie!.Split(';', 2)[0];
    }
}

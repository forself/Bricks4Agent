using System.Net.Http.Json;
using System.Text.Json;
using Broker.Services;
using Integration.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.Tests.Api;

public sealed class RequestWorkPackageTests(BrokerFixture fixture) : IClassFixture<BrokerFixture>
{
    private HighLevelCoordinator Coordinator => fixture.Factory.Services.GetRequiredService<HighLevelCoordinator>();
    private readonly string _user = $"work-{Guid.NewGuid():N}";

    private async Task<JsonElement> Send(string text, string? user = null)
    {
        using var json = await fixture.SendHighLevelLineTextAsync(text, user ?? _user);
        return json.RootElement.GetProperty("data").Clone();
    }

    private static string Token(JsonElement data)
    {
        foreach (var property in new[] { "draft", "created_task", "created_plan", "error" })
            if (data.TryGetProperty(property, out var element)) element.ValueKind.Should().Be(JsonValueKind.Null);
        var token = data.GetProperty("work_package_token").GetString()!;
        token.Should().MatchRegex("^[a-f0-9]{32}$");
        data.GetProperty("reply").GetString().Should().Contain("尚未派工").And.NotContain(token);
        return token;
    }

    [Fact]
    public async Task Nested_queries_are_approved_as_one_tree_and_run_in_display_order()
    {
        var pending = await Send("先（?bus 307；（?rail 板橋 高雄；?bus 262）），最後製作網站 #Example", _user);
        pending.GetProperty("error").GetString().Should().Be("production_disabled");
        await fixture.EnableLineProductionAsync(_user);
        var preview = await Send("先（?bus 307；（?rail 板橋 高雄；?bus 262）），最後製作網站 #Example");
        var token = Token(preview);
        preview.GetProperty("reply").GetString()!.Split('\n').Should().ContainInOrder(
            "待確認工作包｜共 4 步", "1.1 公車查詢：307", "1.2.1 臺鐵查詢：板橋 高雄", "1.2.2 公車查詢：262", "2 製作程式草稿：網站 #Example");
        Coordinator.GetLineDraft(_user).Should().BeNull();
        var result = await Send($"/工作包 {token} confirm");
        result.GetProperty("reply").GetString()!.Split('\n').Should().ContainInOrder(
            "步驟 1.1｜已處理", "步驟 1.2.1｜已處理", "步驟 1.2.2｜已處理", "步驟 2｜待核對");
        result.GetProperty("draft").GetProperty("projectName").GetString().Should().Be("Example");
        result.GetProperty("created_task").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Stale_cross_user_cancelled_and_edited_receipts_cannot_launch_a_draft()
    {
        await fixture.EnableLineProductionAsync(_user);
        var old = Token(await Send("/建立 網站 #Old"));
        var current = Token(await Send("/建立 網站 #Current"));
        current.Should().NotBe(old);
        (await Send($"/工作包 {old} confirm")).GetProperty("error").GetString().Should().Be("stale_work_package");
        (await Send($"/工作包 {current} confirm", "other-" + _user)).GetProperty("error").GetString().Should().Be("stale_work_package");
        (await Send($"/工作包 {current} confirm /建立 網站 #Other")).GetProperty("error").GetString().Should().Be("stale_work_package");
        (await Send($"/工作包 {current} cancel")).GetProperty("reply").GetString().Should().Contain("已取消");
        (await Send($"/工作包 {current} confirm")).GetProperty("error").GetString().Should().Be("stale_work_package");
        var another = Token(await Send("建立網站 #One"));
        (await Send("y")).GetProperty("error").GetString().Should().Be("no_pending_draft");
        (await Send($"/工作包 {another} confirm")).GetProperty("error").GetString().Should().Be("stale_work_package");
        Coordinator.GetLineDraft(_user).Should().BeNull();
    }

    [Fact]
    public async Task Rights_are_rechecked_before_execution_and_receipts_are_single_use()
    {
        await fixture.EnableLineProductionAsync(_user);
        var token = Token(await Send("製作網站 #First"));
        Coordinator.SetLineUserPermissions(_user, new HighLevelUserPermissionsPatch { AllowProduction = false });
        (await Send($"/工作包 {token} confirm")).GetProperty("error").GetString().Should().Be("production_disabled");
        Coordinator.SetLineUserPermissions(_user, new HighLevelUserPermissionsPatch { AllowProduction = true });
        (await Send($"/工作包 {token} confirm")).GetProperty("error").GetString().Should().Be("stale_work_package");
        var second = Token(await Send("製作網站 #Second"));
        var results = await Task.WhenAll(Send($"/工作包 {second} confirm"), Send($"/工作包 {second} confirm"));
        results.Count(r => r.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.Object).Should().Be(1);
        results.Count(r => r.TryGetProperty("error", out var error) && error.GetString() == "stale_work_package").Should().Be(1);
    }

    [Fact]
    public async Task Failure_inside_a_group_stops_the_entire_chain_before_drafting()
    {
        await fixture.EnableLineProductionAsync(_user);
        var gateway = fixture.Factory.Services.GetRequiredService<LineChatGatewayOptions>();
        var enabled = gateway.Enabled;
        try
        {
            gateway.Enabled = false;
            var token = Token(await Send("（回答第一題；回答第二題）；建立網站 #NotReached"));
            var result = await Send($"/工作包 {token} confirm");
            result.GetProperty("error").GetString().Should().Be("llm_disabled");
            result.GetProperty("reply").GetString().Should().Contain("步驟 1.1｜停止").And.NotContain("步驟 1.2");
            Coordinator.GetLineDraft(_user).Should().BeNull();
        }
        finally { gateway.Enabled = enabled; }
    }

    [Fact]
    public async Task A_question_slot_cannot_be_reinterpreted_as_a_command()
    {
        await fixture.EnableLineProductionAsync(_user);
        var preview = await Send("回答 /建立 網站 #NoDraft");
        preview.GetProperty("reply").GetString().Should().Contain("一般問答：/建立 網站 #NoDraft");
        var result = await Send($"/工作包 {Token(preview)} confirm");
        result.GetProperty("mode").GetString().Should().Be("conversation");
        Coordinator.GetLineDraft(_user).Should().BeNull();
        Token(await Send("?search 台灣；/建立 網站 #NoDraft"));
        (await Send("搜尋資料；（製作網站；搜尋新聞）")).GetProperty("error").GetString().Should().Be("review_boundary");
        (await Send("搜尋資料；（搜尋新聞；）")).GetProperty("error").GetString().Should().Be("invalid_work_package");
        (await Send("搜尋資料\n/建立 網站")).GetProperty("error").GetString().Should().Be("invalid_work_package");
        (await Send("/admin grant")).GetProperty("error").GetString().Should().Be("invalid_work_package");
    }

    [Fact]
    public async Task Portal_and_line_do_not_share_approval_authority_or_leak_the_token_in_history()
    {
        using var register = await fixture.Client.PostAsJsonAsync("/api/v1/portal/auth/register",
            new { user_id = _user, password = "integration-fixture-only", display_name = "Test" });
        register.EnsureSuccessStatusCode();
        var cookie = register.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        async Task<JsonElement> Portal(string? message)
        {
            using var request = message == null ? new HttpRequestMessage(HttpMethod.Get, "/api/v1/portal/results")
                : new HttpRequestMessage(HttpMethod.Post, "/api/v1/portal/commands") { Content = JsonContent.Create(new { message }) };
            request.Headers.Add("Cookie", cookie);
            using var response = await fixture.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("data").Clone();
        }

        var token = Token((await Portal("?bus 307")).GetProperty("result"));
        var command = $"/工作包 {token} confirm";
        (await Send(command)).GetProperty("error").GetString().Should().Be("stale_work_package");
        var result = await Portal(command);
        result.GetProperty("result").GetProperty("reply").GetString().Should().Contain("我還需要確認所在城市");
        result.GetRawText().Should().NotContain(token);
        (await Portal(null)).GetRawText().Should().NotContain(token);
    }
}

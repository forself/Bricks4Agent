using Bricks4Agent.Requests;
using Broker.Services;
using Xunit;

namespace Unit.Tests.Broker;

public sealed class RequestWorkPackageTests
{
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Receipt_is_bound_to_origin_and_effective_identity_and_expires_at_deadline()
    {
        var clock = new TestClock();
        var store = new PendingWorkPackages(clock);
        var owner = new PackageOwner(false, "line1", "account1");
        var package = RequestWorkPackage.Slot("search", "臺北");
        var token = store.Offer(owner, package)!;
        Assert.Null(store.Take(owner with { Portal = true }, token));
        Assert.Null(store.Take(owner with { User = "account2" }, token));
        Assert.Null(store.Take(owner with { Sender = "line2" }, token));
        clock.Now = clock.Now.AddMinutes(10);
        Assert.Null(store.Take(owner, token));
        var replacement = store.Offer(owner, package)!;
        Assert.NotEqual(token, replacement);
        Assert.Same(package, store.Take(owner, replacement));
        Assert.Null(store.Take(owner, replacement));
    }

    [Fact]
    public void Forged_or_malformed_output_is_not_an_executable_package()
    {
        static void Reject(params RequestPart[] parts) =>
            Assert.Throws<FormatException>(() => RequestWorkPackage.Validate(parts, _ => "code_gen"));
        Reject();
        Reject(new RequestPart(0, "sequence", ""));
        Reject(new RequestPart(0, "sequence", "untrusted"), new(1, "query", "data"));
        Reject(new RequestPart(0, "search", "合法"), new(1, "question", "不能是子節點"));
        Reject(new RequestPart(0, "question", "ok"), new(0, "shell", "not allowed"));
        Reject(new RequestPart(0, "question", "ok"), new(0, "confirm", "token"));
        Reject(new RequestPart(0, "site_rebuild", "cannot select a worker"));
        Reject(new RequestPart(0, "video", "11秒 海面"));
        Reject(new RequestPart(0, "image", "客廳\u202e場景"));
        Reject(new RequestPart(0, "question", "x\ny"));
        Reject(new RequestPart(0, "search", "a"), new(-1, "search", "b"));
        Reject(Enumerable.Range(0, 6).Select(d => new RequestPart(d, "sequence", ""))
            .Append(new(6, "search", "too deep")).ToArray());
        Reject(Enumerable.Repeat(new RequestPart(0, "search", "too many"), 65).ToArray());
    }

    [Fact]
    public void Long_chains_show_every_leaf_and_draft_phases_come_from_the_real_template()
    {
        var text = string.Join('；', Enumerable.Range(1, 40).Select(i => $"查詢台北{i}")) + "；（搜尋資料；建立完整系統雛形）";
        var package = RequestWorkPackage.Parse(text, _ => "system_scaffold");
        Assert.Equal(42, package.Leaves.Count());
        Assert.Contains("40 網頁搜尋：台北40", package.Preview);
        Assert.Contains("41.2 系統雛形草稿：完整系統雛形", package.Preview);
        Assert.Contains("41.2.6 預定階段：交付成果", package.Preview);
        Assert.DoesNotContain("已派工", package.Preview);
    }
}

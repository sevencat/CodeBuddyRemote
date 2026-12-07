using System.Text.Json.Nodes;
using Cbr.Protocol;
using Xunit;

namespace Cbr.Host.Tests;

/// <summary>
/// attach 快照分页：最新的那一页给 attach，更早的拿游标一页页往回要；一页装不下就按字节截断，绝不超帧上限。
/// </summary>
public sealed class ConversationPageTests
{
    [Fact]
    public void LatestPageComesFirstWithCursorForOlder()
    {
        var messages = Messages(10);
        var result = Page(messages, before: null, limit: 4);

        Assert.Equal(["m-6", "m-7", "m-8", "m-9"], Ids(result));
        Assert.True(result.Snapshot.HasMore);
        Assert.Equal("m-6", result.Snapshot.Before);
        Assert.Equal(10, result.Snapshot.Total);
    }

    [Fact]
    public void CursorWalksBackwardsUntilTheStart()
    {
        var messages = Messages(10);

        var second = Page(messages, before: "m-6", limit: 4);
        Assert.Equal(["m-2", "m-3", "m-4", "m-5"], Ids(second));
        Assert.Equal("m-2", second.Snapshot.Before);

        var third = Page(messages, before: "m-2", limit: 4);
        Assert.Equal(["m-0", "m-1"], Ids(third));
        Assert.False(third.Snapshot.HasMore);
        Assert.Null(third.Snapshot.Before);
    }

    [Fact]
    public void NoCursorWithShortConversationReturnsEverything()
    {
        var result = Page(Messages(3), before: null, limit: null);

        Assert.Equal(["m-0", "m-1", "m-2"], Ids(result));
        Assert.False(result.Snapshot.HasMore);
        Assert.Null(result.Snapshot.Before);
    }

    [Fact]
    public void UnknownCursorDoesNotRewind()
    {
        // 游标对不上（消息被裁掉了）：给空页，不猜位置，免得来回要看同一段。
        var result = Page(Messages(5), before: "m-nope", limit: 2);

        Assert.Empty(result.Snapshot.Messages);
        Assert.False(result.Snapshot.HasMore);
    }

    [Fact]
    public void OversizedPageIsTrimmedToTheFrameBudget()
    {
        // 每条 64 KiB 左右，50 条远超过一帧：只留装得下的那几条（最新的留在后面）。
        var big = new string('x', 64 * 1024);
        var messages = new JsonArray([.. Enumerable.Range(0, 50).Select(index => Message($"m-{index:D2}", big))]);

        var result = Page(messages, before: null, limit: null);

        var bytes = result.Snapshot.Messages.Sum(message => message!.ToJsonString().Length);
        Assert.InRange(bytes, 1, ConversationPage.MaxFrameBytes);
        Assert.True(result.Snapshot.HasMore);
        Assert.NotEmpty(result.Snapshot.Messages);
        // 截掉的是最前面那几条，留下的是最新的；游标指向这一页的第一条。
        Assert.Equal("m-49", Ids(result)[^1]);
        Assert.Equal(Ids(result)[0], result.Snapshot.Before);
        Assert.Equal(50, result.Snapshot.Total);
    }

    private static ConversationAttachResult Page(JsonArray messages, string? before, int? limit)
    {
        var result = new ConversationAttachResult { Snapshot = new ConversationSnapshot() };
        ConversationPage.Fill(result, messages, before, limit);
        return result;
    }

    private static List<string> Ids(ConversationAttachResult result) =>
        [.. result.Snapshot.Messages.Select(message => message!["id"]!.GetValue<string>())];

    private static JsonArray Messages(int count) => new([.. Enumerable.Range(0, count).Select(index => Message($"m-{index}", $"第 {index} 条"))]);

    private static JsonObject Message(string id, string content) => new()
    {
        ["id"] = id,
        ["messageType"] = "assistant",
        ["content"] = content,
    };
}

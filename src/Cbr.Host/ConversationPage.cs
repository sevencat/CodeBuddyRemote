using System.Text.Json.Nodes;
using Cbr.Protocol;

namespace Cbr.Host;

/// <summary>
/// 把一个会话的整份快照切成一段段能装进一帧的：最新的那一页给 attach，更早的用游标一页页往回要。
/// </summary>
/// <remarks>
/// 以前整份快照塞进一个回答，长会话轻松超过单帧上限（1 MiB 密文记录），attach 直接报错。
/// 现在按游标定位：<c>before</c> 是要的窗口右边界的下一条消息 id（不含），空表示最新的一页。
/// </remarks>
internal static class ConversationPage
{
    /// <summary>一页最多多少条。再大的消息由帧压缩和下面的字节上限兜着。</summary>
    public const int DefaultLimit = 50;

    public const int MaxLimit = 200;

    /// <summary>单条消息 + 外壳允许的最大字节；比密文记录上限留一点余量。</summary>
    public const int MaxFrameBytes = 512 * 1024;

    /// <summary>按请求切一页历史；没消息时返回空页。<paramref name="before"/> 找不到就不往前翻。</summary>
    public static void Fill(ConversationAttachResult result, JsonArray messages, string? before, int? limit)
    {
        var size = limit is > 0 ? Math.Min(limit.Value, MaxLimit) : DefaultLimit;
        var total = messages.Count;

        // end 是要的这一页的右边界（不含）。没给游标就是从最新往回看；游标没对上就不翻，免得错位。
        var end = total;
        if (!string.IsNullOrEmpty(before))
        {
            end = IndexOf(messages, before);
            if (end < 0) end = 0;
        }

        var start = Math.Max(0, end - size);
        // 第一页顺手带上状态：更早的页只是历史，状态得是当前那一刻的。
        var latest = string.IsNullOrEmpty(before);

        for (var index = start; index < end; index++) result.Snapshot.Messages.Add(messages[index]?.DeepClone());

        result.Snapshot.Total = total;
        result.Snapshot.HasMore = start > 0;
        result.Snapshot.Before = start > 0 ? IdOf(messages[start]) : null;

        TrimToFit(result);
    }

    /// <summary>从最前面扔消息直到这一页装得下：宁可这一页少几条，也不能整页发不出去。</summary>
    private static void TrimToFit(ConversationAttachResult result)
    {
        var messages = result.Snapshot.Messages;
        var total = 0;
        for (var index = 0; index < messages.Count; index++) total += LengthOf(messages[index]);

        var drop = 0;
        while (total > MaxFrameBytes && drop < messages.Count - 1)
        {
            total -= LengthOf(messages[drop]);
            drop++;
        }

        if (drop == 0) return;
        messages.RemoveRange(0, drop);
        result.Snapshot.HasMore = true;
        result.Snapshot.Before = IdOf(messages[0]);
    }

    private static int LengthOf(JsonNode? message) => message?.ToJsonString().Length + 1 ?? 5;

    private static int IndexOf(JsonArray messages, string id)
    {
        for (var index = 0; index < messages.Count; index++)
        {
            if (string.Equals(IdOf(messages[index]), id, StringComparison.Ordinal)) return index;
        }
        return -1;
    }

    private static string? IdOf(JsonNode? message) =>
        message is JsonObject item && item["id"] is JsonValue value && value.TryGetValue<string>(out var id) ? id : null;
}

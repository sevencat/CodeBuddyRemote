using System.Text.Json.Nodes;
using Cbr.Desktop.Models;

namespace Cbr.Desktop.Timeline;

/// <summary>
/// 把 IDE 桥接的消息 JSON 灌进会话模型。
/// </summary>
/// <remarks>
/// 消息形状（实测自 CodeBuddy IDE 的命名管道）：
/// <code>
/// message = { id, messageType: "user"|"assistant"|"system", content: string | part[] }
/// part    = { type: "text", text } | { type: "tool-call", tool: { id, name, status, args } }
/// </code>
/// 增量推送 <c>conversation/messages</c> 带 <c>reset</c> 和 <c>ops</c>（upsert / remove），流式输出会反复
/// upsert 同一条消息，所以这里必须原地更新而不是追加。
/// </remarks>
public static class TimelineMapper
{
    /// <summary>整体重放前调用：清掉旧内容，避免 reset 后出现重复消息。</summary>
    public static void Reset(SessionModel session)
    {
        session.Items.Clear();
        session.NotifyChanged();
    }

    /// <summary>一条消息整体落到时间线上：存在就替换内容，不存在就按顺序插入。</summary>
    public static TimelineItem? Upsert(SessionModel session, JsonObject message, bool streaming = false)
    {
        var id = message["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var text) ? text : null;
        if (string.IsNullOrEmpty(id)) return null;

        var role = message["messageType"] is JsonValue roleValue && roleValue.TryGetValue<string>(out var kind) ? kind : "assistant";

        var existing = session.Items.FirstOrDefault(item => item.Id == id);
        if (existing is null)
        {
            existing = new TimelineItem { Id = id, Role = role };
            if (existing.IsSystem) existing.DividerText = DividerTextOf(id);
            session.Items.Add(existing);
        }

        existing.Parts.Clear();
        existing.Parts.AddRange(ParseContent(message["content"]));
        existing.Streaming = streaming || (role == "assistant" && message["pending"] is JsonValue pending && pending.TryGetValue<bool>(out var flag) && flag);

        session.NotifyChanged();
        return existing;
    }

    public static void Remove(SessionModel session, string id)
    {
        if (session.Items.RemoveAll(item => item.Id == id) > 0) session.NotifyChanged();
    }

    /// <summary>content 可能是整段字符串（用户消息），也可能是片段数组（助手消息）。</summary>
    public static List<MessagePart> ParseContent(JsonNode? content)
    {
        var parts = new List<MessagePart>();

        if (content is JsonValue value)
        {
            var plain = value.TryGetValue<string>(out var text) ? text : "";
            if (!string.IsNullOrWhiteSpace(plain)) parts.Add(new TextPart(plain));
            return parts;
        }

        if (content is not JsonArray blocks) return parts;

        foreach (var block in blocks)
        {
            if (block is not JsonObject part) continue;

            switch (part["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var type) ? type : null)
            {
                case "text":
                    var text = part["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var body) ? body : "";
                    if (!string.IsNullOrWhiteSpace(text)) parts.Add(new TextPart(text.Trim()));
                    break;

                case "tool-call" when part["tool"] is JsonObject tool:
                    parts.Add(new ToolCallPart(new ToolCallInfo
                    {
                        Id = tool["id"] is JsonValue toolId && toolId.TryGetValue<string>(out var id) ? id : "",
                        Name = tool["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var name) ? name : "tool",
                        Status = tool["status"] is JsonValue statusValue && statusValue.TryGetValue<string>(out var status) ? status : "executed",
                        Args = tool["args"]?.DeepClone() as JsonObject,
                    }));
                    break;

                // reasoning 只留一行标签：思考正文往往很长，摊开会把真正的进展挤没。
                case "reasoning":
                    parts.Add(new TextPart("深度思考"));
                    break;
            }
        }

        return parts;
    }

    /// <summary>系统消息在时间线上是一条分隔条；压缩分隔的 id 形如 compact-divider-*。</summary>
    public static string DividerTextOf(string id) =>
        id.StartsWith("compact-divider", StringComparison.Ordinal) ? "上下文已压缩" : "系统";
}

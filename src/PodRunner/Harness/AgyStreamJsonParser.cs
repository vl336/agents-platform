using System.Text;
using System.Text.Json;

namespace PodRunner.Harness;

public enum AgyStreamEventKind
{
    Log = 0,
    ProgressLog = 1,
    AssistantText = 2,
    TurnResult = 3,
    Error = 4
}

public sealed record AgyStreamEvent(
    AgyStreamEventKind Kind,
    string? Text = null,
    bool IsError = false,
    string? ErrorMessage = null,
    bool IsDelta = false,
    string? ToolProgress = null,
    string? SessionId = null);

/// <summary>
/// Formats NDJSON user turns and parses NDJSON output events for
/// <c>agy --output-format stream-json --input-format stream-json</c>.
/// </summary>
public static class AgyStreamJsonParser
{
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static string FormatUserTurnNdjson(string prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        var payload = new
        {
            @event = "user",
            message = new
            {
                role = "user",
                content = prompt
            }
        };

        return JsonSerializer.Serialize(payload, CompactJsonOptions);
    }

    public static AgyStreamEvent? ParseLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return new AgyStreamEvent(AgyStreamEventKind.Log, Text: trimmed);
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new AgyStreamEvent(AgyStreamEventKind.Log, Text: trimmed);
            }

            var type = (GetString(root, "event") ?? GetString(root, "type"))?.ToLowerInvariant();
            var parsed = type switch
            {
                "result" or "turn_complete" or "done" or "final" => ParseTurnResult(root),
                "error" => ParseError(root, trimmed),
                "content_block_delta" or "delta" => ParseAssistantOrProgress(root, trimmed, isDelta: true),
                "assistant" or "message" or "text" => ParseAssistantOrProgress(root, trimmed, isDelta: false),
                "user" => new AgyStreamEvent(AgyStreamEventKind.ProgressLog, Text: "[user] turn accepted"),
                "tool_use" or "tool_call" => ParseToolEvent(root, "tool"),
                "tool_result" => ParseToolEvent(root, "tool_result"),
                "thinking" or "status" or "system" or "init" => ParseStatusEvent(root, type),
                _ => new AgyStreamEvent(AgyStreamEventKind.Log, Text: trimmed)
            };

            if (parsed.SessionId is null && ExtractSessionId(root) is { } fallbackSessionId)
            {
                return parsed with { SessionId = fallbackSessionId };
            }

            return parsed;
        }
        catch (JsonException)
        {
            return new AgyStreamEvent(AgyStreamEventKind.Log, Text: trimmed);
        }
    }

    private static AgyStreamEvent ParseTurnResult(JsonElement root)
    {
        var payload = root;
        var isNestedResult = false;
        if (TryGetPropertyIgnoreCase(root, "result", out var resultElem) && resultElem.ValueKind == JsonValueKind.Object)
        {
            payload = resultElem;
            isNestedResult = true;
        }

        var isError = GetBool(payload, "is_error") == true ||
                      string.Equals(GetString(payload, "status"), "error", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(GetString(payload, "status"), "failed", StringComparison.OrdinalIgnoreCase);

        var errorText = ExtractErrorText(payload) ?? (isNestedResult ? ExtractErrorText(root) : null);
        if (!string.IsNullOrWhiteSpace(errorText))
        {
            isError = true;
        }

        var sessionId = ExtractSessionId(payload) ?? (isNestedResult ? ExtractSessionId(root) : null);

        var text = GetString(payload, "response")
                   ?? ExtractText(payload)
                   ?? (isNestedResult ? ExtractText(root) : null);
        if (isError)
        {
            return new AgyStreamEvent(
                AgyStreamEventKind.TurnResult,
                Text: text,
                IsError: true,
                ErrorMessage: errorText ?? text ?? "agy reported an error result.",
                SessionId: sessionId);
        }

        return new AgyStreamEvent(
            AgyStreamEventKind.TurnResult,
            Text: text,
            IsError: false,
            SessionId: sessionId);
    }

    private static AgyStreamEvent ParseError(JsonElement root, string rawLine)
    {
        var errorText = ExtractErrorText(root) ?? ExtractText(root) ?? rawLine;
        return new AgyStreamEvent(
            AgyStreamEventKind.Error,
            IsError: true,
            ErrorMessage: errorText);
    }

    private static AgyStreamEvent ParseAssistantOrProgress(JsonElement root, string rawLine, bool isDelta)
    {
        var text = ExtractText(root);
        var toolSummary = ExtractToolUsesFromMessage(root);

        if (isDelta ? !string.IsNullOrEmpty(text) : !string.IsNullOrWhiteSpace(text))
        {
            return new AgyStreamEvent(
                AgyStreamEventKind.AssistantText,
                Text: text,
                IsDelta: isDelta,
                ToolProgress: toolSummary);
        }

        if (!string.IsNullOrWhiteSpace(toolSummary))
        {
            return new AgyStreamEvent(AgyStreamEventKind.ProgressLog, Text: toolSummary);
        }

        return new AgyStreamEvent(AgyStreamEventKind.Log, Text: rawLine);
    }

    private static AgyStreamEvent ParseToolEvent(JsonElement root, string label)
    {
        var name = GetString(root, "name")
                   ?? GetString(root, "tool")
                   ?? GetString(root, "tool_name")
                   ?? "unknown";
        var status = GetString(root, "status");
        var detail = string.IsNullOrWhiteSpace(status)
            ? $"[{label}] {name}"
            : $"[{label}] {name} ({status})";

        return new AgyStreamEvent(AgyStreamEventKind.ProgressLog, Text: detail);
    }

    private static AgyStreamEvent ParseStatusEvent(JsonElement root, string type)
    {
        var text = GetString(root, "message")
                   ?? GetString(root, "text")
                   ?? GetString(root, "status")
                   ?? GetString(root, "subtype")
                   ?? type;
        var sessionId = ExtractSessionId(root);

        return new AgyStreamEvent(
            AgyStreamEventKind.ProgressLog,
            Text: $"[{type}] {text}",
            SessionId: sessionId);
    }

    private static string? ExtractSessionId(JsonElement obj)
    {
        var raw = GetString(obj, "conversation_id")
                  ?? GetString(obj, "conversationId")
                  ?? GetString(obj, "session_id")
                  ?? GetString(obj, "sessionId");

        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    private static string? ExtractText(JsonElement root)
    {
        if (TryGetPropertyIgnoreCase(root, "delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
        {
            var deltaText = GetString(delta, "text") ?? GetString(delta, "content");
            if (!string.IsNullOrEmpty(deltaText))
            {
                return deltaText;
            }
        }

        var direct = GetString(root, "result")
                     ?? GetString(root, "text");
        if (!string.IsNullOrEmpty(direct))
        {
            return direct;
        }

        if (TryGetPropertyIgnoreCase(root, "content", out var contentElem))
        {
            var extracted = ExtractContentElement(contentElem);
            if (!string.IsNullOrEmpty(extracted))
            {
                return extracted;
            }
        }

        if (TryGetPropertyIgnoreCase(root, "message", out var msgElem))
        {
            if (msgElem.ValueKind == JsonValueKind.String)
            {
                return msgElem.GetString();
            }

            if (msgElem.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(msgElem, "content", out var msgContent))
                {
                    var extracted = ExtractContentElement(msgContent);
                    if (!string.IsNullOrEmpty(extracted))
                    {
                        return extracted;
                    }
                }

                var msgText = GetString(msgElem, "text");
                if (!string.IsNullOrEmpty(msgText))
                {
                    return msgText;
                }
            }
        }

        return null;
    }

    private static string? ExtractContentElement(JsonElement elem)
    {
        if (elem.ValueKind == JsonValueKind.String)
        {
            return elem.GetString();
        }

        if (elem.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var item in elem.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    sb.Append(item.GetString());
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var blockType = GetString(item, "type");
                    if (string.IsNullOrEmpty(blockType) ||
                        string.Equals(blockType, "text", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(blockType, "output_text", StringComparison.OrdinalIgnoreCase))
                    {
                        var text = GetString(item, "text") ?? GetString(item, "content");
                        if (!string.IsNullOrEmpty(text))
                        {
                            sb.Append(text);
                        }
                    }
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        return null;
    }

    private static string? ExtractToolUsesFromMessage(JsonElement root)
    {
        if (!TryGetPropertyIgnoreCase(root, "message", out var msgElem) ||
            msgElem.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(msgElem, "content", out var contentElem) ||
            contentElem.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var toolNames = new List<string>();
        foreach (var item in contentElem.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                var blockType = GetString(item, "type");
                if (string.Equals(blockType, "tool_use", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(blockType, "tool_call", StringComparison.OrdinalIgnoreCase))
                {
                    var name = GetString(item, "name") ?? "unknown";
                    toolNames.Add(name);
                }
            }
        }

        return toolNames.Count > 0
            ? $"[tool] {string.Join(", ", toolNames)}"
            : null;
    }

    private static string? ExtractErrorText(JsonElement root)
    {
        if (TryGetPropertyIgnoreCase(root, "error", out var errorElem))
        {
            if (errorElem.ValueKind == JsonValueKind.String)
            {
                return errorElem.GetString();
            }

            if (errorElem.ValueKind == JsonValueKind.Object)
            {
                return GetString(errorElem, "message")
                       ?? GetString(errorElem, "detail")
                       ?? errorElem.GetRawText();
            }
        }

        return GetString(root, "error_message") ?? GetString(root, "errorMessage");
    }

    private static string? GetString(JsonElement obj, string propertyName)
    {
        if (TryGetPropertyIgnoreCase(obj, propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static bool? GetBool(JsonElement obj, string propertyName)
    {
        if (TryGetPropertyIgnoreCase(obj, propertyName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.True) return true;
            if (prop.ValueKind == JsonValueKind.False) return false;
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}

using System.Text;
using System.Text.Json;

namespace PCSteward.Domain;

/// <summary>
/// ADR-028 addendum A3 (proposed with ADR-038; owner choice 2026-12-08: "Claude (Anthropic API)"): the Anthropic Messages API body.
/// Fields: model, the output limit, the fixed instructions as <c>system</c>, the approved input as the one user message and, when
/// the profile sets one, its effort under <c>output_config</c>. No tools, tool choice, metadata, user identifier, prompt-cache
/// marker, thread, container, stream or beta field is ever written. Thinking is left to the model's default, because Claude Opus 5.5
/// refuses a request that turns it off; the effort bounds it.
/// </summary>
public sealed class AnthropicMessagesWireFormat : IAdvisoryAiWireFormat
{
    /// <summary>The API version every request names, sent as the fixed <c>anthropic-version</c> header.</summary>
    public const string ApiVersion = "2026-10-21";

    public static AnthropicMessagesWireFormat Instance { get; } = new();

    private AnthropicMessagesWireFormat()
    {
    }

    public byte[] SerializeBody(AdvisoryAiModelProfile model, AdvisoryAiLimits limits, string instructions, string inputText)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(instructions);
        ArgumentNullException.ThrowIfNull(inputText);
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, AdvisoryAiInputText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model.ModelId);
            writer.WriteNumber("max_tokens", limits.MaximumOutputTokens);
            writer.WriteString("system", instructions);
            writer.WriteStartArray("messages");
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteString("content", inputText);
            writer.WriteEndObject();
            writer.WriteEndArray();
            if (model.ReasoningEffort is string effort)
            {
                writer.WriteStartObject("output_config");
                writer.WriteString("effort", effort);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    public AdvisoryAiResponse Read(ReadOnlySpan<byte> body, AdvisoryAiApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        AdvisoryAiRequestPreview preview = approval.Preview;
        return AnthropicMessagesReader.Read(body, preview.Model.ModelId, AdvisoryAiResponseReader.AdmittedBytes(approval), preview.InputTokenUpperBound,
            preview.Limits.MaximumOutputTokens);
    }
}

/// <summary>
/// ADR-028 addendum A3: reads one Anthropic Messages API body strictly and boundedly. It refuses anything over the admitted size,
/// deeper than needed, not a <c>message</c>, for another model, or with any content block other than <c>text</c> and
/// <c>thinking</c> (a tool call, server tool result or anything new is never trusted). The answer is the text blocks joined; thinking
/// is never shown. Usage is reliable only when every count is present, a plain non-negative number and within the approved bounds,
/// and no prompt cache was written or read (the request never asks for one).
/// </summary>
public static class AnthropicMessagesReader
{
    public static AdvisoryAiResponse Read(ReadOnlySpan<byte> body, string expectedModel, long maximumBytes, long approvedInputTokens, long approvedOutputTokens)
    {
        ArgumentNullException.ThrowIfNull(expectedModel);
        if (body.Length > maximumBytes) return AdvisoryAiResponse.Malformed(AdvisoryAiMalformedReason.TooLarge) with { UsageAboveApprovedBounds = true };
        try
        {
            if (!AdvisoryAiResponseReader.DecodesInFull(body)) return AdvisoryAiResponseReader.Undecodable;
            using JsonDocument document = JsonDocument.Parse(body.ToArray(),
                new JsonDocumentOptions { MaxDepth = AdvisoryAiResponseReader.MaximumDepth, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            return Read(document.RootElement, expectedModel, approvedInputTokens, approvedOutputTokens);
        }
        catch (JsonException)
        {
            return AdvisoryAiResponse.Malformed(AdvisoryAiMalformedReason.NotJson);
        }
    }

    private static AdvisoryAiResponse Read(JsonElement root, string expectedModel, long approvedInputTokens, long approvedOutputTokens)
    {
        if (root.ValueKind != JsonValueKind.Object) return AdvisoryAiResponse.Malformed(AdvisoryAiMalformedReason.NotAResponseObject);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return AdvisoryAiResponse.Malformed(AdvisoryAiMalformedReason.DuplicateProperty);
        }
        (AdvisoryAiUsage? usage, bool usageReliable, bool aboveBounds, long? cacheWrite) = Usage(root, approvedInputTokens, approvedOutputTokens);
        AdvisoryAiResponse Malformed(AdvisoryAiMalformedReason reason) =>
            AdvisoryAiResponse.Malformed(reason) with { Usage = usage, UsageAboveApprovedBounds = aboveBounds, CacheWriteTokens = cacheWrite };

        if (!root.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String || type.GetString() != "message")
            return Malformed(AdvisoryAiMalformedReason.NotAResponseObject);
        if (!root.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String || id.GetString() is not string idText ||
            idText.Length is 0 or > AdvisoryAiResponseReader.MaximumIdLength) return Malformed(AdvisoryAiMalformedReason.MissingOrInvalidId);
        if (!root.TryGetProperty("model", out JsonElement model) || model.ValueKind != JsonValueKind.String || !string.Equals(model.GetString(), expectedModel, StringComparison.Ordinal))
            return Malformed(AdvisoryAiMalformedReason.ModelMismatch);
        if (!root.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() > AdvisoryAiResponseReader.MaximumOutputItems)
            return Malformed(AdvisoryAiMalformedReason.UnexpectedOutputItem);

        StringBuilder text = new();
        foreach (JsonElement block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("type", out JsonElement blockType) || blockType.ValueKind != JsonValueKind.String)
                return Malformed(AdvisoryAiMalformedReason.UnexpectedOutputItem);
            switch (blockType.GetString())
            {
                case "thinking":
                case "redacted_thinking":
                    continue;
                case "text":
                    if (!block.TryGetProperty("text", out JsonElement value) || value.ValueKind != JsonValueKind.String) return Malformed(AdvisoryAiMalformedReason.InvalidOutputText);
                    text.Append(value.GetString());
                    continue;
                case "tool_use":
                case "server_tool_use":
                    return Malformed(AdvisoryAiMalformedReason.ToolsPresent);
                default:
                    return Malformed(AdvisoryAiMalformedReason.UnexpectedOutputItem);
            }
        }

        string? stop = root.TryGetProperty("stop_reason", out JsonElement stopReason) && stopReason.ValueKind == JsonValueKind.String ? stopReason.GetString() : null;
        (AdvisoryAiAnswerStatus status, AdvisoryAiIncompleteReason incomplete) = stop switch
        {
            "end_turn" or "stop_sequence" => (AdvisoryAiAnswerStatus.Completed, AdvisoryAiIncompleteReason.None),
            "max_tokens" or "model_context_window_exceeded" => (AdvisoryAiAnswerStatus.Incomplete, AdvisoryAiIncompleteReason.OutputLimit),
            "refusal" => (AdvisoryAiAnswerStatus.Refused, AdvisoryAiIncompleteReason.None),
            "pause_turn" => (AdvisoryAiAnswerStatus.Incomplete, AdvisoryAiIncompleteReason.Other),
            "tool_use" => (AdvisoryAiAnswerStatus.Malformed, AdvisoryAiIncompleteReason.None),
            _ => (AdvisoryAiAnswerStatus.Malformed, AdvisoryAiIncompleteReason.None),
        };
        if (status == AdvisoryAiAnswerStatus.Malformed) return Malformed(stop == "tool_use" ? AdvisoryAiMalformedReason.ToolsPresent : AdvisoryAiMalformedReason.UnknownStatus);
        return new AdvisoryAiResponse(status, incomplete, AdvisoryAiMalformedReason.None, idText, status == AdvisoryAiAnswerStatus.Refused ? null : text.ToString(),
            usage, usageReliable, aboveBounds) { CacheWriteTokens = cacheWrite };
    }

    private static (AdvisoryAiUsage? Usage, bool Reliable, bool AboveBounds, long? CacheWrite) Usage(JsonElement root, long approvedInputTokens, long approvedOutputTokens)
    {
        if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object) return (null, false, false, null);
        static long? Count(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long count) && count >= 0 ? count : null;
        static bool Absent(JsonElement parent, string name) => !parent.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null;

        long? input = Count(usage, "input_tokens");
        long? output = Count(usage, "output_tokens");
        long? cacheWrite = Count(usage, "cache_creation_input_tokens");
        long? cacheRead = Count(usage, "cache_read_input_tokens");
        bool cacheWriteOk = cacheWrite is not null || Absent(usage, "cache_creation_input_tokens");
        bool cacheReadOk = cacheRead is not null || Absent(usage, "cache_read_input_tokens");
        if (input is null || output is null || !cacheWriteOk || !cacheReadOk) return (null, false, true, cacheWrite);

        long allInput = checked(input.Value + (cacheWrite ?? 0) + (cacheRead ?? 0));
        bool above = allInput > approvedInputTokens || output.Value > approvedOutputTokens;
        // The request never asks for a prompt cache, so any cache write or read departs from what was priced.
        bool reliable = !above && (cacheWrite ?? 0) == 0 && (cacheRead ?? 0) == 0;
        AdvisoryAiUsage counts = new(allInput, cacheRead ?? 0, output.Value, 0, checked(allInput + output.Value));
        return (counts, reliable, above, cacheWrite);
    }
}

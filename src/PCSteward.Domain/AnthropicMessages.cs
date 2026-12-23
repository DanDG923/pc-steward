using System.Text;
using System.Text.Json;

namespace PCSteward.Domain;

/// <summary>
/// ADR-028 addendum A3 (proposed with ADR-038; owner choice 2026-12-08: "Claude (Anthropic API)"): the Anthropic Messages API body.
/// Fields: model, the output limit, the fixed instructions as <c>system</c>, the approved input as the one user message and, when
/// the profile sets one, its effort under <c>output_config</c>. Except in <see cref="SerializeSearchBody"/>, no tools, tool choice, metadata, user identifier, prompt-cache
/// marker, thread, container, stream or beta field is ever written. Thinking is left to the model's default, because Claude Opus 5.6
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

    /// <summary>
    /// FR-AIV-12 (addendum A3, revision 5): the web-search version check's body, and the only one that carries a tool. It adds the
    /// provider's web search tool with its fixed cap and blocked sites, and the closed answer schema; everything else is as above.
    /// </summary>
    internal static byte[] SerializeSearchBody(AdvisoryAiModelProfile model, int maximumOutputTokens, string inputText)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, AdvisoryAiInputText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model.ModelId);
            writer.WriteNumber("max_tokens", maximumOutputTokens);
            writer.WriteString("system", AiVersionSearchTerms.Instructions);
            writer.WriteStartArray("messages");
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteString("content", inputText);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteStartArray("tools");
            writer.WriteStartObject();
            writer.WriteString("type", AiVersionSearchTerms.ToolType);
            writer.WriteString("name", AiVersionSearchTerms.ToolName);
            writer.WriteNumber("max_uses", AiVersionSearchTerms.MaximumSearches);
            writer.WriteStartArray("blocked_domains");
            foreach (string domain in AiVersionSearchTerms.BlockedDomains) writer.WriteStringValue(domain);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteStartObject("output_config");
            writer.WriteString("effort", model.ReasoningEffort);
            writer.WriteStartObject("format");
            writer.WriteString("type", "json_schema");
            writer.WritePropertyName("schema");
            writer.WriteRawValue(AiVersionSearchTerms.AnswerSchema);
            writer.WriteEndObject();
            writer.WriteEndObject();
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
/// <c>thinking</c> (a tool call, server tool result or anything new is never trusted; <see cref="ReadSearch"/> also reads the web search tool's own blocks). The answer is the text blocks joined; thinking
/// is never shown. Usage is reliable only when every count is present, a plain non-negative number and within the approved bounds,
/// and no prompt cache was written or read (the request never asks for one).
/// </summary>
public static class AnthropicMessagesReader
{
    public static AdvisoryAiResponse Read(ReadOnlySpan<byte> body, string expectedModel, long maximumBytes, long approvedInputTokens, long approvedOutputTokens) =>
        Read(body, expectedModel, maximumBytes, approvedInputTokens, approvedOutputTokens, 0);

    /// <summary>
    /// FR-AIV-12: reads the reply to one search request, as strictly, with three differences. The web search tool's own blocks are
    /// allowed and their pages listed in <see cref="AdvisoryAiResponse.SearchResults"/>. The answer is the last text block only, because
    /// earlier ones are remarks between searches. And the provider may use its own prompt cache between searches, so cache counts are
    /// priced (<see cref="AdvisoryAiResponse.Extra"/>) instead of refused; the input count has no stated maximum, so the charge against
    /// the reservation is what stops an unexpected one.
    /// </summary>
    public static AdvisoryAiResponse ReadSearch(ReadOnlySpan<byte> body, string expectedModel, long maximumBytes, long approvedOutputTokens, int maximumSearches)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSearches, 1);
        return Read(body, expectedModel, maximumBytes, long.MaxValue, approvedOutputTokens, maximumSearches);
    }

    private static AdvisoryAiResponse Read(ReadOnlySpan<byte> body, string expectedModel, long maximumBytes, long approvedInputTokens, long approvedOutputTokens, int maximumSearches)
    {
        ArgumentNullException.ThrowIfNull(expectedModel);
        if (body.Length > maximumBytes) return AdvisoryAiResponse.Malformed(AdvisoryAiMalformedReason.TooLarge) with { UsageAboveApprovedBounds = true };
        try
        {
            if (!AdvisoryAiResponseReader.DecodesInFull(body)) return AdvisoryAiResponseReader.Undecodable;
            using JsonDocument document = JsonDocument.Parse(body.ToArray(),
                new JsonDocumentOptions { MaxDepth = AdvisoryAiResponseReader.MaximumDepth, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            return Read(document.RootElement, expectedModel, approvedInputTokens, approvedOutputTokens, maximumSearches);
        }
        catch (JsonException)
        {
            return AdvisoryAiResponse.Malformed(AdvisoryAiMalformedReason.NotJson);
        }
    }

    private static AdvisoryAiResponse Read(JsonElement root, string expectedModel, long approvedInputTokens, long approvedOutputTokens, int maximumSearches)
    {
        if (root.ValueKind != JsonValueKind.Object) return AdvisoryAiResponse.Malformed(AdvisoryAiMalformedReason.NotAResponseObject);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return AdvisoryAiResponse.Malformed(AdvisoryAiMalformedReason.DuplicateProperty);
        }
        bool search = maximumSearches > 0;
        AdvisoryAiExtraUse extra = AdvisoryAiExtraUse.None;
        (AdvisoryAiUsage? usage, bool usageReliable, bool aboveBounds, long? cacheWrite) = search
            ? SearchUsage(root, approvedOutputTokens, maximumSearches, out extra)
            : Usage(root, approvedInputTokens, approvedOutputTokens);
        AdvisoryAiResponse Malformed(AdvisoryAiMalformedReason reason) =>
            AdvisoryAiResponse.Malformed(reason) with { Usage = usage, UsageAboveApprovedBounds = aboveBounds, CacheWriteTokens = cacheWrite, Extra = extra };

        if (!root.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String || type.GetString() != "message")
            return Malformed(AdvisoryAiMalformedReason.NotAResponseObject);
        if (!root.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String || id.GetString() is not string idText ||
            idText.Length is 0 or > AdvisoryAiResponseReader.MaximumIdLength) return Malformed(AdvisoryAiMalformedReason.MissingOrInvalidId);
        if (!root.TryGetProperty("model", out JsonElement model) || model.ValueKind != JsonValueKind.String || !string.Equals(model.GetString(), expectedModel, StringComparison.Ordinal))
            return Malformed(AdvisoryAiMalformedReason.ModelMismatch);
        if (!root.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() > AdvisoryAiResponseReader.MaximumOutputItems)
            return Malformed(AdvisoryAiMalformedReason.UnexpectedOutputItem);

        StringBuilder text = new();
        List<AiVersionSearchResult> results = [];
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
                    if (search) text.Clear();
                    text.Append(value.GetString());
                    continue;
                case "server_tool_use" when search && block.TryGetProperty("name", out JsonElement tool) && tool.ValueKind == JsonValueKind.String &&
                    tool.GetString() == AiVersionSearchTerms.ToolName:
                    // Text before a search is a remark, never the answer.
                    text.Clear();
                    continue;
                case "web_search_tool_result" when search:
                    if (!AddResults(block, results)) return Malformed(AdvisoryAiMalformedReason.UnexpectedOutputItem);
                    text.Clear();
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
            // Billed, with a body that must be thrown away; only a request with an answer schema can end this way.
            "schema_enforcement_failed" when search => (AdvisoryAiAnswerStatus.Incomplete, AdvisoryAiIncompleteReason.Other),
            "tool_use" => (AdvisoryAiAnswerStatus.Malformed, AdvisoryAiIncompleteReason.None),
            _ => (AdvisoryAiAnswerStatus.Malformed, AdvisoryAiIncompleteReason.None),
        };
        if (status == AdvisoryAiAnswerStatus.Malformed) return Malformed(stop == "tool_use" ? AdvisoryAiMalformedReason.ToolsPresent : AdvisoryAiMalformedReason.UnknownStatus);
        return new AdvisoryAiResponse(status, incomplete, AdvisoryAiMalformedReason.None, idText, status == AdvisoryAiAnswerStatus.Refused ? null : text.ToString(),
            usage, usageReliable, aboveBounds) { CacheWriteTokens = cacheWrite, Extra = extra, SearchResults = search ? results : [] };
    }

    /// <summary>Adds the pages one search returned. A failed search is an error object and adds none; any other shape is refused.</summary>
    private static bool AddResults(JsonElement block, List<AiVersionSearchResult> results)
    {
        if (!block.TryGetProperty("content", out JsonElement content)) return false;
        if (content.ValueKind == JsonValueKind.Object) return IsType(content, "web_search_tool_result_error");
        if (content.ValueKind != JsonValueKind.Array) return false;
        foreach (JsonElement item in content.EnumerateArray())
        {
            if (!IsType(item, "web_search_result") || !item.TryGetProperty("url", out JsonElement url) || url.ValueKind != JsonValueKind.String) return false;
            string title = item.TryGetProperty("title", out JsonElement named) && named.ValueKind == JsonValueKind.String ? named.GetString()! : string.Empty;
            results.Add(new(url.GetString()!, title));
        }
        return true;
    }

    private static bool IsType(JsonElement item, string type) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out JsonElement value) && value.ValueKind == JsonValueKind.String && value.GetString() == type;

    /// <summary>
    /// FR-AIV-12: a search reply's usage. Input is everything read (new, written to and read from the provider's cache); what cache
    /// writes and searches cost beyond that is <paramref name="extra"/>. A cache write whose lifetime isn't stated is priced as the
    /// dearer one. Any count that is missing, or another server tool's use, leaves the usage unreliable.
    /// </summary>
    private static (AdvisoryAiUsage? Usage, bool Reliable, bool AboveBounds, long? CacheWrite) SearchUsage(JsonElement root, long approvedOutputTokens, int maximumSearches,
        out AdvisoryAiExtraUse extra)
    {
        extra = AdvisoryAiExtraUse.None;
        if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object) return (null, false, false, null);
        long? input = CountOf(usage, "input_tokens", required: true), output = CountOf(usage, "output_tokens", required: true);
        long? cacheWrite = CountOf(usage, "cache_creation_input_tokens"), cacheRead = CountOf(usage, "cache_read_input_tokens");
        long? searches = 0;
        bool searched = root.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array &&
            content.EnumerateArray().Any(block => IsType(block, "server_tool_use") || IsType(block, "web_search_tool_result"));
        if (usage.TryGetProperty("server_tool_use", out JsonElement tools) && tools.ValueKind != JsonValueKind.Null)
        {
            searches = tools.ValueKind == JsonValueKind.Object ? CountOf(tools, "web_search_requests", required: true) : null;
            if (searches is not null && tools.EnumerateObject().Any(tool => tool.Name != "web_search_requests" && !(tool.Value.ValueKind == JsonValueKind.Null ||
                    tool.Value.ValueKind == JsonValueKind.Number && tool.Value.TryGetInt64(out long other) && other == 0))) searches = null;
        }
        else if (searched) searches = null;
        if (input is null || output is null || cacheWrite is null || cacheRead is null || searches is null) return (null, false, true, cacheWrite);

        long shortWrite = 0, longWrite = cacheWrite.Value;
        if (usage.TryGetProperty("cache_creation", out JsonElement written) && written.ValueKind == JsonValueKind.Object &&
            CountOf(written, "ephemeral_5m_input_tokens") is long five && CountOf(written, "ephemeral_1h_input_tokens") is long hour && hour <= cacheWrite.Value && five == cacheWrite.Value - hour)
            (shortWrite, longWrite) = (five, hour);
        AdvisoryAiUsage counts;
        try
        {
            long allInput = checked(input.Value + cacheWrite.Value + cacheRead.Value);
            counts = new(allInput, cacheRead.Value, output.Value, 0, checked(allInput + output.Value));
        }
        catch (OverflowException)
        {
            return (null, false, true, cacheWrite);
        }
        extra = new(searches.Value, shortWrite, longWrite);
        bool above = output.Value > approvedOutputTokens || searches.Value > maximumSearches;
        return (counts, !above, above, cacheWrite);
    }

    /// <summary>A plain non-negative count; zero when it is absent and not required; null when it is anything else.</summary>
    private static long? CountOf(JsonElement parent, string name, bool required = false)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return required ? null : 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long count) && count >= 0 ? count : null;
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

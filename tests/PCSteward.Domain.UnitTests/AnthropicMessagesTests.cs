using System.Text;
using PCSteward.Domain;

namespace PCSteward.Domain.UnitTests;

/// <summary>ADR-028 addendum A3 (proposed with ADR-038): Anthropic's route, headers and strict response reading.</summary>
[TestClass]
public sealed class AnthropicMessagesTests
{
    private const string Model = "claude-opus-5-5";

    [TestMethod]
    public void TheProviderHasOneFixedRouteKeyHeaderAndVersion()
    {
        AdvisoryAiProvider provider = AdvisoryAiProviders.Anthropic;
        Assert.AreEqual("https://api.anthropic.com/v1/messages", provider.Endpoint.AbsoluteUri);
        Assert.AreEqual("Authorization", provider.AuthorizationName);
        Assert.AreEqual("Bearer [your key, never shown]", provider.AuthorizationPreview);
        Assert.AreEqual("PCSteward/Anthropic/ApiKey.v1", provider.CredentialTarget);
        Assert.AreEqual("anthropic-version", provider.FixedHeaders.Single().Key);
        Assert.AreEqual(AnthropicMessagesWireFormat.ApiVersion, provider.FixedHeaders.Single().Value);
        Assert.AreSame(provider, AdvisoryAiProviders.Find(AdvisoryAiProviderId.Anthropic));
        Assert.HasCount(AdvisoryAiProviders.All.Count, AdvisoryAiProviders.All.Select(p => p.CredentialTarget).Distinct());
    }

    [TestMethod]
    public void ACompletedAnswerJoinsItsTextAndSkipsThinking()
    {
        AdvisoryAiResponse response = Read("""
            {"id":"msg_01","type":"message","role":"assistant","model":"claude-opus-5-5",
             "content":[{"type":"thinking","thinking":"","signature":"abc"},{"type":"text","text":"{\"result\":"},{"type":"text","text":"\"unknown\"}"}],
             "stop_reason":"end_turn","usage":{"input_tokens":2100,"output_tokens":180,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}
            """);
        Assert.AreEqual(AdvisoryAiAnswerStatus.Completed, response.Status);
        Assert.AreEqual("{\"result\":\"unknown\"}", response.Text);
        Assert.IsTrue(response.UsageReliable);
        Assert.AreEqual(2100, response.Usage!.InputTokens);
        Assert.AreEqual(180, response.Usage.OutputTokens);
    }

    [TestMethod]
    [DataRow("max_tokens", AdvisoryAiAnswerStatus.Incomplete)]
    [DataRow("refusal", AdvisoryAiAnswerStatus.Refused)]
    [DataRow("pause_turn", AdvisoryAiAnswerStatus.Incomplete)]
    [DataRow("tool_use", AdvisoryAiAnswerStatus.Malformed)]
    [DataRow("something_new", AdvisoryAiAnswerStatus.Malformed)]
    public void StopReasonsMapToClosedStatuses(string stop, AdvisoryAiAnswerStatus status) =>
        Assert.AreEqual(status, Read("{\"id\":\"msg_01\",\"type\":\"message\",\"model\":\"claude-opus-5-5\",\"content\":[{\"type\":\"text\",\"text\":\"x\"}],\"stop_reason\":\"" + stop +
            "\",\"usage\":{\"input_tokens\":10,\"output_tokens\":1}}").Status);

    [TestMethod]
    [DataRow("""{"id":"msg_01","type":"message","model":"claude-sonnet-5-5","content":[],"stop_reason":"end_turn"}""", AdvisoryAiMalformedReason.ModelMismatch)]
    [DataRow("""{"id":"msg_01","type":"error","model":"claude-opus-5-5","content":[]}""", AdvisoryAiMalformedReason.NotAResponseObject)]
    [DataRow("""{"type":"message","model":"claude-opus-5-5","content":[]}""", AdvisoryAiMalformedReason.MissingOrInvalidId)]
    [DataRow("""{"id":"msg_01","type":"message","model":"claude-opus-5-5","content":[{"type":"tool_use","id":"t","name":"x","input":{}}],"stop_reason":"tool_use"}""", AdvisoryAiMalformedReason.ToolsPresent)]
    [DataRow("""{"id":"msg_01","type":"message","model":"claude-opus-5-5","content":[{"type":"server_tool_use","id":"t","name":"web_fetch","input":{}}],"stop_reason":"end_turn"}""", AdvisoryAiMalformedReason.ToolsPresent)]
    [DataRow("""{"id":"msg_01","type":"message","model":"claude-opus-5-5","content":[{"type":"web_fetch_tool_result"}],"stop_reason":"end_turn"}""", AdvisoryAiMalformedReason.UnexpectedOutputItem)]
    [DataRow("""{"id":"msg_01","id":"msg_02","type":"message","model":"claude-opus-5-5","content":[]}""", AdvisoryAiMalformedReason.DuplicateProperty)]
    [DataRow("not json", AdvisoryAiMalformedReason.NotJson)]
    public void AnythingButAPlainTextMessageForTheModelIsMalformed(string body, AdvisoryAiMalformedReason reason)
    {
        AdvisoryAiResponse response = Read(body);
        Assert.AreEqual(AdvisoryAiAnswerStatus.Malformed, response.Status);
        Assert.AreEqual(reason, response.MalformedReason);
        Assert.IsNull(response.Text);
    }

    [TestMethod]
    public void UsageIsTrustedOnlyWithinTheApprovedBoundsAndWithNoCache()
    {
        static string Body(string usage) => "{\"id\":\"msg_01\",\"type\":\"message\",\"model\":\"claude-opus-5-5\",\"content\":[{\"type\":\"text\",\"text\":\"x\"}],\"stop_reason\":\"end_turn\",\"usage\":" + usage + "}";
        Assert.IsFalse(Read(Body("""{"input_tokens":20000,"output_tokens":10}""")).UsageReliable);
        Assert.IsTrue(Read(Body("""{"input_tokens":20000,"output_tokens":10}""")).UsageAboveApprovedBounds);
        Assert.IsFalse(Read(Body("""{"input_tokens":100,"output_tokens":5000}""")).UsageReliable);
        AdvisoryAiResponse cached = Read(Body("""{"input_tokens":100,"output_tokens":10,"cache_creation_input_tokens":50}"""));
        Assert.IsFalse(cached.UsageReliable);
        Assert.AreEqual(50, cached.CacheWriteTokens);
        Assert.IsFalse(Read(Body("""{"input_tokens":100,"output_tokens":10,"cache_read_input_tokens":20}""")).UsageReliable);
        Assert.IsFalse(Read(Body("""{"input_tokens":"100","output_tokens":10}""")).UsageReliable);
        Assert.IsFalse(Read(Body("""{"output_tokens":10}""")).UsageReliable);
    }

    [TestMethod]
    public void ABodyOverTheAdmittedSizeIsRefusedUnread()
    {
        AdvisoryAiResponse response = AnthropicMessagesReader.Read(Encoding.UTF8.GetBytes(new string(' ', 200)), Model, 100, 16_384, 1024);
        Assert.AreEqual(AdvisoryAiMalformedReason.TooLarge, response.MalformedReason);
        Assert.IsTrue(response.UsageAboveApprovedBounds);
    }

    private static AdvisoryAiResponse Read(string body) => AnthropicMessagesReader.Read(Encoding.UTF8.GetBytes(body), Model, 1_048_576, 16_384, 1024);
}

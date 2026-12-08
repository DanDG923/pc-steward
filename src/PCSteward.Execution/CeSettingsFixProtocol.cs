using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PCSteward.Domain;

namespace PCSteward.Execution;

/// <summary>The one request of a settings fix session: the launch nonce and one to four fixes, in catalog order.</summary>
internal sealed record CeSettingsFixRequest(string Nonce, IReadOnlyList<CeFixId> Fixes);

/// <summary>
/// The one response: the launch nonce and, for each fix asked for and in the same order, what the helper did and the values it
/// read before and after (ADR-037 review item 3).
/// </summary>
internal sealed record CeSettingsFixResponse(string Nonce, IReadOnlyList<CeFixApplyResult> Results);

/// <summary>
/// FR-CE-05, TM-03/04/13; ADR-037: the pure wire format of the Cyber Essentials settings fix session.
/// <list type="bullet">
/// <item>Command line: <c>--kind pcsteward-ce-settings-fix --protocol 2 --desktop-pid &lt;n&gt; --pipe &lt;name&gt; --nonce
/// &lt;64 uppercase hex&gt;</c> (ten arguments, this order only). It carries no fix: the fixes travel only in the request
/// frame, over the verified pipe.</item>
/// <item>Request: <c>{"nonce":"…","fixes":["autoplay-off",…]}</c>; response:
/// <c>{"nonce":"…","results":[{"fix":"…","outcome":"…","before":[n|null,…]|null,"after":[…]|null},…]}</c>, the value lists in
/// the fixed shape <see cref="CeFixValues"/> gives each fix.
/// Canonical ASCII JSON, accepted only in the exact bytes its writer makes. Fixes are compiled names: never a path, a value or a
/// command.</item>
/// </list>
/// No file, registry, environment, network or process access happens here.
/// </summary>
internal static partial class CeSettingsFixProtocol
{
    internal const string Kind = "pcsteward-ce-settings-fix";
    internal const int MaximumFrameBytes = 1024;
    private const int SessionArgumentCount = 10;

    private static readonly string[] FixCodes = ["autoplay-off", "guest-account-off", "lockout-at-ten", "uac-on"];
    private static readonly string[] OutcomeCodes = ["applied", "applied-restart-needed", "already-set", "failed"];
    private static readonly HashSet<string> RequestKeys = ["nonce", "fixes"];
    private static readonly HashSet<string> ResponseKeys = ["nonce", "results"];
    private static readonly HashSet<string> ResultKeys = ["fix", "outcome", "before", "after"];

    internal static string Code(CeFixId fix) => Enum.IsDefined(fix) ? FixCodes[(int)fix] : throw new ArgumentOutOfRangeException(nameof(fix));

    internal static string Code(CeFixApplyOutcome outcome) =>
        Enum.IsDefined(outcome) ? OutcomeCodes[(int)outcome] : throw new ArgumentOutOfRangeException(nameof(outcome));

    // ---- Command line ----

    /// <summary>Dispatch: exactly ten arguments naming this kind at indices 0–1. The full parse decides afterwards.</summary>
    internal static bool SelectsSession(string[]? arguments) =>
        arguments is { Length: SessionArgumentCount } && string.Equals(arguments[0], SelfUpdateHelperProtocol.KindKey, StringComparison.Ordinal) &&
        string.Equals(arguments[1], Kind, StringComparison.Ordinal);

    internal static IReadOnlyList<string> SessionArguments(int desktopProcessId, string pipeName, string nonce)
    {
        if (desktopProcessId <= 0 || !PipeNamePattern().IsMatch(pipeName ?? string.Empty) || !SelfUpdateHelperProtocol.IsUpperHex64(nonce))
            throw new ArgumentException("The session line needs a desktop PID, a reviewed pipe name and a nonce.");
        return [SelfUpdateHelperProtocol.KindKey, Kind, "--protocol", ReviewedUpdateWireCodec.ProtocolVersion, "--desktop-pid",
            desktopProcessId.ToString(CultureInfo.InvariantCulture), "--pipe", pipeName!, "--nonce", nonce];
    }

    internal static bool TryParseSession(string[]? arguments, out int desktopProcessId, out string pipeName, out string nonce)
    {
        desktopProcessId = 0;
        pipeName = string.Empty;
        nonce = string.Empty;
        if (arguments is null || !SelectsSession(arguments) || arguments.Any(static argument => argument is null) ||
            !string.Equals(arguments[2], "--protocol", StringComparison.Ordinal) ||
            !string.Equals(arguments[3], ReviewedUpdateWireCodec.ProtocolVersion, StringComparison.Ordinal) ||
            !string.Equals(arguments[4], "--desktop-pid", StringComparison.Ordinal) ||
            !string.Equals(arguments[6], "--pipe", StringComparison.Ordinal) ||
            !string.Equals(arguments[8], "--nonce", StringComparison.Ordinal) ||
            !int.TryParse(arguments[5], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 ||
            !string.Equals(arguments[5], pid.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            !PipeNamePattern().IsMatch(arguments[7]) || !SelfUpdateHelperProtocol.IsUpperHex64(arguments[9]))
            return false;
        desktopProcessId = pid;
        pipeName = arguments[7];
        nonce = arguments[9];
        return true;
    }

    // ---- Request ----

    internal static byte[] WriteRequest(CeSettingsFixRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SelfUpdateHelperProtocol.IsUpperHex64(request.Nonce) || !CeFixCatalog.IsCanonicalRequest(request.Fixes))
            throw new ArgumentException("A request needs the launch nonce and one to four fixes in catalog order.", nameof(request));
        string json = "{\"nonce\":" + Quote(request.Nonce) + ",\"fixes\":[" + string.Join(",", request.Fixes.Select(fix => Quote(Code(fix)))) + "]}";
        return Encoding.ASCII.GetBytes(json);
    }

    internal static bool TryReadRequest(ReadOnlySpan<byte> bytes, out CeSettingsFixRequest? request)
    {
        request = null;
        if (bytes.Length is 0 or > MaximumFrameBytes) return false;
        try
        {
            if (!TryObject(bytes, out JsonDocument? document, out Dictionary<string, JsonElement> fields)) return false;
            using (document)
            {
                if (!KeysAre(fields, RequestKeys) || !DeploymentCapabilityPolicy.TryString(fields["nonce"], 64, out string nonce) ||
                    fields["fixes"].ValueKind != JsonValueKind.Array || fields["fixes"].GetArrayLength() is 0 or > 4)
                    return false;
                List<CeFixId> fixes = [];
                foreach (JsonElement element in fields["fixes"].EnumerateArray())
                {
                    if (!DeploymentCapabilityPolicy.TryString(element, 32, out string code) || Array.IndexOf(FixCodes, code) is not (int index and >= 0)) return false;
                    fixes.Add((CeFixId)index);
                }
                if (!CeFixCatalog.IsCanonicalRequest(fixes) || !SelfUpdateHelperProtocol.IsUpperHex64(nonce)) return false;
                CeSettingsFixRequest candidate = new(nonce, fixes);
                if (!bytes.SequenceEqual(WriteRequest(candidate))) return false;
                request = candidate;
                return true;
            }
        }
        catch (Exception exception) when (IsParseFailure(exception))
        {
            return false;
        }
    }

    // ---- Response ----

    internal static byte[] WriteResponse(CeSettingsFixResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!SelfUpdateHelperProtocol.IsUpperHex64(response.Nonce) || response.Results is null || response.Results.Any(result => result is null) ||
            !CeFixCatalog.IsCanonicalRequest([.. response.Results.Select(result => result.Fix)]) ||
            response.Results.Any(result => !Enum.IsDefined(result.Outcome) ||
                result.Before is not null && !CeFixValues.IsValid(result.Fix, result.Before) ||
                result.After is not null && !CeFixValues.IsValid(result.Fix, result.After)))
            throw new ArgumentException("A response needs the launch nonce and one known outcome per fix, in catalog order, with values of the fix's shape.", nameof(response));
        string json = "{\"nonce\":" + Quote(response.Nonce) + ",\"results\":[" +
            string.Join(",", response.Results.Select(result => "{\"fix\":" + Quote(Code(result.Fix)) + ",\"outcome\":" + Quote(Code(result.Outcome)) +
                ",\"before\":" + Values(result.Before) + ",\"after\":" + Values(result.After) + "}")) + "]}";
        return Encoding.ASCII.GetBytes(json);
    }

    private static string Values(IReadOnlyList<long?>? values) => values is null
        ? "null"
        : "[" + string.Join(",", values.Select(value => value is { } number ? number.ToString(CultureInfo.InvariantCulture) : "null")) + "]";

    private static bool TryValues(JsonElement element, CeFixId fix, out IReadOnlyList<long?>? values)
    {
        values = null;
        if (element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != CeFixValues.Length(fix)) return false;
        List<long?> read = [];
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Null) read.Add(null);
            else if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out long number)) read.Add(number);
            else return false;
        }
        if (!CeFixValues.IsValid(fix, read)) return false;
        values = read;
        return true;
    }

    internal static bool TryReadResponse(ReadOnlySpan<byte> bytes, out CeSettingsFixResponse? response)
    {
        response = null;
        if (bytes.Length is 0 or > MaximumFrameBytes) return false;
        try
        {
            if (!TryObject(bytes, out JsonDocument? document, out Dictionary<string, JsonElement> fields)) return false;
            using (document)
            {
                if (!KeysAre(fields, ResponseKeys) || !DeploymentCapabilityPolicy.TryString(fields["nonce"], 64, out string nonce) ||
                    fields["results"].ValueKind != JsonValueKind.Array || fields["results"].GetArrayLength() is 0 or > 4)
                    return false;
                List<CeFixApplyResult> results = [];
                foreach (JsonElement element in fields["results"].EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.Object || !DeploymentCapabilityPolicy.TryCollect(element, out Dictionary<string, JsonElement> entry) ||
                        !KeysAre(entry, ResultKeys) ||
                        !DeploymentCapabilityPolicy.TryString(entry["fix"], 32, out string fix) || Array.IndexOf(FixCodes, fix) is not (int fixIndex and >= 0) ||
                        !DeploymentCapabilityPolicy.TryString(entry["outcome"], 32, out string outcome) || Array.IndexOf(OutcomeCodes, outcome) is not (int outcomeIndex and >= 0) ||
                        !TryValues(entry["before"], (CeFixId)fixIndex, out IReadOnlyList<long?>? before) ||
                        !TryValues(entry["after"], (CeFixId)fixIndex, out IReadOnlyList<long?>? after))
                        return false;
                    results.Add(new((CeFixId)fixIndex, (CeFixApplyOutcome)outcomeIndex, before, after));
                }
                CeSettingsFixResponse candidate = new(nonce, results);
                if (!bytes.SequenceEqual(WriteResponse(candidate))) return false;
                response = candidate;
                return true;
            }
        }
        catch (Exception exception) when (IsParseFailure(exception))
        {
            return false;
        }
    }

    /// <summary>
    /// The desktop accepts only a response for its own nonce that answers exactly the fixes it asked for, in the same order.
    /// </summary>
    internal static bool TryAcceptResponse(byte[] frame, CeSettingsFixRequest request, out CeSettingsFixResponse? response)
    {
        response = null;
        ArgumentNullException.ThrowIfNull(request);
        if (frame is null || !TryReadResponse(frame, out CeSettingsFixResponse? candidate) || candidate is null ||
            !string.Equals(candidate.Nonce, request.Nonce, StringComparison.Ordinal) ||
            !candidate.Results.Select(result => result.Fix).SequenceEqual(request.Fixes))
            return false;
        response = candidate;
        return true;
    }

    private static bool TryObject(ReadOnlySpan<byte> bytes, out JsonDocument? document, out Dictionary<string, JsonElement> fields)
    {
        fields = [];
        document = null;
        _ = DeploymentCapabilityPolicy.StrictUtf8.GetString(bytes);
        document = JsonDocument.Parse(bytes.ToArray(), DeploymentCapabilityPolicy.JsonOptions);
        if (document.RootElement.ValueKind == JsonValueKind.Object && DeploymentCapabilityPolicy.TryCollect(document.RootElement, out fields)) return true;
        document.Dispose();
        document = null;
        return false;
    }

    private static bool KeysAre(Dictionary<string, JsonElement> fields, HashSet<string> keys) => fields.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(keys);

    private static bool IsParseFailure(Exception exception) =>
        exception is ArgumentException or DecoderFallbackException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException;

    private static string Quote(string value) => MsiTableDigest.Quote(value);

    [GeneratedRegex("^pcsteward-reviewed-[a-f0-9]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex PipeNamePattern();
}

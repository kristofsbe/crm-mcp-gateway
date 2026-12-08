using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gateway.Auth;
using Gateway.Crm;
using Gateway.Data;
using Gateway.Domain;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace Gateway.Tools;

/// <summary>A failure with a typed, safe message for the model.</summary>
public sealed class ToolException(ErrorCode code, string message) : Exception(message)
{
    public ErrorCode Code { get; } = code;
}

/// <summary>
/// The tool boundary. Every call goes through here: authenticate → <see cref="Policy.Authorize"/> →
/// run → typed errors → audit. Tool methods only fetch, mask and shape data.
/// </summary>
public sealed class ToolRunner(
    GatewayDb db, CrmRouter crm, AuditLog audit, IHttpContextAccessor http, TimeProvider clock, ILogger<ToolRunner> log)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<CallToolResult> RunAsync(ToolCall call, Func<Caller, Decision, Task<object>> run, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var caller = http.HttpContext!.User.ToCaller();
        var now = clock.GetUtcNow();
        var recent = call.RequiredRole == Roles.CasesProposeWrite
            ? await db.PendingActions.CountAsync(a => a.UserId == caller.UserId && a.CreatedAt > now.AddHours(-1), ct)
            : 0;

        object result;
        string outcome;
        var decision = Policy.Authorize(caller, call, now, recent, crm.Connected);
        if (decision is Denied denied)
        {
            result = Error(denied.Code, denied.Reason);
            outcome = denied.Code == ErrorCode.Denied ? $"denied: {denied.Reason}" : $"denied: {denied.Code.ToWire()}: {denied.Reason}";
        }
        else
        {
            try
            {
                result = await run(caller, decision);
                outcome = decision is NeedsApproval ? "pending" : "allowed";
            }
            catch (ToolException e)
            {
                result = Error(e.Code, e.Message);
                outcome = $"error: {e.Code.ToWire()}";
            }
            catch (CrmUnavailableException e)
            {
                result = Error(ErrorCode.CrmUnavailable, e.Message);
                outcome = $"error: {ErrorCode.CrmUnavailable.ToWire()}";
            }
            catch (Exception e)
            {
                // Anything unexpected is still audited, and the model gets a safe message.
                log.LogError(e, "{Tool} failed", call.Tool);
                result = Error(ErrorCode.CrmUnavailable, "The request could not be completed.");
                outcome = e is OperationCanceledException ? "error: cancelled" : "error: internal";
            }
        }

        var node = JsonSerializer.SerializeToNode(result, Json)!;
        // CancellationToken.None: a client that hangs up must not drop its audit row.
        await audit.WriteAsync(caller, call.Tool, call.ForAudit(), FieldNames(node), outcome,
            call.TargetId is null ? string.Join(",", crm.Connected.Order()) : CrmId.TryParse(call.TargetId, out var t) ? t.Crm : "",
            Stopwatch.GetElapsedTime(started), CancellationToken.None);

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = node.ToJsonString(Json) }],
            IsError = result is ErrorResult,
        };
    }

    private sealed record ErrorResult(string Error, string Message);

    private static ErrorResult Error(ErrorCode code, string message) => new(code.ToWire(), message);

    /// <summary>The result's field paths, never its values, for the audit log.</summary>
    public static string FieldNames(JsonNode? node)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? n, string path)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var (key, value) in o) { names.Add(path + key); Walk(value, path + key + "."); }
                    break;
                case JsonArray a:
                    foreach (var item in a) Walk(item, path.TrimEnd('.') + "[].");
                    break;
            }
        }
        Walk(node, "");
        return string.Join(",", names);
    }
}

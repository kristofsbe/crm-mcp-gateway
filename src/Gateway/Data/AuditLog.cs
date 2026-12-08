using System.Text.Json;
using Gateway.Domain;
using Gateway.Tools;

namespace Gateway.Data;

public sealed class AuditLog(GatewayDb db, IHttpContextAccessor http, TimeProvider clock, ILogger<AuditLog> log)
{
    public async Task WriteAsync(Caller caller, string tool, object arguments, string resultFields, string decision,
        string? crm, TimeSpan latency, CancellationToken ct)
    {
        var entry = new AuditEntry
        {
            At = clock.GetUtcNow(),
            UserId = caller.UserId,
            Tool = tool,
            // Arguments can hold personal data (a note's text): masked, never with Contacts.Unmask.
            Arguments = Masking.Text(JsonSerializer.Serialize(arguments, arguments.GetType(), ToolRunner.Json)),
            ResultFields = resultFields,
            Decision = decision.Length > 300 ? decision[..300] : decision,
            Crm = crm,
            LatencyMs = (int)latency.TotalMilliseconds,
            CorrelationId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? http.HttpContext?.TraceIdentifier ?? "",
        };
        db.Audit.Add(entry);
        await db.SaveChangesAsync(ct);
        log.LogInformation("audit {Tool} {Decision} {Crm} {LatencyMs}ms {CorrelationId}",
            entry.Tool, entry.Decision, entry.Crm, entry.LatencyMs, entry.CorrelationId);
    }
}

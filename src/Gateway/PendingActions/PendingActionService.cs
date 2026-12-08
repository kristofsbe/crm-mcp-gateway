using System.Diagnostics;
using Gateway.Crm;
using Gateway.Data;
using Gateway.Domain;
using Gateway.Tools;
using Microsoft.EntityFrameworkCore;

namespace Gateway.PendingActions;

/// <summary>
/// Writes are proposals until a human approves them. Approving claims the action first
/// (Pending → Approved, guarded by a row version), so a double click or a race writes once.
/// </summary>
public sealed class PendingActionService(
    GatewayDb db, CrmRouter crm, AuditLog audit, TimeProvider clock, IConfiguration config, ILogger<PendingActionService> log)
{
    public async Task<object> ProposeAsync(Caller caller, WriteProposal proposal, string baseUrl, CancellationToken ct)
    {
        var detail = await crm.For(proposal.CaseId).GetCaseAsync(proposal.CaseId.LocalId, ct)
            ?? throw new ToolException(ErrorCode.NotFound, $"Case {proposal.CaseId} was not found.");
        var masked = Masking.Mask(detail, caller);

        var action = PendingAction.Create(Guid.NewGuid(), caller, proposal, masked.Case, masked.Customer, clock.GetUtcNow());
        db.PendingActions.Add(action);
        await db.SaveChangesAsync(ct);

        return new
        {
            Status = "pending_approval",
            Message = "Nothing has been written yet. Ask the user to review and approve this change at the approval link.",
            ActionId = action.Id,
            ApprovalUrl = $"{(config["Gateway:PublicUrl"] ?? baseUrl).TrimEnd('/')}/approvals/{action.Id}",
            action.ExpiresAt,
            Preview = new
            {
                Kind = action.Kind == WriteKind.Note ? "note" : "follow_up",
                action.CaseId,
                action.CaseNumber,
                action.CaseTitle,
                Customer = action.CustomerName,
                action.Text,
                action.Subject,
                action.DueOn,
            },
        };
    }

    public async Task<IReadOnlyList<PendingAction>> ListAsync(Caller caller, CancellationToken ct)
    {
        var actions = await db.PendingActions
            .Where(a => a.UserId == caller.UserId)
            .OrderByDescending(a => a.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
        var now = clock.GetUtcNow();
        foreach (var a in actions.Where(a => a.IsExpired(now))) a.MarkExpired(now);
        await db.SaveChangesAsync(ct);
        return actions;
    }

    private Task<PendingAction?> FindAsync(Guid id, CancellationToken ct) =>
        db.PendingActions.FirstOrDefaultAsync(a => a.Id == id, ct);

    /// <returns>A message for the approver, or <c>null</c> when the write succeeded.</returns>
    public async Task<string?> ApproveAsync(Guid id, Caller caller, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var (action, problem) = await LoadForDecisionAsync(id, caller, "approve_action", started, ct);
        if (action is null) return problem;

        var now = clock.GetUtcNow();
        action.Approve(now);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await AuditDecisionAsync(caller, "approve_action", id, "denied: already being handled", action.CaseId, started);
            return "This action is already being handled.";
        }

        // The action is claimed: finish the write and record the outcome even if the browser goes away.
        CrmId.TryParse(action.CaseId, out var caseId);
        var adapter = crm.For(caseId);
        try
        {
            var record = action.Kind == WriteKind.Note
                ? await adapter.AddNoteAsync(caseId.LocalId, action.Text!, action.Id, CancellationToken.None)
                : await adapter.AddTaskAsync(caseId.LocalId, action.Subject!, action.DueOn!.Value, action.Id, CancellationToken.None);
            action.MarkExecuted(record.Id, record.Url, clock.GetUtcNow());
        }
        catch (Exception e)
        {
            log.LogError(e, "Writing action {ActionId} to {Crm} failed", action.Id, caseId.Crm);
            action.MarkFailed($"The write to {caseId.Crm} failed.", clock.GetUtcNow());
        }
        await db.SaveChangesAsync(CancellationToken.None);
        await AuditDecisionAsync(caller, "approve_action", id,
            action.Status == PendingStatus.Executed ? "allowed" : "error: crm_unavailable", action.CaseId, started);
        return action.Status == PendingStatus.Executed ? null : action.Error;
    }

    public async Task<string?> RejectAsync(Guid id, Caller caller, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var (action, problem) = await LoadForDecisionAsync(id, caller, "reject_action", started, ct);
        if (action is null) return problem;
        action.Reject(clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
        await AuditDecisionAsync(caller, "reject_action", id, "allowed", action.CaseId, started);
        return null;
    }

    private async Task<(PendingAction? Action, string? Problem)> LoadForDecisionAsync(
        Guid id, Caller caller, string tool, long started, CancellationToken ct)
    {
        var action = await FindAsync(id, ct);
        if (action is null) return (null, "Action not found.");

        var now = clock.GetUtcNow();
        if (action.IsExpired(now) && action.UserId == caller.UserId)
        {
            action.MarkExpired(now);
            await db.SaveChangesAsync(ct);
        }
        if (action.CannotDecide(caller, now) is { } problem)
        {
            await AuditDecisionAsync(caller, tool, id, $"denied: {problem}", action.CaseId, started);
            return (null, problem);
        }
        return (action, null);
    }

    private Task AuditDecisionAsync(Caller caller, string tool, Guid id, string decision, string caseId, long started) =>
        audit.WriteAsync(caller, tool, new { ActionId = id }, "", decision,
            CrmId.TryParse(caseId, out var c) ? c.Crm : null, Stopwatch.GetElapsedTime(started), CancellationToken.None);
}

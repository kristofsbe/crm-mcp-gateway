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

    /// <summary>Returned by <see cref="ApproveAsync"/> when the approver must sign in again; the action stays pending.</summary>
    public const string SignInAgain = "Your sign-in has expired. Sign in again, then approve once more.";

    /// <returns>A message for the approver, or <c>null</c> when the write succeeded.</returns>
    public async Task<string?> ApproveAsync(Guid id, Caller caller, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var (action, problem) = await DecideAsync(id, caller, approve: true, started, ct);
        if (action is null) return problem;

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
        catch (Exception e) when (NeedsSignIn(e))
        {
            // Nothing was written: give the claim back so the same action can be approved after signing in.
            action.Release();
            await db.SaveChangesAsync(CancellationToken.None);
            await AuditDecisionAsync(caller, "approve_action", id, "error: sign_in_required", action.CaseId, started);
            return SignInAgain;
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
        var (action, problem) = await DecideAsync(id, caller, approve: false, started, ct);
        if (action is null) return problem;
        await AuditDecisionAsync(caller, "reject_action", id, "allowed", action.CaseId, started);
        return null;
    }

    private async Task<(PendingAction? Action, string? Problem)> DecideAsync(
        Guid id, Caller caller, bool approve, long started, CancellationToken ct)
    {
        var action = await FindAsync(id, ct);
        if (action is null) return (null, "Action not found.");

        var tool = approve ? "approve_action" : "reject_action";
        var now = clock.GetUtcNow();
        var problem = action.CannotDecide(caller, now);
        if (problem is null)
        {
            if (approve) action.Approve(now);
            else action.Reject(now);
        }
        else if (action.IsExpired(now) && action.UserId == caller.UserId)
        {
            action.MarkExpired(now);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // AuditLog shares this context. Don't retry the losing update when saving the denial.
            db.Entry(action).State = EntityState.Detached;
            await AuditDecisionAsync(caller, tool, id, "denied: already being handled", action.CaseId, started);
            return (null, "This action is already being handled.");
        }

        if (problem is null) return (action, null);
        await AuditDecisionAsync(caller, tool, id, $"denied: {problem}", action.CaseId, started);
        return (null, problem);
    }

    private static bool NeedsSignIn(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is SignInRequiredException or Microsoft.Identity.Web.MicrosoftIdentityWebChallengeUserException
                or Microsoft.Identity.Client.MsalUiRequiredException)
                return true;
        return false;
    }

    private Task AuditDecisionAsync(Caller caller, string tool, Guid id, string decision, string caseId, long started) =>
        audit.WriteAsync(caller, tool, new { ActionId = id }, "", decision,
            CrmId.TryParse(caseId, out var c) ? c.Crm : null, Stopwatch.GetElapsedTime(started), CancellationToken.None);
}

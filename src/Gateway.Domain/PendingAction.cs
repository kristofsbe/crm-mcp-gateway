namespace Gateway.Domain;

public enum PendingStatus { Pending, Approved, Executed, Rejected, Expired, Failed }

/// <summary>
/// A proposed write waiting for a human. The rules live here; storage is EF Core.
/// Pending → Approved → Executed | Failed · Pending → Rejected · Pending → Expired (after 24 h).
/// Approved → Pending only when the approver has to sign in again before the write can start.
/// "Approved" is the claim on the write: whoever saves it first is the only one who writes.
/// </summary>
public sealed class PendingAction
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public Guid Id { get; private set; }
    public string UserId { get; private set; } = "";
    public string UserName { get; private set; } = "";
    public WriteKind Kind { get; private set; }
    public string CaseId { get; private set; } = "";
    public string CaseNumber { get; private set; } = "";
    public string CaseTitle { get; private set; } = "";
    public string CustomerName { get; private set; } = "";
    public string? Text { get; private set; }
    public string? Subject { get; private set; }
    public DateOnly? DueOn { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public PendingStatus Status { get; private set; }
    public DateTimeOffset? DecidedAt { get; private set; }
    public string? CrmRecordId { get; private set; }
    public string? CrmRecordUrl { get; private set; }
    public string? Error { get; private set; }

    private PendingAction() { }

    /// <summary>The preview shows the masked case title and customer name, exactly as the approver will see them.</summary>
    public static PendingAction Create(Guid id, Caller caller, WriteProposal proposal, Case target, Customer customer, DateTimeOffset now) => new()
    {
        Id = id,
        UserId = caller.UserId,
        UserName = caller.Name,
        Kind = proposal.Kind,
        CaseId = proposal.CaseId.ToString(),
        CaseNumber = target.Number,
        CaseTitle = target.Title,
        CustomerName = customer.Name,
        Text = proposal.Text,
        Subject = proposal.Subject,
        DueOn = proposal.DueOn,
        CreatedAt = now,
        ExpiresAt = now + Lifetime,
        Status = PendingStatus.Pending,
    };

    public bool IsExpired(DateTimeOffset now) => Status == PendingStatus.Pending && now >= ExpiresAt;

    /// <summary>
    /// Checks whether <paramref name="caller"/> may approve or reject now. In this demo the approver
    /// is the person who asked; a four-eyes rule would change only this method.
    /// </summary>
    public string? CannotDecide(Caller caller, DateTimeOffset now)
    {
        if (caller.UserId != UserId) return "Only the person who proposed this action can decide on it.";
        if (!caller.Has(Roles.CasesProposeWrite)) return $"Deciding requires the {Roles.CasesProposeWrite} role.";
        if (IsExpired(now) || Status == PendingStatus.Expired) return "This action has expired.";
        if (Status != PendingStatus.Pending) return $"This action is already {Status.ToString().ToLowerInvariant()}.";
        return null;
    }

    public void MarkExpired(DateTimeOffset now) => Move(PendingStatus.Pending, PendingStatus.Expired, now);

    public void Reject(DateTimeOffset now) => Move(PendingStatus.Pending, PendingStatus.Rejected, now);

    public void Approve(DateTimeOffset now) => Move(PendingStatus.Pending, PendingStatus.Approved, now);

    /// <summary>Gives the claim back when the write couldn't start because the approver must sign in again.</summary>
    public void Release()
    {
        if (Status != PendingStatus.Approved) throw new InvalidOperationException($"Action {Id} is {Status}, not Approved.");
        Status = PendingStatus.Pending;
        DecidedAt = null;
    }

    public void MarkExecuted(string recordId, string? recordUrl, DateTimeOffset now)
    {
        Move(PendingStatus.Approved, PendingStatus.Executed, now);
        CrmRecordId = recordId;
        CrmRecordUrl = recordUrl;
    }

    public void MarkFailed(string error, DateTimeOffset now)
    {
        Move(PendingStatus.Approved, PendingStatus.Failed, now);
        Error = error;
    }

    private void Move(PendingStatus from, PendingStatus to, DateTimeOffset now)
    {
        if (Status != from)
            throw new InvalidOperationException($"Action {Id} is {Status}, not {from}.");
        Status = to;
        DecidedAt = now;
    }
}

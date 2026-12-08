using System.Text.Json.Serialization;

namespace Gateway.Domain;

/// <summary>The whole tool surface (BR1), as data the policy can reason about.</summary>
public abstract record ToolCall([property: JsonIgnore] string Tool, [property: JsonIgnore] string RequiredRole);

public sealed record FindCustomer(string Query) : ToolCall("find_customer", Roles.CasesRead);

public sealed record ListOpenCases(string CustomerId) : ToolCall("list_open_cases", Roles.CasesRead);

public sealed record GetCase(string CaseId) : ToolCall("get_case", Roles.CasesRead);

public sealed record ProposeNote(string CaseId, string Text) : ToolCall("propose_note", Roles.CasesProposeWrite);

public sealed record ProposeFollowUp(string CaseId, string Subject, string DueOn)
    : ToolCall("propose_follow_up", Roles.CasesProposeWrite);

public enum ErrorCode { NotFound, Denied, RateLimited, CrmUnavailable, InvalidInput }

public static class ErrorCodes
{
    public static string ToWire(this ErrorCode code) => code switch
    {
        ErrorCode.NotFound => "not_found",
        ErrorCode.Denied => "denied",
        ErrorCode.RateLimited => "rate_limited",
        ErrorCode.CrmUnavailable => "crm_unavailable",
        ErrorCode.InvalidInput => "invalid_input",
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };
}

public abstract record Decision;

public sealed record Allowed : Decision;

public sealed record Denied(ErrorCode Code, string Reason) : Decision;

/// <summary>A write the caller may propose. <see cref="Text"/> and <see cref="Subject"/> are already cleaned.</summary>
public sealed record NeedsApproval(WriteProposal Proposal) : Decision;

public sealed record WriteProposal(CrmId CaseId, WriteKind Kind, string? Text, string? Subject, DateOnly? DueOn);

public enum WriteKind { Note, FollowUp }

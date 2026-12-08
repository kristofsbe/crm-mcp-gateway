using System.Globalization;
using System.Text.RegularExpressions;

namespace Gateway.Domain;

/// <summary>
/// Every guardrail that can be decided without I/O, in one pure function:
/// roles (BR9), write limits (BR6), ID prefixes and CRM availability (BR10), input validation.
/// </summary>
public static partial class Policy
{
    public const int MaxNoteLength = 2000;
    public const int MaxSubjectLength = 200;
    public const int MaxProposalsPerHour = 20;
    public const int MaxDueDays = 60;

    private static readonly TimeZoneInfo Brussels = TimeZoneInfo.FindSystemTimeZoneById("Europe/Brussels");

    /// <param name="recentProposals">Write proposals this caller made in the last hour.</param>
    /// <param name="connectedCrms">Prefixes of the CRMs this gateway is connected to.</param>
    public static Decision Authorize(
        Caller caller, ToolCall call, DateTimeOffset now, int recentProposals, IReadOnlySet<string> connectedCrms)
    {
        if (!caller.Has(call.RequiredRole))
            return new Denied(ErrorCode.Denied, $"{call.Tool} requires the {call.RequiredRole} role.");

        switch (call)
        {
            case FindCustomer f:
                var q = f.Query?.Trim() ?? "";
                return q.Length is >= 2 and <= 100
                    ? new Allowed()
                    : Invalid("query must be 2 to 100 characters.");

            case ListOpenCases l:
                return CheckId(l.CustomerId, "customerId", connectedCrms, out _) ?? (Decision)new Allowed();

            case GetCase g:
                return CheckId(g.CaseId, "caseId", connectedCrms, out _) ?? (Decision)new Allowed();

            case ProposeNote n:
                {
                    if (CheckId(n.CaseId, "caseId", connectedCrms, out var id) is { } bad) return bad;
                    if (recentProposals >= MaxProposalsPerHour) return RateLimited();
                    if (n.Text is null || n.Text.Length > MaxNoteLength)
                        return Invalid($"text must be at most {MaxNoteLength} characters.");
                    var text = CleanPlainText(n.Text);
                    if (text.Length == 0) return Invalid("text is empty.");
                    return new NeedsApproval(new WriteProposal(id, WriteKind.Note, text, null, null));
                }

            case ProposeFollowUp t:
                {
                    if (CheckId(t.CaseId, "caseId", connectedCrms, out var id) is { } bad) return bad;
                    if (recentProposals >= MaxProposalsPerHour) return RateLimited();
                    var subject = CleanPlainText(t.Subject ?? "");
                    if (subject.Length is 0 or > MaxSubjectLength)
                        return Invalid($"subject must be 1 to {MaxSubjectLength} characters.");
                    if (!DateOnly.TryParseExact(t.DueOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due))
                        return Invalid("dueOn must be a date formatted yyyy-MM-dd.");
                    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Brussels).DateTime);
                    if (due <= today || due > today.AddDays(MaxDueDays))
                        return Invalid($"dueOn must be between tomorrow ({today.AddDays(1):yyyy-MM-dd}) and {MaxDueDays} days ahead.");
                    return new NeedsApproval(new WriteProposal(id, WriteKind.FollowUp, null, subject, due));
                }

            default:
                return new Denied(ErrorCode.Denied, "Unknown tool.");
        }
    }

    /// <summary>Plain text only: links, HTML tags and invisible characters are removed (BR6).</summary>
    public static string CleanPlainText(string text)
    {
        text = MarkdownLink().Replace(text, "$1");
        text = Url().Replace(text, "[link removed]");
        text = HtmlTag().Replace(text, "");
        text = string.Concat(text.Where(c =>
            CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format
            && (!char.IsControl(c) || c is '\n' or '\t')));
        return text.Trim();
    }

    private static Denied? CheckId(string? value, string name, IReadOnlySet<string> connectedCrms, out CrmId id)
    {
        if (!CrmId.TryParse(value, out id))
            return Invalid($"{name} must look like '<crm>:<id>', for example 'd365:…' or 'sf:…'.");
        if (!connectedCrms.Contains(id.Crm))
            return new Denied(ErrorCode.CrmUnavailable, $"CRM '{id.Crm}' is not connected to this gateway.");
        return null;
    }

    private static Denied Invalid(string reason) => new(ErrorCode.InvalidInput, reason);

    private static Denied RateLimited() =>
        new(ErrorCode.RateLimited, $"At most {MaxProposalsPerHour} write proposals per hour.");

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"\b(?:(?:https?|ftp|file|javascript|data|mailto):|www\.)\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"<!--.*?-->|<[^>]{1,200}>", RegexOptions.Singleline)]
    private static partial Regex HtmlTag();
}

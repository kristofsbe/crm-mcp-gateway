using Gateway.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Gateway.Pages;

public sealed class AuditModel(GatewayDb db) : PageModel
{
    public static readonly string[] Tools =
        ["find_customer", "list_open_cases", "get_case", "propose_note", "propose_follow_up", "approve_action", "reject_action"];

    [BindProperty(SupportsGet = true, Name = "user")] public string? UserFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string? Tool { get; set; }
    [BindProperty(SupportsGet = true, Name = "denied")] public bool DeniedOnly { get; set; }
    public IReadOnlyList<AuditEntry> Entries { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var q = db.Audit.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(UserFilter)) q = q.Where(e => e.UserId.Contains(UserFilter));
        if (!string.IsNullOrWhiteSpace(Tool)) q = q.Where(e => e.Tool == Tool);
        if (DeniedOnly) q = q.Where(e => e.Decision != "allowed" && e.Decision != "pending");
        Entries = await q.OrderByDescending(e => e.Id).Take(200).ToListAsync(ct);
    }
}

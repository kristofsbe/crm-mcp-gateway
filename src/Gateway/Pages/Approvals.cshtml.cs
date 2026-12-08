using Gateway.Auth;
using Gateway.Domain;
using Gateway.PendingActions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Gateway.Pages;

public sealed class ApprovalsModel(PendingActionService pending) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [TempData] public string? Message { get; set; }
    public IReadOnlyList<PendingAction> Actions { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var all = await pending.ListAsync(User.ToCaller(), ct);
        // A link to one action shows that action first.
        Actions = all.OrderByDescending(a => a.Id == Id).ToList();
    }

    public async Task<IActionResult> OnPostApproveAsync(Guid actionId, CancellationToken ct)
    {
        Message = await pending.ApproveAsync(actionId, User.ToCaller(), ct) ?? "Approved and written to the CRM.";
        return RedirectToPage(new { id = actionId });
    }

    public async Task<IActionResult> OnPostRejectAsync(Guid actionId, CancellationToken ct)
    {
        Message = await pending.RejectAsync(actionId, User.ToCaller(), ct) ?? "Rejected. Nothing was written.";
        return RedirectToPage(new { id = actionId });
    }
}

using Gateway.Auth;
using Gateway.Domain;
using Gateway.PendingActions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Gateway.Pages;

public sealed class ApprovalsModel(PendingActionService pending, IConfiguration config) : PageModel
{
    private bool Entra => GatewayAuth.EntraEnabled(config);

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
        var problem = await pending.ApproveAsync(actionId, User.ToCaller(), ct);
        if (problem == PendingActionService.SignInAgain && Entra)
        {
            // Sign in with Microsoft again (usually silent), then come back to this action, still pending.
            Message = "You were signed in again. Approve once more to write the change.";
            return Challenge(new AuthenticationProperties { RedirectUri = $"/approvals/{actionId}" }, OpenIdConnectDefaults.AuthenticationScheme);
        }
        Message = problem ?? "Approved and written to the CRM.";
        return RedirectToPage(new { id = actionId });
    }

    public async Task<IActionResult> OnPostRejectAsync(Guid actionId, CancellationToken ct)
    {
        Message = await pending.RejectAsync(actionId, User.ToCaller(), ct) ?? "Rejected. Nothing was written.";
        return RedirectToPage(new { id = actionId });
    }
}

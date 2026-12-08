using Gateway.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Gateway.Pages;

public sealed class SignInModel(IOptionsMonitor<ApiKeyOptions> keys, IConfiguration config) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    [BindProperty(SupportsGet = true)] public bool SignedOut { get; set; }
    public string? Error { get; private set; }
    public bool Entra => GatewayAuth.EntraEnabled(config);

    private string Target => Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : "/approvals";

    public IActionResult OnPostMicrosoft() =>
        Challenge(new AuthenticationProperties { RedirectUri = Target }, OpenIdConnectDefaults.AuthenticationScheme);

    public async Task<IActionResult> OnPostAsync(string key)
    {
        var user = keys.Get(ApiKeyHandler.SchemeName).Find(key);
        if (user is null)
        {
            Error = "Unknown key.";
            return Page();
        }
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            user.ToPrincipal(CookieAuthenticationDefaults.AuthenticationScheme));
        return LocalRedirect(Target);
    }
}

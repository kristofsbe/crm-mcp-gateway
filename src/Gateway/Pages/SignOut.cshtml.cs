using Gateway.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Gateway.Pages;

public sealed class SignOutModel(IConfiguration config) : PageModel
{
    public IActionResult OnPost() =>
        GatewayAuth.EntraEnabled(config)
            // Also end the Microsoft session; otherwise the next page silently signs the same person in again.
            ? SignOut(new AuthenticationProperties { RedirectUri = "/signin?signedOut=true" },
                CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme)
            : SignOut(new AuthenticationProperties { RedirectUri = "/signin" }, CookieAuthenticationDefaults.AuthenticationScheme);
}

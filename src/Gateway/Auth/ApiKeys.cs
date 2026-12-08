using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Gateway.Auth;

/// <summary>
/// Fallback for MCP clients that can't do Entra OAuth: per-user API keys mapped to an identity
/// and roles, sent as <c>Authorization: Bearer &lt;key&gt;</c>. Keys come from configuration
/// (Key Vault in Azure).
/// </summary>
public sealed class ApiKeyOptions : AuthenticationSchemeOptions
{
    public List<ApiKeyUser> Keys { get; set; } = [];

    public ApiKeyUser? Find(string key)
    {
        var given = Encoding.UTF8.GetBytes(key);
        return Keys.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(k.Key), given));
    }
}

public sealed class ApiKeyUser
{
    public string Key { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Roles { get; set; } = [];

    public ClaimsPrincipal ToPrincipal(string scheme) => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, UserId),
            new Claim(ClaimTypes.Name, Name),
            .. Roles.Select(r => new Claim(ClaimTypes.Role, r)),
        ],
        scheme, ClaimTypes.Name, ClaimTypes.Role));
}

public sealed class ApiKeyHandler(IOptionsMonitor<ApiKeyOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<ApiKeyOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(AuthenticateResult.NoResult());
        var user = Options.Find(header["Bearer ".Length..].Trim());
        return Task.FromResult(user is null
            ? AuthenticateResult.Fail("Unknown API key.")
            : AuthenticateResult.Success(new AuthenticationTicket(user.ToPrincipal(SchemeName), SchemeName)));
    }
}

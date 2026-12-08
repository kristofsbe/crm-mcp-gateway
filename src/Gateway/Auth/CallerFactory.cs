using System.Security.Claims;
using Gateway.Domain;

namespace Gateway.Auth;

public static class CallerFactory
{
    /// <summary>Works for API-key users and Entra tokens (<c>oid</c>, <c>name</c> and <c>roles</c> claims).</summary>
    public static Caller ToCaller(this ClaimsPrincipal user)
    {
        var id = user.FindFirstValue("http://schemas.microsoft.com/identity/claims/objectidentifier")
              ?? user.FindFirstValue("oid")
              ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
              ?? throw new InvalidOperationException("The caller has no user ID.");
        var name = user.FindFirstValue("name") ?? user.Identity?.Name ?? id;
        var roles = user.FindAll(ClaimTypes.Role).Concat(user.FindAll("roles")).Select(c => c.Value).ToHashSet();
        return new Caller(id, name, roles);
    }
}

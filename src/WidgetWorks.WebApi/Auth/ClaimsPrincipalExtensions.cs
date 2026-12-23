using System.Security.Claims;

namespace WidgetWorks.WebApi.Auth;

public static class ClaimsPrincipalExtensions
{
    extension(ClaimsPrincipal principal)
    {
        /// <summary>Who is signed in, or null for a guest or a token without a usable id.</summary>
        public Guid? UserId => Guid.TryParse(principal.FindFirst("sub")?.Value, out var id) ? id : null;
    }
}

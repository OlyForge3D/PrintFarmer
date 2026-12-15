using Farm.Infrastructure.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;

namespace Farm.Infrastructure.Authorization;

/// <summary>Interactive sessions need sign-in, while exchanged keys retain their route-specific grant.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OperatorControlAttribute(string keyPermission) : AuthorizeAttribute, IAuthorizationRequirementData
{
    public string KeyPermission { get; } = keyPermission;

    public IEnumerable<IAuthorizationRequirement> GetRequirements()
    {
        yield return new DenyAnonymousAuthorizationRequirement();
        yield return new AssertionRequirement(context =>
            !context.User.HasClaim(DesktopScopeClaims.TokenUse, DesktopScopeClaims.DesktopExchangeTokenUse) ||
            context.User.HasClaim(PrintFarmerPermissions.ClaimType, KeyPermission));
    }
}

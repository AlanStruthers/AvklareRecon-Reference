using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;

namespace Avklare.Recon.Web.Identity;

public static class AccessPolicies
{
    public const string Administrator = "Administrator", Accountant = "Accountant", Viewer = "Viewer";
    public const string Active = "ActiveAccount", ManageAccounts = "ManageAccounts";
    public const string ReadOwned = "ReadOwned", ChangeOwned = "ChangeOwned";
    public static readonly string[] Roles = [Administrator, Accountant, Viewer];
    public static bool IsActive(ClaimsPrincipal user) => user.Identity?.IsAuthenticated == true &&
        user.HasClaim("avklare:active", "true") && Roles.Any(user.IsInRole);
    public static bool CompletedMfa(ClaimsPrincipal user) => user.HasClaim("amr", "mfa");
    public static bool CanManage(ClaimsPrincipal user) => IsActive(user) &&
        user.IsInRole(Administrator) && CompletedMfa(user);
    public static bool Owns(ClaimsPrincipal user, OwnedResource resource, bool write) =>
        IsActive(user) && (resource.SharedSample ? resource.OwnerUserId is null && !write :
            resource.OwnerUserId is { Length: > 0 } owner && owner == user.FindFirstValue(ClaimTypes.NameIdentifier) &&
            (!write || user.IsInRole(Administrator) || user.IsInRole(Accountant)));
    public static void Register(AuthorizationOptions options)
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser()
            .RequireAssertion(c => IsActive(c.User)).Build();
        options.AddPolicy(Active, p => p.RequireAssertion(c => IsActive(c.User)));
        options.AddPolicy(ManageAccounts, p => p.RequireAssertion(c => CanManage(c.User)));
        options.AddPolicy(ReadOwned, p => p.AddRequirements(new OwnershipRequirement(false)));
        options.AddPolicy(ChangeOwned, p => p.AddRequirements(new OwnershipRequirement(true)));
    }
}

// A policy fixture/future integration contract, not ownership of legacy financial records.
public sealed record OwnedResource(string? OwnerUserId, bool SharedSample = false);
public sealed record OwnershipRequirement(bool Write) : IAuthorizationRequirement;
public sealed class OwnershipHandler : AuthorizationHandler<OwnershipRequirement, OwnedResource>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        OwnershipRequirement requirement, OwnedResource resource)
    {
        if (AccessPolicies.Owns(context.User, resource, requirement.Write)) context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

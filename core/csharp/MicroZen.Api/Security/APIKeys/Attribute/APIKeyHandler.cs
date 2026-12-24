using Microsoft.AspNetCore.Authorization;

namespace MicroZen.Api.Security.APIKeys.Attribute;

/// <summary>
/// Succeeds only for a caller that authenticated with a valid API key (the
/// <see cref="APIKeyAuthenticationHandler"/> already rejected missing, malformed,
/// unknown, expired and deleted keys). Which client the key may act for is carried on
/// the principal and enforced by the services.
/// </summary>
public class APIKeyHandler : AuthorizationHandler<APIKeyRequirement>
{
	/// <inheritdoc />
	protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, APIKeyRequirement requirement)
	{
		if (APIKeyIdentity.GetClientId(context.User) is not null)
			context.Succeed(requirement);
		return Task.CompletedTask;
	}
}

using System.Security.Claims;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Context;

namespace MicroZen.Api.Security.APIKeys;

/// <summary>
/// Resolves the client an API key belongs to. This is the single place that maps a
/// presented key to its owning client, so the authentication scheme and any later
/// per-organization authorization (#79) share one identity source.
/// </summary>
public interface IAPIKeyClientResolver
{
	/// <summary>
	/// Resolves the id of the client that owns <paramref name="apiKey"/>.
	/// </summary>
	/// <param name="apiKey">The presented API key.</param>
	/// <returns>The owning client id, or null when the key is malformed, unknown, expired or deleted.</returns>
	Task<int?> ResolveClientIdAsync(string apiKey);
}

/// <inheritdoc />
/// <param name="context"><see cref="MicroZenContext"/></param>
public class APIKeyClientResolver(MicroZenContext context) : IAPIKeyClientResolver
{
	/// <inheritdoc />
	public async Task<int?> ResolveClientIdAsync(string apiKey)
	{
		if (string.IsNullOrWhiteSpace(apiKey) || !APIKeyValidator.HasValidFormatAndPrefix(apiKey))
			return null;
		// WhereValid is the same rule used by IsValidAPIKey (#48): not expired, not deleted.
		var clientApiKey = await context.ClientAPIKeys
			.WhereValid()
			.Select(k => new { k.ClientId, k.ApiKey })
			.FirstOrDefaultAsync(k => k.ApiKey == apiKey);
		return clientApiKey?.ClientId;
	}
}

/// <summary>
/// The principal an authenticated API key produces: it acts for exactly one client.
/// </summary>
public static class APIKeyIdentity
{
	/// <summary>The authentication scheme name for <c>X-API-Key</c> authentication.</summary>
	public const string Scheme = "APIKey";

	/// <summary>The claim carrying the id of the client the key belongs to.</summary>
	public const string ClientIdClaim = "mcz_client_id";

	/// <summary>Builds the principal for a key that resolved to <paramref name="clientId"/>.</summary>
	/// <param name="clientId">The key's owning client.</param>
	public static ClaimsPrincipal CreatePrincipal(int clientId) =>
		new(new ClaimsIdentity(
			[new Claim(ClientIdClaim, clientId.ToString(System.Globalization.CultureInfo.InvariantCulture))],
			Scheme));

	/// <summary>Reads the key's client id from an API-key principal.</summary>
	/// <param name="user">The caller.</param>
	/// <returns>The client id, or null when the caller did not authenticate with an API key.</returns>
	public static int? GetClientId(ClaimsPrincipal? user) =>
		user?.Identities.FirstOrDefault(i => i.AuthenticationType == Scheme && i.IsAuthenticated)
			?.FindFirst(ClientIdClaim) is { } claim &&
		int.TryParse(claim.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
			? id
			: null;

	/// <summary>Reads the key's client id for the current gRPC call.</summary>
	/// <param name="context">The call context (null or non-HTTP contexts yield null).</param>
	public static int? GetClientId(ServerCallContext? context) =>
		context is not null &&
		context.UserState.TryGetValue("__HttpContext", out var http) &&
		http is Microsoft.AspNetCore.Http.HttpContext httpContext
			? GetClientId(httpContext.User)
			: null;
}

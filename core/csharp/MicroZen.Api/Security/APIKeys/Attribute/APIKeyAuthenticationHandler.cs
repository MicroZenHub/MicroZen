using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using MicroZen.Api.Definitions;

namespace MicroZen.Api.Security.APIKeys.Attribute;

/// <summary>
/// Authenticates a request from its <c>X-API-Key</c> header. No header means no result
/// (the policy then challenges with 401); a present but unknown, malformed, expired or
/// deleted key fails authentication (also 401).
/// </summary>
public class APIKeyAuthenticationHandler(
	IOptionsMonitor<AuthenticationSchemeOptions> options,
	ILoggerFactory logger,
	UrlEncoder encoder,
	IAPIKeyClientResolver resolver) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
	/// <inheritdoc />
	protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
	{
		var apiKey = Request.Headers[Constants.APIKeyHeader].ToString();
		if (string.IsNullOrWhiteSpace(apiKey))
			return AuthenticateResult.NoResult();

		var clientId = await resolver.ResolveClientIdAsync(apiKey);
		if (clientId is null)
			return AuthenticateResult.Fail("Invalid API key.");

		var principal = APIKeyIdentity.CreatePrincipal(clientId.Value);
		return AuthenticateResult.Success(new AuthenticationTicket(principal, APIKeyIdentity.Scheme));
	}
}

namespace MicroZen.Core.Definitions;

/// <summary>
/// OAuth2 Grant Types.
///
/// This type declares the canonical five-member grant-type set, aligned by name
/// to the gRPC/proto <c>GrantType</c> enum. Each provider package accepts a subset
/// of them; for example AWS Cognito and Auth0 accept all five, Supabase accepts only
/// Authorization Code with PKCE and Refresh Token, and Google has no Client Credentials.
/// See each provider package's README.
/// </summary>
/// <param name="value">The OAuth2 grant-type string value.</param>
public class OAuth2GrantType(string value)
{
	/// <inheritdoc />
	public override string ToString() => value;

	/// <summary>
	/// OAuth2 Authorization Code Grant Type. See each provider package for support.
	/// </summary>
	public static readonly OAuth2GrantType AuthorizationCode = new("authorization_code");

	/// <summary>
	/// OAuth2 Authorization Code Grant Type with PKCE. See each provider package for support.
	/// </summary>
	public static readonly OAuth2GrantType AuthorizationCodeWithPKCE = new OAuth2GrantType("authorization_code_pkce");

	/// <summary>
	/// OAuth2 Client Credentials Grant Type. See each provider package for support.
	/// </summary>
	public static readonly OAuth2GrantType ClientCredentials = new OAuth2GrantType("client_credentials");

	/// <summary>
	/// OAuth2 Device Authorization Grant Type (RFC 8628). See each provider package for support.
	/// </summary>
	public static readonly OAuth2GrantType DeviceAuthorization = new OAuth2GrantType("device_authorization");

	/// <summary>
	/// OAuth2 Refresh Token Grant Type. See each provider package for support.
	/// </summary>
	public static readonly OAuth2GrantType RefreshToken = new OAuth2GrantType("refresh_token");
}

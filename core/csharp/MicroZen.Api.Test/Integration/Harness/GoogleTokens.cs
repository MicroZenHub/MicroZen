using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace MicroZen.Core.Api.Test.Integration.Harness;

/// <summary>Builds the claims of a Google ID token on top of <see cref="FakeOidcAuthority.MintRaw"/>.</summary>
public static class GoogleTokens
{
	/// <summary>A real-shaped Google <c>sub</c>: 21 decimal digits, never a Guid.</summary>
	public const string NumericSubject = "110248495921238986420";

	/// <summary>The claims of a Google ID token for <paramref name="clientId"/>. No <c>scope</c>, no <c>token_use</c>.</summary>
	public static Dictionary<string, object?> Claims(string clientId, string? subject = NumericSubject) => new()
	{
		["aud"] = clientId,
		["azp"] = clientId,
		["sub"] = subject,
		["email"] = "someone@example.com",
		["email_verified"] = true,
	};

	public static string Mint(FakeOidcAuthority authority, string clientId, string issuer = GoogleProviderUnderTest.Issuer,
		Action<Dictionary<string, object?>>? change = null, SecurityKey? key = null)
	{
		var claims = Claims(clientId);
		change?.Invoke(claims);
		return authority.MintRaw(issuer, claims, key);
	}

	/// <summary>A token with <c>alg=none</c> and an allowed client: only the missing signature should stop it.</summary>
	public static string Unsigned(string clientId)
	{
		static string B64(object o) => Base64UrlEncoder.Encode(JsonSerializer.Serialize(o));
		var now = DateTimeOffset.UtcNow;
		var payload = new Dictionary<string, object?>
		{
			["iss"] = GoogleProviderUnderTest.Issuer,
			["aud"] = clientId,
			["sub"] = GoogleTokens.NumericSubject,
			["iat"] = now.ToUnixTimeSeconds(),
			["exp"] = now.AddMinutes(10).ToUnixTimeSeconds(),
		};
		return $"{B64(new { alg = "none", typ = "JWT" })}.{B64(payload)}.";
	}

	/// <summary>An HS256 token with an allowed client, signed with a secret the attacker chose, using the published <c>kid</c>.</summary>
	public static string Hs256(string clientId, string kid)
	{
		var secret = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("an-attacker-chosen-secret-of-32-bytes!!")) { KeyId = kid };
		var claims = Claims(clientId).Where(c => c.Value is not null).Select(c => new System.Security.Claims.Claim(c.Key, c.Value!.ToString()!));
		return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
			GoogleProviderUnderTest.Issuer, null, claims, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(10),
			new SigningCredentials(secret, SecurityAlgorithms.HmacSha256)));
	}

	public static long Unix(DateTimeOffset when) => when.ToUnixTimeSeconds();
}

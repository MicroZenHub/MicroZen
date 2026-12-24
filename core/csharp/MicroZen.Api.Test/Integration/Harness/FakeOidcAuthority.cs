using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using JwtHandler = System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler;

namespace MicroZen.Core.Api.Test.Integration.Harness;

/// <summary>
/// What a minted test token should look like. Every field maps to one thing token validation checks,
/// so a test changes exactly one field to prove exactly one rule.
/// </summary>
public sealed record TokenSpec
{
	public required string Issuer { get; init; }
	public required string ClientId { get; init; }
	/// <summary>
	/// "id" tokens carry the client in <c>aud</c>; "access" tokens carry it in <c>client_id</c> (Cognito shape).
	/// <c>null</c> sets no <c>token_use</c> claim and no <c>client_id</c> claim (providers that do not use them).
	/// </summary>
	public string? TokenUse { get; init; } = "access";
	/// <summary>
	/// Leave out the Cognito-only claims: <c>token_use</c>, <c>client_id</c>, and the default <c>aud</c> of an "id" token.
	/// Use <see cref="Claims"/> to add the claims the provider under test expects instead.
	/// </summary>
	public bool OmitCognitoClaims { get; init; }
	/// <summary>
	/// Extra claims, applied last, so they override the ones above. A <c>null</c> value removes that claim.
	/// Cannot change <c>iss</c>, <c>aud</c>, <c>iat</c>, <c>nbf</c> or <c>exp</c>: use the spec fields, or <see cref="FakeOidcAuthority.MintRaw"/>.
	/// </summary>
	public IReadOnlyDictionary<string, object?>? Claims { get; init; }
	public string? Audience { get; init; }
	public string? Scope { get; init; } = "api/read";
	public string? Subject { get; init; } = "user-1";
	public DateTime Now { get; init; } = DateTime.UtcNow;
	public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(10);
	/// <summary>Offset of <c>nbf</c> from now. Negative = already valid.</summary>
	public TimeSpan NotBeforeOffset { get; init; } = TimeSpan.FromMinutes(-1);
	public string Algorithm { get; init; } = SecurityAlgorithms.RsaSha256;
}

/// <summary>
/// A local, in-process OIDC authority: serves discovery + JWKS from an <see cref="HttpMessageHandler"/>
/// (plugged into JwtBearer's backchannel) and mints signed tokens. No network, no ports.
/// </summary>
public sealed class FakeOidcAuthority(string issuer)
{
	private readonly object _gate = new();
	private readonly List<RsaSecurityKey> _keys = [];
	private readonly List<ECDsaSecurityKey> _ecKeys = [];
	private int _next;

	public string Issuer { get; } = issuer;

	/// <summary>Number of times JWKS was fetched. Lets tests see that a cache refresh really happened.</summary>
	public int JwksRequests { get; private set; }

	public HttpMessageHandler Handler => new AuthorityHandler(this);

	/// <summary>Adds a new signing key and returns it. The newest key signs new tokens.</summary>
	public RsaSecurityKey AddKey()
	{
		lock (_gate)
		{
			var key = new RsaSecurityKey(RSA.Create(2048)) { KeyId = $"key-{++_next}" };
			_keys.Add(key);
			return key;
		}
	}

	/// <summary>
	/// Publishes a new P-256 (ES256) signing key and returns it. It never becomes <see cref="CurrentKey"/>:
	/// <see cref="Mint"/> keeps signing with RSA. Sign with it through <see cref="MintRaw"/>.
	/// </summary>
	public ECDsaSecurityKey AddEcKey()
	{
		lock (_gate)
		{
			var key = new ECDsaSecurityKey(ECDsa.Create(ECCurve.NamedCurves.nistP256)) { KeyId = $"ec-{++_next}" };
			_ecKeys.Add(key);
			return key;
		}
	}

	/// <summary>Key rotation: new key published; every old key (RSA and EC) is dropped from JWKS.</summary>
	public RsaSecurityKey Rotate()
	{
		lock (_gate) { _keys.Clear(); _ecKeys.Clear(); }
		return AddKey();
	}

	public RsaSecurityKey CurrentKey { get { lock (_gate) return _keys[^1]; } }

	/// <summary>A key the authority never publishes, with the same <c>kid</c> as the real one (forged signature).</summary>
	public RsaSecurityKey ForgedKey() => new(RSA.Create(2048)) { KeyId = CurrentKey.KeyId };

	public string Mint(TokenSpec spec, SecurityKey? signWith = null)
	{
		var claims = new Dictionary<string, object>();
		if (!spec.OmitCognitoClaims && spec.TokenUse is not null)
		{
			claims["token_use"] = spec.TokenUse;
			if (spec.TokenUse == "access") claims["client_id"] = spec.ClientId;
		}
		if (spec.Subject is not null) claims["sub"] = spec.Subject;
		if (spec.Scope is not null) claims["scope"] = spec.Scope;
		foreach (var (name, value) in spec.Claims ?? new Dictionary<string, object?>())
		{
			if (value is null) claims.Remove(name);
			else claims[name] = value;
		}

		var descriptor = new SecurityTokenDescriptor
		{
			Issuer = spec.Issuer,
			Audience = spec.Audience ?? (spec.TokenUse == "id" && !spec.OmitCognitoClaims ? spec.ClientId : null),
			IssuedAt = spec.Now,
			NotBefore = spec.Now + spec.NotBeforeOffset,
			Expires = spec.Now + spec.Lifetime,
			Claims = claims,
			SigningCredentials = new SigningCredentials(signWith ?? CurrentKey, spec.Algorithm),
		};
		// Expired tokens need Expires < now; the handler rejects Expires <= NotBefore, so keep nbf below both.
		if (descriptor.Expires <= descriptor.NotBefore) descriptor.NotBefore = descriptor.Expires - TimeSpan.FromMinutes(1);
		return new JwtHandler().CreateEncodedJwt(descriptor);
	}

	/// <summary>
	/// A signed token with exactly the given claims plus <c>iss</c>, for provider-shaped tokens (Supabase, Entra, Auth0, Google).
	/// Nothing Cognito-specific is added. <c>iat</c>, <c>nbf</c> and <c>exp</c> default to now, now - 1 minute and now + 10 minutes
	/// when <paramref name="claims"/> has no such key. A <c>null</c> value drops that claim, so a test can leave out <c>exp</c>.
	/// The algorithm follows the key: RS256 for an RSA key, ES256 for an EC key.
	/// </summary>
	/// <param name="issuer">The <c>iss</c> claim.</param>
	/// <param name="claims">The payload claims, for example <c>aud</c>, <c>sub</c>, <c>role</c>.</param>
	/// <param name="key">The signing key. Defaults to <see cref="CurrentKey"/>.</param>
	/// <param name="header">Extra header values, for example <c>typ = at+jwt</c> (RFC 9068). Applied over <c>alg</c>, <c>kid</c> and <c>typ</c>.</param>
	public string MintRaw(string issuer, IReadOnlyDictionary<string, object?>? claims = null, SecurityKey? key = null, IReadOnlyDictionary<string, object>? header = null)
	{
		var signingKey = key ?? CurrentKey;
		var algorithm = signingKey is ECDsaSecurityKey ? SecurityAlgorithms.EcdsaSha256 : SecurityAlgorithms.RsaSha256;
		var now = DateTimeOffset.UtcNow;
		var payload = new JwtPayload { ["iss"] = issuer };
		payload["iat"] = now.ToUnixTimeSeconds();
		payload["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds();
		payload["exp"] = now.AddMinutes(10).ToUnixTimeSeconds();
		foreach (var (name, value) in claims ?? new Dictionary<string, object?>())
		{
			if (name == "iss") continue; // the issuer parameter wins
			if (value is null) payload.Remove(name);
			else payload[name] = value;
		}
		var jwtHeader = new JwtHeader(new SigningCredentials(signingKey, algorithm));
		foreach (var (name, value) in header ?? new Dictionary<string, object>()) jwtHeader[name] = value;
		var token = new JwtSecurityToken(jwtHeader, payload);
		return new JwtHandler().WriteToken(token);
	}

	/// <summary>An unsigned token with <c>alg=none</c>.</summary>
	public static string MintUnsigned(TokenSpec spec)
	{
		static string B64(object o) => Base64UrlEncoder.Encode(JsonSerializer.Serialize(o));
		var now = new DateTimeOffset(spec.Now);
		var payload = new Dictionary<string, object?>
		{
			["iss"] = spec.Issuer,
			["client_id"] = spec.ClientId,
			["token_use"] = spec.TokenUse,
			["scope"] = spec.Scope,
			["sub"] = spec.Subject,
			["nbf"] = now.Add(spec.NotBeforeOffset).ToUnixTimeSeconds(),
			["exp"] = now.Add(spec.Lifetime).ToUnixTimeSeconds(),
		};
		return $"{B64(new { alg = "none", typ = "JWT" })}.{B64(payload)}.";
	}

	private string Discovery() => JsonSerializer.Serialize(new
	{
		issuer = Issuer,
		jwks_uri = Issuer + "/.well-known/jwks.json",
		id_token_signing_alg_values_supported = HasEcKeys() ? new[] { "RS256", "ES256" } : ["RS256"],
	});

	private bool HasEcKeys() { lock (_gate) return _ecKeys.Count > 0; }

	private string Jwks()
	{
		lock (_gate)
		{
			JwksRequests++;
			var set = new JsonWebKeySet();
			foreach (var key in _keys)
				set.Keys.Add(JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(key.Rsa.ExportParameters(false)) { KeyId = key.KeyId }));
			var keys = new List<object>(set.Keys.Select(k => new { kty = k.Kty, kid = k.Kid, use = "sig", alg = "RS256", n = k.N, e = k.E }));
			foreach (var ec in _ecKeys)
			{
				var q = ec.ECDsa.ExportParameters(false).Q;
				keys.Add(new { kty = "EC", kid = ec.KeyId, use = "sig", alg = "ES256", crv = "P-256", x = Base64UrlEncoder.Encode(q.X), y = Base64UrlEncoder.Encode(q.Y) });
			}
			return JsonSerializer.Serialize(new { keys });
		}
	}

	private sealed class AuthorityHandler(FakeOidcAuthority authority) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var url = request.RequestUri!.ToString();
			var body = url == authority.Issuer + "/.well-known/openid-configuration" ? authority.Discovery()
				: url == authority.Issuer + "/.well-known/jwks.json" ? authority.Jwks()
				: null;
			return Task.FromResult(body is null
				? new HttpResponseMessage(HttpStatusCode.NotFound)
				: new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
		}
	}
}

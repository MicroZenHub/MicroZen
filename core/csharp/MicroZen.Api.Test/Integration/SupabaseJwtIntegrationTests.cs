extern alias MicroZenCore;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using CoreProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// #70: JWT validation for the Supabase provider, end to end. A real <c>TestServer</c> runs the real
/// <c>SupabaseAuthProvider</c> against an in-process fake JWKS endpoint (<see cref="FakeOidcAuthority"/>).
/// No network, no database. Tests that are about keys run once for RS256 and once for ES256.
/// </summary>
public class SupabaseJwtIntegrationTests
{
	private const string Allowed = "client-allowed";
	private const string Stranger = "client-not-registered";
	private const string Issuer = SupabaseProviderUnderTest.Issuer;
	private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

	public static TheoryData<string> Algorithms() => new() { "RS256", "ES256" };

	private sealed class Fixture : IAsyncDisposable
	{
		public required JwtTestHost Host { get; init; }
		public required FakeOidcAuthority Authority { get; init; }
		public required ECDsaSecurityKey EcKey { get; init; }

		/// <summary>The signing key for an algorithm: the authority's RSA key, or its EC key.</summary>
		public SecurityKey KeyFor(string algorithm) => algorithm == "ES256" ? EcKey : Authority.CurrentKey;

		/// <summary>A Supabase user access token. <paramref name="claims"/> overrides or (with null) removes a default claim.</summary>
		public string Mint(Dictionary<string, object?>? claims = null, string algorithm = "RS256", string? issuer = null, SecurityKey? key = null) =>
			Authority.MintRaw(issuer ?? Issuer, UserClaims(claims), key ?? KeyFor(algorithm));

		/// <summary>A token issued to a registered OAuth client.</summary>
		public string MintClient(string clientId = Allowed, string algorithm = "RS256") =>
			Mint(new() { ["client_id"] = clientId }, algorithm);

		public async Task<HttpStatusCode> StatusOf(string? token, string scheme = "Bearer") => (await Host.CallAsync(token, scheme)).StatusCode;
		public ValueTask DisposeAsync() => Host.DisposeAsync();
	}

	/// <summary>The claims of a real Supabase user token (docs: JWT Claims Reference), with overrides applied.</summary>
	private static Dictionary<string, object?> UserClaims(Dictionary<string, object?>? overrides = null)
	{
		var claims = new Dictionary<string, object?>
		{
			["aud"] = "authenticated",
			["sub"] = Guid.NewGuid().ToString(),
			["role"] = "authenticated",
			["aal"] = "aal1",
			["session_id"] = Guid.NewGuid().ToString(),
			["email"] = "user@example.com",
			["is_anonymous"] = false,
		};
		foreach (var (name, value) in overrides ?? []) claims[name] = value;
		return claims;
	}

	private static async Task<Fixture> StartAsync(
		Dictionary<string, string?>? config = null,
		IEnumerable<MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials>? registrations = null,
		SupabaseProviderUnderTest? provider = null,
		FakeOidcAuthority? authority = null)
	{
		provider ??= new SupabaseProviderUnderTest();
		authority ??= new FakeOidcAuthority(Issuer);
		authority.AddKey();
		var ec = authority.AddEcKey();
		var host = await JwtTestHost.StartAsync(provider, authority, registrations ?? [SupabaseProviderUnderTest.Client(Allowed)], config, GrantType.AuthorizationCodeWithPKCE);
		return new Fixture { Host = host, Authority = authority, EcKey = ec };
	}

	private static Dictionary<string, string?> Config(params (string Key, string Value)[] values)
	{
		var config = new Dictionary<string, string?> { ["MicroZen:Supabase:Issuers:0"] = Issuer };
		foreach (var (key, value) in values) config[$"MicroZen:Supabase:{key}"] = value;
		return config;
	}

	private static string MintSymmetricOrOther(SecurityKey key, string algorithm)
	{
		var now = DateTimeOffset.UtcNow;
		var payload = new JwtPayload { ["iss"] = Issuer };
		foreach (var (name, value) in UserClaims()) payload[name] = value;
		payload["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds();
		payload["exp"] = now.AddMinutes(10).ToUnixTimeSeconds();
		return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(new SigningCredentials(key, algorithm)), payload));
	}

	// ---- Should be allowed --------------------------------------------------------------

	[Theory, MemberData(nameof(Algorithms))]
	public async Task ValidDirectSession_IsAccepted(string alg)
	{
		await using var f = await StartAsync(Config());
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(algorithm: alg)));
	}

	[Theory, MemberData(nameof(Algorithms))]
	public async Task ValidToken_FromRegisteredClient_IsAccepted(string alg)
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.OK, await f.StatusOf(f.MintClient(algorithm: alg)));
	}

	[Fact]
	public async Task RefreshTokenGrant_ValidatesLikeAuthorizationCode()
	{
		var authority = new FakeOidcAuthority(Issuer);
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(new SupabaseProviderUnderTest(), authority, [SupabaseProviderUnderTest.Client(Allowed)], GrantType.RefreshToken);
		var token = authority.MintRaw(Issuer, UserClaims(new() { ["client_id"] = Allowed }));
		Equal(HttpStatusCode.OK, (await host.CallAsync(token)).StatusCode);
	}

	[Theory, MemberData(nameof(Algorithms))]
	public async Task Token_SignedByRotatedKey_IsAcceptedAfterJwksRefresh(string alg)
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(algorithm: alg))); // JWKS is now cached with the old key.

		f.Authority.Rotate();
		var newKey = alg == "ES256" ? (SecurityKey)f.Authority.AddEcKey() : f.Authority.CurrentKey;
		var newToken = f.Mint(key: newKey);

		// An unknown key id triggers one JWKS refresh. BlockingJwksRefresh makes it finish inside this request.
		Equal(HttpStatusCode.OK, await f.StatusOf(newToken));
		True(f.Authority.JwksRequests >= 2, "The new key should have been fetched from JWKS.");
	}

	[Fact]
	public async Task TwoIssuers_EachIsAccepted_AThirdIsDenied()
	{
		const string second = "https://zyxwvutsrqponmlkjihg.supabase.co/auth/v1";
		var first = new FakeOidcAuthority(Issuer);
		var other = new FakeOidcAuthority(second);
		other.AddKey();
		var config = new Dictionary<string, string?>
		{
			["MicroZen:Supabase:Issuers:0"] = Issuer,
			["MicroZen:Supabase:Issuers:1"] = second,
		};
		// Each project has its own JWKS: route the backchannel by issuer.
		var provider = new SupabaseProviderUnderTest(config, services => services.PostConfigure<JwtBearerOptions>(
			JwtBearerDefaults.AuthenticationScheme,
			o => o.Backchannel = new HttpClient(new RoutingHandler(first.Handler, other.Handler, second))));
		await using var f = await StartAsync(provider: provider, authority: first);

		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint()));
		Equal(HttpStatusCode.OK, await f.StatusOf(other.MintRaw(second, UserClaims())));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(issuer: "https://third0000000000000000.supabase.co/auth/v1")));
	}

	private sealed class RoutingHandler(HttpMessageHandler first, HttpMessageHandler second, string secondIssuer) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var target = request.RequestUri!.ToString().StartsWith(secondIssuer, StringComparison.Ordinal) ? second : first;
			return new HttpMessageInvoker(target).SendAsync(request, cancellationToken);
		}
	}

	// ---- Should be denied ---------------------------------------------------------------

	[Theory, MemberData(nameof(Algorithms))]
	public async Task ExpiredToken_IsDenied(string alg)
	{
		await using var f = await StartAsync();
		var past = DateTimeOffset.UtcNow - 2 * Hour; // well past the default 5 minute clock skew
		var token = f.Mint(new()
		{
			["iat"] = (past - Hour).ToUnixTimeSeconds(),
			["nbf"] = (past - Hour).ToUnixTimeSeconds(),
			["exp"] = past.ToUnixTimeSeconds(),
		}, alg);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Fact]
	public async Task NotYetValidToken_IsDenied()
	{
		await using var f = await StartAsync();
		var later = DateTimeOffset.UtcNow + Hour;
		var token = f.Mint(new() { ["nbf"] = later.ToUnixTimeSeconds(), ["exp"] = (later + Hour).ToUnixTimeSeconds() });
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Fact]
	public async Task TokenWithoutExpiry_IsDenied()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(new() { ["exp"] = null })));
	}

	[Fact]
	public async Task WrongIssuer_IsDenied()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(issuer: "https://other0000000000000000.supabase.co/auth/v1")));
	}

	[Theory]
	[InlineData("client-allowed")] // OIDC ID token shape: aud is the client id
	[InlineData("anon")]
	[InlineData("some-other-app")]
	public async Task WrongAudience_IsDenied(string audience)
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(new() { ["aud"] = audience })));
	}

	[Fact]
	public async Task MissingAudience_IsDenied()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(new() { ["aud"] = null })));
	}

	[Fact]
	public async Task OidcIdTokenShape_IsDenied()
	{
		await using var f = await StartAsync();
		// An ID token names the client in aud and has no role claim.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(new() { ["aud"] = Allowed, ["role"] = null, ["client_id"] = Allowed })));
	}

	[Fact]
	public async Task BadSignature_IsDenied()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(key: f.Authority.ForgedKey())));
	}

	[Fact]
	public async Task ForgedEcKey_WithTheRealKid_IsDenied()
	{
		await using var f = await StartAsync();
		var forged = new ECDsaSecurityKey(ECDsa.Create(ECCurve.NamedCurves.nistP256)) { KeyId = f.EcKey.KeyId };
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(key: forged)));
	}

	[Fact]
	public async Task AlgNone_IsDenied()
	{
		await using var f = await StartAsync();
		static string B64(object o) => Base64UrlEncoder.Encode(System.Text.Json.JsonSerializer.Serialize(o));
		var now = DateTimeOffset.UtcNow;
		var payload = new Dictionary<string, object?>
		{
			["iss"] = Issuer,
			["aud"] = "authenticated",
			["sub"] = Guid.NewGuid().ToString(),
			["role"] = "authenticated",
			["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
			["exp"] = now.AddMinutes(10).ToUnixTimeSeconds(),
		};
		var token = $"{B64(new { alg = "none", typ = "JWT" })}.{B64(payload)}.";
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Fact]
	public async Task Hs256_SignedWithAGuessedSecret_IsDenied()
	{
		await using var f = await StartAsync();
		var secret = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("an-attacker-chosen-secret-of-32-bytes!!")) { KeyId = f.Authority.CurrentKey.KeyId };
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(MintSymmetricOrOther(secret, SecurityAlgorithms.HmacSha256)));
	}

	[Fact]
	public async Task Hs256_SignedWithThePublicKeyAsSecret_IsDenied()
	{
		await using var f = await StartAsync();
		// The classic algorithm-confusion attack: the public key bytes used as the HMAC secret.
		var publicKey = f.Authority.CurrentKey.Rsa!.ExportSubjectPublicKeyInfo();
		var secret = new SymmetricSecurityKey(publicKey) { KeyId = f.Authority.CurrentKey.KeyId };
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(MintSymmetricOrOther(secret, SecurityAlgorithms.HmacSha256)));
	}

	[Fact]
	public async Task OtherAsymmetricAlgorithm_WithThePublishedKey_IsDenied()
	{
		await using var f = await StartAsync();
		// RS384 verifies against the published RSA key, so only the algorithm allow-list (RS256, ES256) stops it.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(MintSymmetricOrOther(f.Authority.CurrentKey, SecurityAlgorithms.RsaSha384)));
	}

	[Fact]
	public async Task MissingAuthorizationHeader_IsDenied()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(null));
	}

	[Fact]
	public async Task MalformedAuthorizationHeader_IsDenied()
	{
		await using var f = await StartAsync();
		var valid = f.Mint();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("not-a-jwt"));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf("a.b.c"));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(valid, scheme: "Basic")); // right token, wrong scheme
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(valid[..^4])); // truncated signature
	}

	[Fact]
	public async Task ServiceRoleShapedToken_IsDenied()
	{
		await using var f = await StartAsync();
		// The service_role key is a JWT with iss "supabase", no aud and no sub.
		var token = f.Authority.MintRaw("supabase", new Dictionary<string, object?> { ["role"] = "service_role", ["ref"] = "abcdefghijklmnopqrst" });
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Theory]
	[InlineData("anon")]
	[InlineData("service_role")]
	[InlineData("")]
	public async Task NonAuthenticatedRole_IsDenied(string role)
	{
		// Right issuer, audience and signature: only the role check stops it.
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(new() { ["role"] = role })));
	}

	[Fact]
	public async Task MissingRole_IsDenied()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(new() { ["role"] = null })));
	}

	[Fact]
	public async Task MissingSubject_IsDenied()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(new() { ["sub"] = null })));
	}

	[Fact]
	public async Task AnonymousUser_IsDeniedByDefault()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint(new() { ["is_anonymous"] = true })));
	}

	[Fact]
	public async Task AnonymousUser_IsAccepted_WhenAllowed()
	{
		await using var f = await StartAsync(Config(("AllowAnonymousUsers", "true")));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(new() { ["is_anonymous"] = true })));
	}

	[Fact]
	public async Task Token_FromUnregisteredClient_IsDenied()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.MintClient(Stranger)));
	}

	[Fact]
	public async Task Token_FromClientRegisteredUnderAnotherProvider_IsDenied()
	{
		await using var f = await StartAsync(registrations: [SupabaseProviderUnderTest.Client(Allowed, CoreProvider.Aws)]);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.MintClient()));
	}

	[Fact]
	public async Task DirectSession_IsDenied_WhenNotAllowed()
	{
		await using var f = await StartAsync(Config(("AllowDirectSessions", "false")));
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.Mint()));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.MintClient())); // a registered client still works
	}

	[Fact]
	public async Task ClientRemovedAfterIssuance_IsDenied()
	{
		await using var f = await StartAsync();
		var token = f.MintClient();
		Equal(HttpStatusCode.OK, await f.StatusOf(token));
		f.Host.Publish([]); // MicroZen state refresh: the client is gone.
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(token));
	}

	[Fact]
	public async Task BeforeAnyState_ClientTokenIsDenied_ButDirectSessionIsAccepted()
	{
		await using var f = await StartAsync(registrations: []);
		Equal(HttpStatusCode.Unauthorized, await f.StatusOf(f.MintClient()));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint())); // direct sessions do not use the registry
	}

	// ---- Scope --------------------------------------------------------------------------

	[Fact]
	public async Task TokenWithNoScope_GetsTheImpliedScope()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint())); // no scope claim, default ImpliedScopes = api/read
	}

	[Fact]
	public async Task IncomingTokenUseId_DoesNotSkipTheScopeCheck()
	{
		await using var f = await StartAsync();
		// Core skips the scope check for token_use = id. A custom auth hook could add that claim; it must never get through.
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(new() { ["token_use"] = "id", ["scope"] = "openid email" })));
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(new() { ["token_use"] = "id", ["scope"] = "openid" }, "ES256")));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(new() { ["token_use"] = "id", ["scope"] = "api/read" })));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(new() { ["token_use"] = "id" }))); // no scope: the implied scope still applies
	}

	[Fact]
	public async Task IncomingTokenUseAccess_IsScopeCheckedAsUsual()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(new() { ["token_use"] = "access", ["scope"] = "api/read" })));
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(new() { ["token_use"] = "access", ["scope"] = "openid" })));
	}

	[Fact]
	public async Task TokenWithItsOwnScope_IsNeverOverwritten()
	{
		await using var f = await StartAsync();
		// Supabase "scope" values such as openid and email do not grant api/read, and the implied scope must not replace them.
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint(new() { ["scope"] = "openid email" })));
	}

	[Fact]
	public async Task TokenWithTheRequiredScope_IsAccepted()
	{
		await using var f = await StartAsync();
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(new() { ["scope"] = "api/read" })));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(new() { ["scope"] = "openid api/write api/read" })));
	}

	[Fact]
	public async Task NoImpliedScope_AndNoScopeClaim_IsForbidden()
	{
		await using var f = await StartAsync(Config(("ImpliedScopes:0", "")));
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint()));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(new() { ["scope"] = "api/read" }))); // a hook-supplied scope still works
	}

	[Fact]
	public async Task CustomImpliedScope_IsUsed()
	{
		await using var f = await StartAsync(Config(("ImpliedScopes:0", "api/write")));
		Equal(HttpStatusCode.Forbidden, await f.StatusOf(f.Mint())); // api/read is required, only api/write is implied
	}

	// ---- Startup and key sets -----------------------------------------------------------

	[Fact]
	public async Task NoIssuers_FailsStartup()
	{
		var provider = new SupabaseProviderUnderTest(new Dictionary<string, string?>());
		await ThrowsAsync<InvalidOperationException>(() => StartAsync(provider: provider));
	}

	[Fact]
	public async Task BlankAudience_FailsStartup() =>
		await ThrowsAsync<InvalidOperationException>(() => StartAsync(Config(("Audience", " "))));

	[Fact]
	public async Task HttpIssuer_FailsStartup_WhenHttpsIsRequired()
	{
		const string http = "http://127.0.0.1:54321/auth/v1";
		var provider = new SupabaseProviderUnderTest(new Dictionary<string, string?> { ["MicroZen:Supabase:Issuers:0"] = http });
		await ThrowsAsync<OptionsValidationException>(() => StartAsync(provider: provider, authority: new FakeOidcAuthority(http)));
	}

	[Fact]
	public async Task HttpIssuer_IsAccepted_ForALocalSupabase_WhenHttpsIsNotRequired()
	{
		const string http = "http://127.0.0.1:54321/auth/v1";
		var provider = new SupabaseProviderUnderTest(
			new Dictionary<string, string?> { ["MicroZen:Supabase:Issuers:0"] = http },
			services => services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o => o.RequireHttpsMetadata = false));
		await using var f = await StartAsync(provider: provider, authority: new FakeOidcAuthority(http));
		Equal(HttpStatusCode.OK, await f.StatusOf(f.Mint(issuer: http)));
	}

	[Fact]
	public async Task EmptyJwks_RejectsEveryToken_AndLogsAWarning()
	{
		// A project still on the legacy HS256 secret publishes {"keys":[]}.
		var logs = new CapturedLogs();
		var provider = new SupabaseProviderUnderTest(null, services => services.AddLogging(b => b.AddProvider(logs)));
		var authority = new FakeOidcAuthority(Issuer); // no key added
		await using var host = await JwtTestHost.StartAsync(provider, authority, [], GrantType.AuthorizationCodeWithPKCE);
		var token = authority.MintRaw(Issuer, UserClaims(), new RsaSecurityKey(RSA.Create(2048)) { KeyId = "unpublished" });

		Equal(HttpStatusCode.Unauthorized, (await host.CallAsync(token)).StatusCode);
		Contains(logs.Warnings, w => w.Contains("no usable", StringComparison.Ordinal));
	}

	private sealed class CapturedLogs : ILoggerProvider
	{
		public List<string> Warnings { get; } = [];
		public ILogger CreateLogger(string categoryName) => new Capture(this);
		public void Dispose() { }

		private sealed class Capture(CapturedLogs owner) : ILogger
		{
			public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
			public bool IsEnabled(LogLevel logLevel) => true;
			public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
			{
				if (logLevel == LogLevel.Warning) lock (owner.Warnings) owner.Warnings.Add(formatter(state, exception));
			}
		}
	}
}

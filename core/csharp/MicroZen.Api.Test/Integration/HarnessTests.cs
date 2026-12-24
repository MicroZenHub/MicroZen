extern alias MicroZenCore;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using MicroZen.Core.Api.Test.Integration.Harness;
using static Xunit.Assert;
using Credentials = MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration;

/// <summary>
/// The shared token harness the provider packages reuse: <c>TokenSpec.Claims</c>, <c>OmitCognitoClaims</c>,
/// <c>MintRaw</c>, <c>AddEcKey</c> and <c>JwtTestHost</c> configuration.
/// </summary>
public class HarnessTests
{
	private const string Issuer = "https://issuer.test/auth/v1";
	private static readonly JwtSecurityTokenHandler Reader = new();

	private static JwtSecurityToken Read(string token) => Reader.ReadJwtToken(token);

	private static TokenSpec Spec() => new() { Issuer = Issuer, ClientId = "c1" };

	private static FakeOidcAuthority Authority()
	{
		var authority = new FakeOidcAuthority(Issuer);
		authority.AddKey();
		return authority;
	}

	// ---- TokenSpec ---------------------------------------------------------------------

	[Fact]
	public void Mint_Default_IsUnchangedCognitoShape()
	{
		var jwt = Read(Authority().Mint(Spec()));
		Equal("access", jwt.Payload["token_use"]);
		Equal("c1", jwt.Payload["client_id"]);
		Equal("user-1", jwt.Subject);
		Equal("api/read", jwt.Payload["scope"]);
	}

	[Fact]
	public void Claims_AddAndOverride_AndNullRemoves()
	{
		var token = Authority().Mint(Spec() with
		{
			Claims = new Dictionary<string, object?>
			{
				["permissions"] = new[] { "read:x" },
				["scope"] = "openid email",
				["sub"] = null,
				["client_id"] = null,
			},
		});
		var jwt = Read(token);
		Equal("openid email", jwt.Payload["scope"]);
		Contains("permissions", jwt.Payload.Keys);
		DoesNotContain("sub", jwt.Payload.Keys);
		DoesNotContain("client_id", jwt.Payload.Keys);
		Equal("access", jwt.Payload["token_use"]); // untouched
	}

	[Fact]
	public void NullTokenUse_SetsNeitherTokenUseNorClientId()
	{
		var jwt = Read(Authority().Mint(Spec() with { TokenUse = null }));
		DoesNotContain("token_use", jwt.Payload.Keys);
		DoesNotContain("client_id", jwt.Payload.Keys);
		Equal("user-1", jwt.Subject);
	}

	[Theory]
	[InlineData("access")]
	[InlineData("id")]
	public void OmitCognitoClaims_DropsTokenUseClientIdAndDefaultAudience(string tokenUse)
	{
		var jwt = Read(Authority().Mint(Spec() with { TokenUse = tokenUse, OmitCognitoClaims = true }));
		DoesNotContain("token_use", jwt.Payload.Keys);
		DoesNotContain("client_id", jwt.Payload.Keys);
		DoesNotContain("aud", jwt.Payload.Keys);
		Equal("user-1", jwt.Subject);
	}

	[Fact]
	public void OmitCognitoClaims_StillAllowsClaimsToAddThemBack()
	{
		var jwt = Read(Authority().Mint(Spec() with
		{
			OmitCognitoClaims = true,
			Audience = "authenticated",
			Claims = new Dictionary<string, object?> { ["role"] = "authenticated" },
		}));
		Equal("authenticated", jwt.Payload["role"]);
		Contains("authenticated", jwt.Audiences);
	}

	// ---- MintRaw -----------------------------------------------------------------------

	[Fact]
	public void MintRaw_AddsOnlyIssuerAndTimes()
	{
		var token = Authority().MintRaw(Issuer, new Dictionary<string, object?> { ["sub"] = "u", ["aud"] = "authenticated", ["role"] = "authenticated" });
		var jwt = Read(token);
		Equal(Issuer, jwt.Issuer);
		Equal(["aud", "exp", "iat", "iss", "nbf", "role", "sub"], jwt.Payload.Keys.Order().ToArray());
		Equal("RS256", jwt.Header.Alg);
		True(jwt.ValidTo > DateTime.UtcNow);
	}

	[Fact]
	public void MintRaw_CallerControlsTimes_AndNullDropsAClaim()
	{
		var past = DateTimeOffset.UtcNow.AddHours(-2);
		var jwt = Read(Authority().MintRaw(Issuer, new Dictionary<string, object?>
		{
			["exp"] = past.ToUnixTimeSeconds(),
			["nbf"] = null,
		}));
		True(jwt.ValidTo < DateTime.UtcNow);
		DoesNotContain("nbf", jwt.Payload.Keys);
	}

	[Fact]
	public void MintRaw_IssuerParameterWins_AndKeyCanBeForged()
	{
		var authority = Authority();
		var jwt = Read(authority.MintRaw("https://other.test", new Dictionary<string, object?> { ["iss"] = "https://spoofed.test" }, authority.ForgedKey()));
		Equal("https://other.test", jwt.Issuer);
		Equal(authority.CurrentKey.KeyId, jwt.Header.Kid); // forged key reuses the real kid
	}

	[Fact]
	public void MintRaw_HeaderParameter_SetsTyp_AndKeepsAlgAndKid()
	{
		var authority = Authority();
		var jwt = Read(authority.MintRaw(Issuer, null, null, new Dictionary<string, object> { ["typ"] = "at+jwt" }));
		Equal("at+jwt", jwt.Header.Typ);
		Equal("RS256", jwt.Header.Alg);
		Equal(authority.CurrentKey.KeyId, jwt.Header.Kid);
	}

	[Fact]
	public async Task MintRaw_RsaToken_IsValidatedByTheHost()
	{
		// A token minted with MintRaw is a real signed token: the Cognito package accepts one that has the Cognito claims.
		var cognito = new CognitoProviderUnderTest();
		var registration = CognitoProviderUnderTest.Client("c1");
		var issuer = cognito.IssuerFor(registration);
		var authority = new FakeOidcAuthority(issuer);
		authority.AddKey();
		await using var host = await JwtTestHost.StartAsync(cognito, authority, [registration], GrantType.ClientCredentials);

		var token = authority.MintRaw(issuer, new Dictionary<string, object?> { ["token_use"] = "access", ["client_id"] = "c1", ["scope"] = "api/read", ["sub"] = "c1" });

		Equal(HttpStatusCode.OK, (await host.CallAsync(token)).StatusCode);
	}

	// ---- AddEcKey ----------------------------------------------------------------------

	private static async Task<JsonWebKeySet> FetchJwksAsync(FakeOidcAuthority authority)
	{
		using var http = new HttpClient(authority.Handler);
		return new JsonWebKeySet(await http.GetStringAsync(authority.Issuer + "/.well-known/jwks.json"));
	}

	private static Task<TokenValidationResult> ValidateAsync(string token, JsonWebKeySet set) =>
		Reader.ValidateTokenAsync(token, new TokenValidationParameters
		{
			ValidIssuer = Issuer,
			ValidateAudience = false,
			IssuerSigningKeys = set.GetSigningKeys(),
		});

	[Fact]
	public async Task AddEcKey_IsPublishedInJwks_AlongsideRsa()
	{
		var authority = Authority();
		var ec = authority.AddEcKey();

		var set = await FetchJwksAsync(authority);

		Equal(2, set.Keys.Count);
		var published = Single(set.Keys, k => k.Kid == ec.KeyId);
		Equal("EC", published.Kty);
		Equal("P-256", published.Crv);
		Contains(set.Keys, k => k.Kty == "RSA");
	}

	[Fact]
	public void AddEcKey_DoesNotChangeCurrentKey_SoMintStillSignsWithRsa()
	{
		var authority = Authority();
		var rsa = authority.CurrentKey;
		authority.AddEcKey();

		Equal(rsa.KeyId, authority.CurrentKey.KeyId);
		Equal("RS256", Read(authority.Mint(Spec())).Header.Alg);
	}

	[Fact]
	public async Task MintRaw_WithEcKey_SignsEs256_AndVerifiesAgainstPublishedJwks()
	{
		var authority = Authority();
		var ec = authority.AddEcKey();
		var token = authority.MintRaw(Issuer, new Dictionary<string, object?> { ["sub"] = "u" }, ec);

		var jwt = Read(token);
		Equal("ES256", jwt.Header.Alg);
		Equal(ec.KeyId, jwt.Header.Kid);

		var result = await ValidateAsync(token, await FetchJwksAsync(authority));
		True(result.IsValid, result.Exception?.Message);
	}

	[Fact]
	public async Task EcToken_SignedByAnotherEcKey_FailsAgainstPublishedJwks()
	{
		var authority = Authority();
		var ec = authority.AddEcKey();
		var stranger = new ECDsaSecurityKey(ECDsa.Create(ECCurve.NamedCurves.nistP256)) { KeyId = ec.KeyId };
		var token = authority.MintRaw(Issuer, null, stranger);

		var result = await ValidateAsync(token, await FetchJwksAsync(authority));
		False(result.IsValid);
	}

	[Fact]
	public async Task Rotate_DropsEcKeysToo()
	{
		var authority = Authority();
		authority.AddEcKey();
		authority.Rotate();

		var set = await FetchJwksAsync(authority);
		Single(set.Keys);
		Equal("RSA", set.Keys[0].Kty);
	}

	// ---- JwtTestHost configuration -----------------------------------------------------

	private sealed class ConfiguredCognito(IReadOnlyDictionary<string, string?> configuration) : IAuthProviderUnderTest
	{
		private readonly CognitoProviderUnderTest _inner = new();
		public string Name => "configured-cognito";
		public IReadOnlyDictionary<string, string?> Configuration { get; } = configuration;
		public string IssuerFor(Credentials registration) => _inner.IssuerFor(registration);
		public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, GrantType[] grantTypes) =>
			_inner.AddAuthentication(builder, services, grantTypes);
	}

	private static async Task<JwtTestHost> StartAsync(IAuthProviderUnderTest provider, IReadOnlyDictionary<string, string?>? config = null)
	{
		var registration = CognitoProviderUnderTest.Client("c1");
		var authority = new FakeOidcAuthority(provider.IssuerFor(registration));
		authority.AddKey();
		return config is null
			? await JwtTestHost.StartAsync(provider, authority, [registration], GrantType.ClientCredentials)
			: await JwtTestHost.StartAsync(provider, authority, [registration], config, GrantType.ClientCredentials);
	}

	[Fact]
	public async Task Configuration_DefaultInterfaceMember_IsEmpty()
	{
		IAuthProviderUnderTest provider = new CognitoProviderUnderTest();
		Empty(provider.Configuration);

		await using var host = await StartAsync(provider);

		Equal("test-key", host.Configuration["MicroZen:APIKey"]); // harness defaults are still there
		Null(host.Configuration["MicroZen:Test:Flag"]);
	}

	[Fact]
	public async Task Configuration_FromProvider_IsMergedIntoHost()
	{
		var provider = new ConfiguredCognito(new Dictionary<string, string?> { ["MicroZen:Test:Flag"] = "from-provider" });

		await using var host = await StartAsync(provider);

		Equal("from-provider", host.Configuration["MicroZen:Test:Flag"]);
	}

	[Fact]
	public async Task Configuration_FromStartAsync_WinsOverProvider_AndOverDefaults()
	{
		var provider = new ConfiguredCognito(new Dictionary<string, string?> { ["MicroZen:Test:Flag"] = "from-provider", ["MicroZen:Test:Only"] = "provider-only" });
		var config = new Dictionary<string, string?> { ["MicroZen:Test:Flag"] = "from-start", ["MicroZen:APIKey"] = "other-key" };

		await using var host = await StartAsync(provider, config);

		Equal("from-start", host.Configuration["MicroZen:Test:Flag"]);
		Equal("provider-only", host.Configuration["MicroZen:Test:Only"]);
		Equal("other-key", host.Configuration["MicroZen:APIKey"]);
	}
}

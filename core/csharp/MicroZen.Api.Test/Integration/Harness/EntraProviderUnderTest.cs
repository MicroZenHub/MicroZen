extern alias MicroZenCore;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Auth.Entra;
using Credentials = MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;
using ProviderKind = MicroZenCore::MicroZen.Grpc.V1.Provider;

namespace MicroZen.Core.Api.Test.Integration.Harness;

/// <summary>
/// Microsoft Entra: the issuer is the tenant's v2.0 (or v1.0) issuer, as built by <see cref="EntraAuthProvider"/>.
/// Keys for each tenant and token version come from their own <see cref="FakeOidcAuthority"/>, laid out like the real metadata URLs.
/// </summary>
public sealed class EntraProviderUnderTest : IAuthProviderUnderTest
{
	public const string Host = "https://login.microsoftonline.com";
	public const string TenantA = "11111111-1111-1111-1111-111111111111";
	public const string TenantB = "33333333-3333-3333-3333-333333333333";
	/// <summary>This API's application (client) id: the <c>aud</c> of a v2.0 token.</summary>
	public const string ApiId = "22222222-2222-2222-2222-222222222222";
	/// <summary>This API's Application ID URI: the <c>aud</c> a v1.0 token usually has.</summary>
	public const string ApiUri = "api://22222222-2222-2222-2222-222222222222";

	private readonly ConcurrentDictionary<(string Tenant, string Version), FakeOidcAuthority> _authorities = new();
	private readonly Dictionary<string, string?> _config = new();

	/// <summary>The claim types of the last principal that passed validation (after the package's own changes).</summary>
	public IReadOnlyList<Claim> LastValidatedClaims { get; private set; } = [];

	/// <param name="tenants">Written to <c>MicroZen:Entra:Tenants</c>. Defaults to <see cref="TenantA"/>.</param>
	/// <param name="audiences">Written to <c>MicroZen:Entra:Audiences</c>. Defaults to the API id and URI. Pass an empty array for none.</param>
	/// <param name="extra">Further keys, for example <c>MicroZen:Entra:AcceptedTokenVersions:0</c>.</param>
	public EntraProviderUnderTest(string[]? tenants = null, string[]? audiences = null, IReadOnlyDictionary<string, string?>? extra = null)
	{
		var t = tenants ?? [TenantA];
		for (var i = 0; i < t.Length; i++) _config[$"MicroZen:Entra:Tenants:{i}"] = t[i];
		var a = audiences ?? [ApiId, ApiUri];
		for (var i = 0; i < a.Length; i++) _config[$"MicroZen:Entra:Audiences:{i}"] = a[i];
		foreach (var (key, value) in extra ?? new Dictionary<string, string?>()) _config[key] = value;
	}

	public string Scheme { get; init; } = JwtBearerDefaults.AuthenticationScheme;

	public string Name => "entra";

	public IReadOnlyDictionary<string, string?> Configuration => _config;

	public string IssuerFor(Credentials registration) => V2Issuer(TenantA);

	public static string V2Issuer(string tenant) => $"{Host}/{tenant}/v2.0";

	public static string V1Issuer(string tenant) => $"https://sts.windows.net/{tenant}/";

	/// <summary>
	/// The authority for a tenant and token version (<c>"2.0"</c> or <c>"1.0"</c>), created with one key on first use.
	/// v2.0 metadata is at <c>{host}/{tenant}/v2.0/.well-known/...</c>; v1.0 metadata is at <c>{host}/{tenant}/.well-known/...</c>.
	/// </summary>
	public FakeOidcAuthority Authority(string tenant, string version) => _authorities.GetOrAdd((tenant, version), _ =>
	{
		var authority = new FakeOidcAuthority(version == "2.0" ? V2Issuer(tenant) : $"{Host}/{tenant}");
		authority.AddKey();
		return authority;
	});

	public void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, GrantType[] grantTypes)
	{
		new EntraAuthProvider().AddAuthentication(builder, services, grantTypes, Scheme);

		// One backchannel for every tenant and version. PostConfigure runs after the host points the backchannel at one authority.
		services.PostConfigureAll<JwtBearerOptions>(o =>
		{
			o.BackchannelHttpHandler = new RoutingHandler(_authorities);
			var inner = o.Events.OnTokenValidated;
			o.Events.OnTokenValidated = async context =>
			{
				await inner(context);
				if (context.Result?.Failure is null) LastValidatedClaims = context.Principal!.Claims.ToList();
			};
		});
	}

	public static Credentials Client(string clientId, string secret = "0123456789abcdef0123456789abcdef") => new()
	{
		ClientId = clientId,
		ClientSecret = secret,
		Provider = ProviderKind.Azure,
	};

	private sealed class RoutingHandler(ConcurrentDictionary<(string Tenant, string Version), FakeOidcAuthority> authorities) : HttpMessageHandler
	{
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var url = request.RequestUri!.ToString();
			foreach (var authority in authorities.Values)
			{
				if (url == authority.Issuer + "/.well-known/openid-configuration" || url == authority.Issuer + "/.well-known/jwks.json")
					return await new HttpMessageInvoker(authority.Handler).SendAsync(request, cancellationToken);
			}
			return new HttpResponseMessage(HttpStatusCode.NotFound);
		}
	}
}

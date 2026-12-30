extern alias MicroZenCore;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Reactive.Subjects;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using CoreState = MicroZenCore::MicroZen.Core.State.MicroZenOAuth2State;
using CoreOAuth2State = MicroZenCore::MicroZen.Core.State.OAuth2State;
using CoreClient = MicroZenCore::MicroZen.Grpc.V1.ClientsGrpcService.ClientsGrpcServiceClient;
using Credentials = MicroZenCore::MicroZen.Grpc.V1.OAuth2Credentials;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Integration.Harness;

/// <summary>
/// The seam a provider package (one per provider package) implements so the same
/// token cases run against it. A new provider adds one implementation of this and one test class.
/// </summary>
public interface IAuthProviderUnderTest
{
	string Name { get; }

	/// <summary>The <c>iss</c> the provider expects for the given client registration.</summary>
	string IssuerFor(Credentials registration);

	/// <summary>The authentication scheme the provider registers under, and the host's default scheme. "Bearer" unless a test names another (#158).</summary>
	string Scheme => JwtBearerDefaults.AuthenticationScheme;

	/// <summary>Registers the provider's JWT validation exactly as the real entry point does.</summary>
	void AddAuthentication(AuthenticationBuilder builder, IServiceCollection services, GrantType[] grantTypes);

	/// <summary>
	/// Configuration the provider reads (for example <c>MicroZen:Supabase:Issuers</c>), merged by
	/// <see cref="JwtTestHost"/> over the defaults. A config passed to <c>StartAsync</c> wins over this.
	/// </summary>
	IReadOnlyDictionary<string, string?> Configuration => new Dictionary<string, string?>();
}

/// <summary>
/// A real <c>TestServer</c> running the real provider validation, with one protected endpoint
/// and a <see cref="FakeOidcAuthority"/> behind the JWT backchannel.
/// </summary>
public sealed class JwtTestHost : IAsyncDisposable
{
	public const string ProtectedPath = "/protected";

	/// <summary>Echoes what the real <c>ICallerIdentityResolver</c> makes of the validated principal (#79).</summary>
	public const string WhoAmIPath = "/whoami";

	/// <summary>Resolves the caller through the real resolver and identity links; "unlinked", a Guid, or "null" (#154).</summary>
	public const string WhoAmILinkedPath = "/whoami-linked";

	/// <summary>Provisions the validated caller through the real link service and returns the new user Guid (#154).</summary>
	public const string ProvisionPath = "/provision";

	private readonly WebApplication _app;
	private readonly CoreState _state;

	public HttpClient Client { get; }

	/// <summary>The host's services, for tests that read the in-memory identity link store.</summary>
	public IServiceProvider Services => _app.Services;

	/// <summary>The configuration the host was built with.</summary>
	public IConfiguration Configuration { get; }

	private JwtTestHost(WebApplication app, CoreState state, IConfiguration configuration)
	{
		_app = app;
		Configuration = configuration;
		_state = state;
		Client = app.GetTestClient();
	}

	/// <summary>
	/// Starts a host that accepts <paramref name="grantTypes"/> for the clients in <paramref name="registrations"/>.
	/// </summary>
	public static Task<JwtTestHost> StartAsync(
		IAuthProviderUnderTest provider,
		FakeOidcAuthority authority,
		IEnumerable<Credentials> registrations,
		params GrantType[] grantTypes) =>
		StartAsync(provider, authority, registrations, null, grantTypes);

	/// <summary>
	/// Same, with <paramref name="config"/> added to the host configuration. Order, last wins: the harness defaults,
	/// <see cref="IAuthProviderUnderTest.Configuration"/>, then <paramref name="config"/>.
	/// </summary>
	public static async Task<JwtTestHost> StartAsync(
		IAuthProviderUnderTest provider,
		FakeOidcAuthority authority,
		IEnumerable<Credentials> registrations,
		IReadOnlyDictionary<string, string?>? config,
		params GrantType[] grantTypes)
	{
		var builder = WebApplication.CreateBuilder();
		builder.WebHost.UseTestServer();
		builder.Logging.ClearProviders(); builder.Logging.AddFilter("Microsoft.AspNetCore.Authentication", LogLevel.Debug);
		builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
		{
			["MicroZen:AuthorityUrl"] = "http://localhost",
			["MicroZen:APIKey"] = "test-key",
		});
		builder.Configuration.AddInMemoryCollection(provider.Configuration);
		if (config is not null) builder.Configuration.AddInMemoryCollection(config);

		// Core state is normally filled by polling the MicroZen authority over gRPC. Tests fill it directly.
		var state = new CoreState(
			builder.Configuration,
			NullLogger<CoreState>.Instance,
			new CoreClient(GrpcChannel.ForAddress("http://localhost")));
		if (registrations.Any()) Publish(state, registrations);
		builder.Services.AddSingleton(state);

		System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();
		provider.AddAuthentication(builder.Services.AddAuthentication(provider.Scheme), builder.Services, grantTypes);

		// Send discovery + JWKS requests to the in-process authority. Nothing else about validation is touched.
		builder.Services.ConfigureAll<JwtBearerOptions>(o =>
		{
			o.BackchannelHttpHandler = authority.Handler;
			o.RefreshInterval = TimeSpan.FromSeconds(1); // lowest the library allows; makes key rotation testable
		});
		// The real default policy (authenticated + required scope), as AddMicroZenAuth registers it.
		MicroZenCore::MicroZen.Core.Authorization.ScopeAuthorization.AddMicroZenScopePolicy(builder.Services, builder.Configuration);

		// Real resolver and link service over a per-host InMemory store, for the *-linked endpoints.
		var databaseName = $"JwtTestHost_{Guid.NewGuid():N}";
		builder.Services.AddDbContext<MicroZen.Api.Context.MicroZenContext>(o => o.UseInMemoryDatabase(databaseName));
		builder.Services.AddScoped<MicroZen.Api.Security.Identity.IIdentityLinkService, MicroZen.Api.Security.Identity.IdentityLinkService>();
		builder.Services.AddScoped<MicroZen.Api.Security.Identity.ICallerIdentityResolver, MicroZen.Api.Security.Identity.CallerIdentityResolver>();

		var app = builder.Build();
		app.UseAuthentication();
		app.UseAuthorization();
		app.MapGet(ProtectedPath, () => "ok").RequireAuthorization();
		var resolver = new MicroZen.Api.Security.Identity.CallerIdentityResolver(builder.Configuration);
		app.MapGet(WhoAmIPath, (Microsoft.AspNetCore.Http.HttpContext http) => resolver.GetUserId(http.User)?.ToString() ?? "null").RequireAuthorization();
		app.MapGet(WhoAmILinkedPath, async (Microsoft.AspNetCore.Http.HttpContext http, MicroZen.Api.Security.Identity.ICallerIdentityResolver caller) =>
		{
			var who = await caller.ResolveAsync(MicroZen.Core.Api.Test.Services.TestServerCallContext.CreateFor(http.User));
			return who.UserId?.ToString() ?? (who.Unlinked is null ? "null" : "unlinked");
		}).RequireAuthorization();
		app.MapPost(ProvisionPath, async (Microsoft.AspNetCore.Http.HttpContext http, MicroZen.Api.Security.Identity.ICallerIdentityResolver caller, MicroZen.Api.Security.Identity.IIdentityLinkService links) =>
		{
			var who = await caller.ResolveAsync(MicroZen.Core.Api.Test.Services.TestServerCallContext.CreateFor(http.User));
			if (who.UserId is { } existing) return existing.ToString();
			return who.Unlinked is { } identity ? (await links.EnsureUserAsync(identity, http.User.FindFirst("email")?.Value)).ToString() : "null";
		}).RequireAuthorization();
		await app.StartAsync();
		return new JwtTestHost(app, state, builder.Configuration);
	}

	/// <summary>Replaces the allowed-client list, as a successful poll of the MicroZen authority would.</summary>
	public void Publish(IEnumerable<Credentials> registrations) => Publish(_state, registrations);

	private static void Publish(CoreState state, IEnumerable<Credentials> registrations)
	{
		var subject = (BehaviorSubject<CoreOAuth2State?>)typeof(CoreState)
			.GetField("_oauth2Subject", BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(state)!;
		subject.OnNext(new CoreOAuth2State { ClientCredentials = registrations.ToList() });
	}

	public Task<HttpResponseMessage> CallAsync(string? bearerToken, string scheme = "Bearer")
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, ProtectedPath);
		if (bearerToken is not null)
			request.Headers.Authorization = new AuthenticationHeaderValue(scheme, bearerToken);
		return Client.SendAsync(request);
	}

	/// <summary>The user id the resolver extracts from a validated token, or "null" when unmappable.</summary>
	public async Task<string> WhoAmIAsync(string bearerToken)
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, WhoAmIPath);
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
		var response = await Client.SendAsync(request);
		response.EnsureSuccessStatusCode();
		return await response.Content.ReadAsStringAsync();
	}

	/// <summary>"unlinked", the user Guid (Guid claim or live link), or "null" (unmappable) for a validated token (#154).</summary>
	public Task<string> WhoAmILinkedAsync(string bearerToken) => SendAsync(HttpMethod.Get, WhoAmILinkedPath, bearerToken);

	/// <summary>Provisions the caller (as UpsertOrganization(Id = 0) would) and returns the user Guid, or "null".</summary>
	public Task<string> ProvisionAsync(string bearerToken) => SendAsync(HttpMethod.Post, ProvisionPath, bearerToken);

	private async Task<string> SendAsync(HttpMethod method, string path, string bearerToken)
	{
		using var request = new HttpRequestMessage(method, path);
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
		var response = await Client.SendAsync(request);
		response.EnsureSuccessStatusCode();
		return await response.Content.ReadAsStringAsync();
	}

	/// <summary>Counts of (organization users, live identity links) in the host's InMemory store.</summary>
	public async Task<(int Users, int Links)> CountsAsync()
	{
		await using var scope = _app.Services.CreateAsyncScope();
		var db = scope.ServiceProvider.GetRequiredService<MicroZen.Api.Context.MicroZenContext>();
		return (await db.OrganizationUsers.IgnoreQueryFilters().CountAsync(), await db.OrganizationUserIdentities.IgnoreQueryFilters().CountAsync());
	}

	public async ValueTask DisposeAsync()
	{
		Client.Dispose();
		await _app.StopAsync();
		await _app.DisposeAsync();
		_state.Dispose();
	}
}

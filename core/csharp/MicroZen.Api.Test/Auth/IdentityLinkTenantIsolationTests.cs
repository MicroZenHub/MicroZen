using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Api.Context;
using MicroZen.Api.Security.Identity;
using Microsoft.EntityFrameworkCore;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Auth;

/// <summary>
/// The real host pipeline whose resolver serves two non-Guid callers: Google A and Auth0 B (#154 8.3).
/// The provider of a request comes from <see cref="ProviderHeader"/> because the host runs one provider; the
/// real <see cref="CallerIdentityResolver"/> and <see cref="IdentityLinkService"/> do everything else.
/// </summary>
public class LinkedApiFactory : MicroZenApiFactory
{
	public const string ProviderHeader = "X-Test-Provider";

	protected override void ConfigureWebHost(IWebHostBuilder builder)
	{
		base.ConfigureWebHost(builder);
		builder.ConfigureTestServices(services =>
		{
			services.AddHttpContextAccessor();
			services.AddScoped<ICallerIdentityResolver>(sp =>
			{
				var provider = sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext?.Request.Headers[ProviderHeader].ToString();
				var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["MicroZen:Provider"] = provider }).Build();
				return new CallerIdentityResolver(config, sp.GetRequiredService<IIdentityLinkService>());
			});
		});
	}
}

/// <summary>
/// #154 through the real pipeline: two non-Guid callers provision through <c>UpsertOrganization(Id = 0)</c>, then each is
/// confined to their own tenant on every cross-tenant route; an unprovisioned caller gets nothing and writes nothing.
/// </summary>
public class IdentityLinkTenantIsolationTests(LinkedApiFactory factory) : IClassFixture<LinkedApiFactory>
{
	private const string GoogleSub = "110248495921238986420", Auth0Sub = "auth0|abc123", NobodySub = "auth0|nobody";

	private HttpClient Google() => Caller("google", "https://accounts.google.com", GoogleSub);
	private HttpClient Auth0() => Caller("auth0", "https://acme.us.auth0.com/", Auth0Sub);
	private HttpClient Nobody() => Caller("auth0", "https://acme.us.auth0.com/", NobodySub);

	private HttpClient Caller(string provider, string issuer, string sub)
	{
		var client = factory.CreateClient();
		client.DefaultRequestHeaders.Add(MicroZenApiFactory.AuthenticateHeader, "true");
		client.DefaultRequestHeaders.Add(MicroZenApiFactory.SubjectHeader, sub);
		client.DefaultRequestHeaders.Add(MicroZenApiFactory.IssuerHeader, issuer);
		client.DefaultRequestHeaders.Add(LinkedApiFactory.ProviderHeader, provider);
		return client;
	}

	private static async Task<int> CreateOrganizationAsync(HttpClient http, string name)
	{
		var response = await http.PutAsync($"/api/v1/organization?id=0&name={name}&description=d&avatarUrl=a&websiteUrl=w", new StringContent(""));
		Equal(HttpStatusCode.OK, response.StatusCode);
		using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
		return json.RootElement.GetProperty("id").GetInt32();
	}

	private static async Task<int> CreateClientAsync(HttpClient http, int organizationId)
	{
		var response = await http.PostAsync("/api/v1/client", new StringContent(
			$$"""{"name":"c{{organizationId}}","description":"d","type":"API","organizationId":{{organizationId}}}""", System.Text.Encoding.UTF8, "application/json"));
		Equal(HttpStatusCode.OK, response.StatusCode);
		using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
		return json.RootElement.GetProperty("id").GetInt32();
	}

	/// <summary>Seeds a live API key for the client (RequestClientApiKey needs OAuth credentials a fresh client lacks).</summary>
	private async Task<string> SeedApiKeyAsync(int clientId)
	{
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<MicroZenContext>();
		var key = $"mcz_link_{clientId}_{Guid.NewGuid():N}";
		db.ClientAPIKeys.Add(new MicroZen.Api.Entities.ClientAPIKey { Id = Guid.NewGuid(), ApiKey = key, ClientId = clientId });
		await db.SaveChangesAsync();
		return key;
	}

	private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string route, string? json)
	{
		using var request = new HttpRequestMessage(new HttpMethod(method), route);
		if (json is not null) request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
		else if (method is "POST" or "PUT" or "DELETE") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
		return await client.SendAsync(request);
	}

	/// <summary>The cross-tenant routes of <see cref="TenantIsolationIntegrationTests.CrossTenantRoutes"/>, aimed at the given org and client.</summary>
	private static IEnumerable<(string Name, string Method, string Route, string? Json)> Routes(int org, int client, string apiKey) =>
	[
		("GetClient", "GET", $"/api/v1/client/{client}", null),
		("UpdateClient", "PUT", $"/api/v1/client/{client}", """{"name":"x","description":"d"}"""),
		("DeleteClient", "DELETE", $"/api/v1/client/{client}", null),
		("AuthorizeClients", "POST", $"/api/v1/client/{client}/allow", """{"authorizedClients":[]}"""),
		("DisallowClients", "POST", $"/api/v1/client/{client}/disallow", """{"disallowedClients":[]}"""),
		("GetOrganization", "GET", $"/api/v1/organization/{org}", null),
		("UpsertOrganization", "PUT", $"/api/v1/organization?id={org}&name=x", null),
		("DisableOrganization", "DELETE", $"/api/v1/organization/{org}/disable", null),
		("EnableOrganization", "PUT", $"/api/v1/organization/{org}/enable", null),
		("GetOrganizationUsers", "GET", $"/api/v1/users/organization/{org}", null),
		("RequestClientApiKey", "POST", "/api/v1/client-api-key", $$"""{"clientId":{{client}}}"""),
		("UpdateClientApiKey", "PUT", "/api/v1/client-api-key", $$"""{"apiKey":"{{apiKey}}"}"""),
		("DisableClientApiKey", "DELETE", "/api/v1/client-api-key", $$"""{"apiKey":"{{apiKey}}"}"""),
	];

	[Fact]
	public async Task GoogleA_And_Auth0B_ProvisionThemselves_ThenAreConfinedToTheirOwnTenant()
	{
		var orgA = await CreateOrganizationAsync(Google(), "OrgOfA");
		var orgB = await CreateOrganizationAsync(Auth0(), "OrgOfB");
		NotEqual(orgA, orgB);
		var clientA = await CreateClientAsync(Google(), orgA);
		var clientB = await CreateClientAsync(Auth0(), orgB);
		var keyA = await SeedApiKeyAsync(clientA);
		var keyB = await SeedApiKeyAsync(clientB);

		// own data works
		Equal(HttpStatusCode.OK, (await Google().GetAsync($"/api/v1/organization/{orgA}")).StatusCode);
		Equal(HttpStatusCode.OK, (await Google().GetAsync($"/api/v1/client/{clientA}")).StatusCode);
		Equal(HttpStatusCode.OK, (await Google().GetAsync($"/api/v1/users/organization/{orgA}")).StatusCode);
		Equal(HttpStatusCode.OK, (await Auth0().GetAsync($"/api/v1/organization/{orgB}")).StatusCode);

		// each caller on every cross-tenant route, aimed at the other's data
		var notForbidden = new List<string>();
		foreach (var (name, method, route, json) in Routes(orgA, clientA, keyA))
			if ((await SendAsync(Auth0(), method, route, json)).StatusCode != HttpStatusCode.Forbidden) notForbidden.Add($"B -> A: {name}");
		foreach (var (name, method, route, json) in Routes(orgB, clientB, keyB))
			if ((await SendAsync(Google(), method, route, json)).StatusCode != HttpStatusCode.Forbidden) notForbidden.Add($"A -> B: {name}");
		Empty(notForbidden);

		// a missing id is NotFound, not Forbidden
		Equal(HttpStatusCode.NotFound, (await Google().GetAsync("/api/v1/organization/987654")).StatusCode);

		// lists hold only the caller's own organization
		var orgs = await Google().GetStringAsync("/api/v1/organizations");
		Contains("OrgOfA", orgs);
		DoesNotContain("OrgOfB", orgs);
	}

	[Fact]
	public async Task UnprovisionedCaller_IsDeniedEverywhere_AndNothingIsCreated()
	{
		var orgA = await CreateOrganizationAsync(Google(), "OrgOfA2");
		var clientA = await CreateClientAsync(Google(), orgA);
		var keyA = await SeedApiKeyAsync(clientA);
		var (users, links) = await CountsAsync();

		var notForbidden = new List<string>();
		foreach (var (name, method, route, json) in Routes(orgA, clientA, keyA))
			if ((await SendAsync(Nobody(), method, route, json)).StatusCode != HttpStatusCode.Forbidden) notForbidden.Add(name);
		Empty(notForbidden);
		Equal(HttpStatusCode.Forbidden, (await Nobody().GetAsync("/api/v1/organizations")).StatusCode);
		Equal(HttpStatusCode.Forbidden, (await Nobody().GetAsync("/api/v1/clients?type=API")).StatusCode);

		Equal((users, links), await CountsAsync());
	}

	private async Task<(int Users, int Links)> CountsAsync()
	{
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<MicroZenContext>();
		return (await db.OrganizationUsers.IgnoreQueryFilters().CountAsync(), await db.OrganizationUserIdentities.IgnoreQueryFilters().CountAsync());
	}
}

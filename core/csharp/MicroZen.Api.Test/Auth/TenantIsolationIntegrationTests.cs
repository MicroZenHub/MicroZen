using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Api.Context;
using MicroZen.Api.Entities;
using MicroZen.Api.Entities.AuthCredentials;
using MicroZen.Grpc.V1;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Auth;

/// <summary>
/// #79 through the real pipeline (JSON transcoding, [Authorize], DI wiring): a caller in org A gets 403 (or an
/// empty list) for org B's data on every route, and 2xx for its own. Catches a service missed in DI wiring.
/// </summary>
public class TenantIsolationIntegrationTests(MicroZenApiFactory factory) : IClassFixture<MicroZenApiFactory>
{
	private static readonly Guid UserA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
	private static readonly Guid UserB = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
	private const int OrgA = 101, OrgB = 102, ClientA = 110, ClientB = 120;
	private const string KeyA = "mcz_int_key_a", KeyB = "mcz_int_key_b";
	private static readonly object SeedLock = new();

	private HttpClient As(Guid? sub)
	{
		Seed();
		var client = factory.CreateClient();
		client.DefaultRequestHeaders.Add(MicroZenApiFactory.AuthenticateHeader, "true");
		if (sub is { } id) client.DefaultRequestHeaders.Add(MicroZenApiFactory.SubjectHeader, id.ToString());
		return client;
	}

	private void Seed()
	{
		lock (SeedLock)
		{
			using var scope = factory.Services.CreateScope();
			var db = scope.ServiceProvider.GetRequiredService<MicroZenContext>();
			if (db.Organizations.Any(o => o.Id == OrgA)) return; // the factory (and its DB) is shared by the whole class
			var orgA = new Organization { Id = OrgA, Name = "Org A" };
			var orgB = new Organization { Id = OrgB, Name = "Org B" };
			db.Organizations.AddRange(orgA, orgB);
			db.OrganizationUsers.Add(new OrganizationUser { UserId = UserA, FirstName = "A", LastName = "A", Email = "a@example.com", Organizations = [orgA] });
			db.OrganizationUsers.Add(new OrganizationUser { UserId = UserB, FirstName = "B", LastName = "B", Email = "b@example.com", Organizations = [orgB] });
			foreach (var (id, org, key) in new[] { (ClientA, OrgA, KeyA), (ClientB, OrgB, KeyB) })
				db.Clients.Add(new Client
				{
					Id = id,
					Name = $"Client {id}",
					Type = ClientType.Api,
					Description = "d",
					OrganizationId = org,
					OAuth2Credentials = [new OAuth2ClientCredentials { Id = id, OAuth2ClientId = $"o{id}", OAuth2ClientSecret = "s", OAuth2GrantType = GrantType.ClientCredentials }],
					APIKeys = [new ClientAPIKey { Id = Guid.NewGuid(), ApiKey = key, ClientId = id }],
				});
			db.SaveChanges();
		}
	}

	private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string route, object? body = null)
	{
		using var request = new HttpRequestMessage(method, route);
		if (body is not null || method == HttpMethod.Post || method == HttpMethod.Put || method == HttpMethod.Delete)
			request.Content = JsonContent.Create(body ?? new { });
		return await client.SendAsync(request);
	}

	/// <summary>By-id routes: (name, method, route against org B's data, body). A-user must get 403.</summary>
	public static TheoryData<string, string, string, string?> CrossTenantRoutes() => new()
	{
		{ "GetClient", "GET", $"/api/v1/client/{ClientB}", null },
		{ "UpdateClient", "PUT", $"/api/v1/client/{ClientB}", """{"name":"x","description":"d"}""" },
		{ "DeleteClient", "DELETE", $"/api/v1/client/{ClientB}", null },
		{ "AuthorizeClients", "POST", $"/api/v1/client/{ClientB}/allow", """{"authorizedClients":[]}""" },
		{ "DisallowClients", "POST", $"/api/v1/client/{ClientB}/disallow", """{"disallowedClients":[]}""" },
		{ "GetOrganization", "GET", $"/api/v1/organization/{OrgB}", null },
		// the proto maps no body for this route, so the fields travel in the query string
		{ "UpsertOrganization", "PUT", $"/api/v1/organization?id={OrgB}&name=x", null },
		{ "DisableOrganization", "DELETE", $"/api/v1/organization/{OrgB}/disable", null },
		{ "EnableOrganization", "PUT", $"/api/v1/organization/{OrgB}/enable", null },
		{ "GetOrganizationUsers", "GET", $"/api/v1/users/organization/{OrgB}", null },
		{ "RequestClientApiKey", "POST", "/api/v1/client-api-key", $$"""{"clientId":{{ClientB}}}""" },
		{ "UpdateClientApiKey", "PUT", "/api/v1/client-api-key", $$"""{"apiKey":"{{KeyB}}"}""" },
		{ "DisableClientApiKey", "DELETE", "/api/v1/client-api-key", $$"""{"apiKey":"{{KeyB}}"}""" },
	};

	private static async Task<HttpResponseMessage> SendRaw(HttpClient client, string method, string route, string? json)
	{
		using var request = new HttpRequestMessage(new HttpMethod(method), route);
		if (json is not null) request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
		else if (method is "POST" or "PUT" or "DELETE") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
		return await client.SendAsync(request);
	}

	[Theory]
	[MemberData(nameof(CrossTenantRoutes))]
	public async Task CallerInOrgA_AgainstOrgBData_Gets403(string rpc, string method, string route, string? json)
	{
		var response = await SendRaw(As(UserA), method, route, json);

		Equal(HttpStatusCode.Forbidden, response.StatusCode);
		_ = rpc;
	}

	[Fact]
	public async Task CallerInOrgA_ReadsOwnData_Gets200()
	{
		var http = As(UserA);

		Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/v1/client/{ClientA}")).StatusCode);
		Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/v1/organization/{OrgA}")).StatusCode);
		Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/v1/users/organization/{OrgA}")).StatusCode);
	}

	[Fact]
	public async Task Lists_ContainOnlyOwnOrgsData()
	{
		var http = As(UserA);

		var clients = await http.GetStringAsync("/api/v1/clients?type=API");
		var orgs = await http.GetStringAsync("/api/v1/organizations");

		Contains($"Client {ClientA}", clients);
		DoesNotContain($"Client {ClientB}", clients);
		Contains("Org A", orgs);
		DoesNotContain("Org B", orgs);
	}

	[Fact]
	public async Task TokenWithoutGuidSubject_Gets403()
	{
		// no X-Test-Sub: the caller's subject is "test-user", which is not a Guid
		var response = await As(null).GetAsync($"/api/v1/client/{ClientA}");

		Equal(HttpStatusCode.Forbidden, response.StatusCode);
	}
}

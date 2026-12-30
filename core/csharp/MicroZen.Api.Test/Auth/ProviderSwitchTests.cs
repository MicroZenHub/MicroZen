using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Auth;

/// <summary>
/// #70: <c>MicroZen:Provider</c> picks the identity provider of the real <c>Program</c>. The factory replaces the
/// bearer scheme with a test scheme, so these tests prove registration and startup, not token validation.
/// </summary>
public class ProviderSwitchTests
{
	private static WebApplicationFactory<Program> With(params (string Key, string Value)[] settings) =>
		new MicroZenApiFactory().WithWebHostBuilder(b =>
		{
			foreach (var (key, value) in settings) b.UseSetting(key, value);
		});

	[Fact]
	public async Task Default_IsCognito_AndStarts()
	{
		var factory = With();
		using var client = factory.CreateClient();
		Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/client/1")).StatusCode);
	}

	[Theory]
	[InlineData("cognito")]
	[InlineData("COGNITO")]
	public void Cognito_Starts(string value)
	{
		var factory = With(("MicroZen:Provider", value));
		using var client = factory.CreateClient();
		NotNull(client);
	}

	[Fact]
	public async Task Supabase_StartsAndProtectsRoutes()
	{
		var factory = With(
			("MicroZen:Provider", "supabase"),
			("MicroZen:Supabase:Issuers:0", "https://abcdefghijklmnopqrst.supabase.co/auth/v1"));
		using var client = factory.CreateClient();
		Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/client/1")).StatusCode);
	}

	[Fact]
	public void Supabase_WithoutIssuers_FailsToStart()
	{
		var factory = With(("MicroZen:Provider", "supabase"));
		var ex = ThrowsAny<Exception>(() => factory.CreateClient());
		Contains("Supabase:Issuers", Unwrap(ex).Message);
	}

	[Theory]
	[InlineData("auth0")]
	[InlineData("AUTH0")]
	public async Task Auth0_StartsAndProtectsRoutes(string value)
	{
		var factory = With(
			("MicroZen:Provider", value),
			("Auth0:Domain", "acme.us.auth0.com"),
			("Auth0:Audience", "https://api.acme.example"));
		using var client = factory.CreateClient();
		Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/client/1")).StatusCode);
	}

	[Fact]
	public void Auth0_WithoutDomainAndAudience_FailsToStart()
	{
		var factory = With(("MicroZen:Provider", "auth0"));
		var ex = ThrowsAny<Exception>(() => factory.CreateClient());
		Contains("Auth0:Domain is required", Unwrap(ex).Message);
	}

	[Theory]
	[InlineData("google")]
	[InlineData("GOOGLE")]
	public async Task Google_StartsAndProtectsRoutes(string value)
	{
		var factory = With(("MicroZen:Provider", value));
		using var client = factory.CreateClient();
		Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/client/1")).StatusCode);
	}

	[Fact]
	public void UnknownProvider_FailsToStart()
	{
		var factory = With(("MicroZen:Provider", "okta"));
		var ex = ThrowsAny<Exception>(() => factory.CreateClient());
		Contains("MicroZen:Provider 'okta' is not supported", Unwrap(ex).Message);
		Contains("Use 'cognito', 'supabase', 'auth0' or 'google'.", Unwrap(ex).Message);
	}

	private static Exception Unwrap(Exception ex) => ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? Unwrap(inner) : ex;
}

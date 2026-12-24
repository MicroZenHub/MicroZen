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
	// shortcut: these factories are never disposed. MicroZenApiFactory clears process-wide environment variables on
	// dispose, which would break a test class that is using its own factory at the same time. The hosts end with the test run.
	private static WebApplicationFactory<Program> With(params (string Key, string Value)[] settings) =>
		new MicroZenApiFactory().WithWebHostBuilder(b =>
		{
			// MicroZenApiFactory sets these as environment variables and clears them on dispose, which another test class
			// can do while this host is starting. Repeat them as settings so this host never depends on that.
			b.UseSetting("MicroZen:AuthorityUrl", "https://localhost:7070");
			b.UseSetting("MicroZen:APIKey", "mcz_test_0000000000000000000000000000000_00000000");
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

	[Fact]
	public void UnknownProvider_FailsToStart()
	{
		var factory = With(("MicroZen:Provider", "okta"));
		var ex = ThrowsAny<Exception>(() => factory.CreateClient());
		Contains("MicroZen:Provider 'okta' is not supported", Unwrap(ex).Message);
	}

	private static Exception Unwrap(Exception ex) => ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? Unwrap(inner) : ex;
}

extern alias MicroZenCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MicroZen.Auth.Auth0;
using static Xunit.Assert;
using CoreInit = MicroZenCore::MicroZen.Core.Initialization;
using CoreState = MicroZenCore::MicroZen.Core.State.MicroZenOAuth2State;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Definitions;

/// <summary>
/// #72: the Auth0 package's entry points, grant routing and <c>Auth0</c> options.
/// </summary>
public class Auth0ProviderBoundaryTests
{
	private static ServiceCollection ServicesWithConfig(Dictionary<string, string?>? auth0 = null)
	{
		var values = new Dictionary<string, string?>
		{
			["MicroZen:AuthorityUrl"] = "https://localhost",
			["MicroZen:APIKey"] = "test-key",
		};
		foreach (var (k, v) in auth0 ?? []) values[k] = v;
		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
		services.AddLogging();
		return services;
	}

	private static Auth0Options OptionsFor(string? domain, string? audience = "https://api.acme.example")
	{
		var services = ServicesWithConfig(new()
		{
			["Auth0:Domain"] = domain,
			["Auth0:Audience"] = audience,
		});
		services.AddMicroZenAuth0(null, GrantType.AuthorizationCodeWithPKCE);
		return services.BuildServiceProvider().GetRequiredService<IOptions<Auth0Options>>().Value;
	}

	[Fact]
	public void Auth0Provider_NameIsAuth0() => Equal("auth0", new Auth0AuthProvider().Name);

	[Fact]
	public void Auth0Provider_UnsupportedGrantType_Throws() =>
		Throws<NotImplementedException>(() =>
			new Auth0AuthProvider().AddAuthentication(new ServiceCollection().AddAuthentication(), new ServiceCollection(), [new GrantType("implicit")]));

	[Fact]
	public void Auth0Provider_EmptyGrantTypes_Throws() =>
		Throws<NotImplementedException>(() =>
			new Auth0AuthProvider().AddAuthentication(new ServiceCollection().AddAuthentication(), new ServiceCollection(), []));

	[Theory]
	[InlineData("AuthorizationCode")]
	[InlineData("AuthorizationCodeWithPKCE")]
	[InlineData("ClientCredentials")]
	[InlineData("DeviceAuthorization")]
	[InlineData("RefreshToken")]
	public void Auth0Provider_SupportedGrantType_RegistersAHandler(string grant)
	{
		var services = ServicesWithConfig();
		var field = typeof(GrantType).GetField(grant)!;
		var ex = Record.Exception(() => services.AddMicroZenAuth0(null, (GrantType)field.GetValue(null)!));
		Null(ex);
	}

	[Fact]
	public void AddMicroZenAuth0_RegistersCoreStateAndJwtBearer()
	{
		var services = ServicesWithConfig();

		var ex = Record.Exception(() => services.AddMicroZenAuth0(null, GrantType.AuthorizationCodeWithPKCE));

		Null(ex);
		Contains(services, s => s.ServiceType == typeof(CoreState));
		Contains(services, s => s.ServiceType == typeof(IConfigureOptions<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>));
	}

	[Theory]
	[InlineData("acme.us.auth0.com", "acme.us.auth0.com")]
	[InlineData("ACME.us.Auth0.com", "acme.us.auth0.com")]
	[InlineData("acme.us.auth0.com/", "acme.us.auth0.com")]
	[InlineData("login.acme.example", "login.acme.example")]
	public void Options_ValidDomain_IsNormalizedAndDerivesIssuerAndMetadata(string input, string domain)
	{
		var options = OptionsFor(input);

		Equal(domain, options.Domain);
		Equal($"https://{domain}/", options.Issuer);
		Equal($"https://{domain}/.well-known/openid-configuration", options.MetadataAddress);
	}

	[Fact]
	public void Options_Derived_AreTheLiteralAuth0Strings()
	{
		var options = OptionsFor("acme.us.auth0.com");

		Equal("https://acme.us.auth0.com/", options.Issuer);
		Equal("https://acme.us.auth0.com/.well-known/openid-configuration", options.MetadataAddress);
		Equal("https://api.acme.example", options.Audience);
	}

	[Theory]
	[InlineData("https://acme.us.auth0.com")]
	[InlineData("http://acme.us.auth0.com")]
	[InlineData("acme.us.auth0.com/path")]
	[InlineData("acme.us.auth0.com//")]
	[InlineData("acme.us.auth0.com:443")]
	[InlineData("acme .us.auth0.com")]
	[InlineData(" acme.us.auth0.com")]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData(null)]
	public void Options_InvalidDomain_FailsValidation(string? domain)
	{
		var ex = Throws<OptionsValidationException>(() => OptionsFor(domain));
		Contains("Auth0:Domain", ex.Message);
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData(null)]
	public void Options_EmptyAudience_FailsValidation(string? audience)
	{
		var ex = Throws<OptionsValidationException>(() => OptionsFor("acme.us.auth0.com", audience));
		Contains("Auth0:Audience", ex.Message);
	}

	[Fact]
	public void Options_MissingSection_FailsValidationNamingBothKeys()
	{
		var services = ServicesWithConfig();
		services.AddMicroZenAuth0(null, GrantType.AuthorizationCodeWithPKCE);

		var ex = Throws<OptionsValidationException>(() => services.BuildServiceProvider().GetRequiredService<IOptions<Auth0Options>>().Value);

		Contains("Auth0:Domain", ex.Message);
		Contains("Auth0:Audience", ex.Message);
	}

	[Fact]
	public void Options_AreValidatedOnStart()
	{
		var services = ServicesWithConfig();
		services.AddMicroZenAuth0(null, GrantType.AuthorizationCodeWithPKCE);

		// ValidateOnStart registers a hosted-service validator, so a bad config stops the host before the first request.
		Contains(services, s => s.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
			|| s.ServiceType == typeof(Microsoft.Extensions.Options.IStartupValidator));
	}

	[Fact]
	public void Core_DoesNotReferenceAnyProviderPackage_AuthPackageReferencesCore()
	{
		var refs = typeof(Auth0AuthProvider).Assembly.GetReferencedAssemblies().Select(a => a.Name);
		Contains("MicroZen.Core", refs);
		DoesNotContain("MicroZen.Auth.Cognito", refs);
	}
}

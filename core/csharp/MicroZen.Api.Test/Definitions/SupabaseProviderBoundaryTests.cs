extern alias MicroZenCore;
using System.Reflection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MicroZen.Auth.Supabase;
using static Xunit.Assert;
using CoreInit = MicroZenCore::MicroZen.Core.Initialization;
using CoreState = MicroZenCore::MicroZen.Core.State.MicroZenOAuth2State;
using GrantType = MicroZenCore::MicroZen.Core.Definitions.OAuth2GrantType;

namespace MicroZen.Core.Api.Test.Definitions;

/// <summary>
/// #70: the MicroZen.Auth.Supabase package boundary: its name, which grants it takes, its option checks,
/// and that it stays independent of every other provider package.
/// </summary>
public class SupabaseProviderBoundaryTests
{
	private const string Issuer = "https://abcdefghijklmnopqrst.supabase.co/auth/v1";

	private static ServiceCollection ServicesWithConfig(Dictionary<string, string?>? extra = null)
	{
		var values = new Dictionary<string, string?>
		{
			["MicroZen:AuthorityUrl"] = "https://localhost",
			["MicroZen:APIKey"] = "test-key",
			["MicroZen:Supabase:Issuers:0"] = Issuer,
		};
		foreach (var (key, value) in extra ?? []) values[key] = value;
		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
		services.AddLogging();
		return services;
	}

	private static void Register(ServiceCollection services, params GrantType[] grants) =>
		new SupabaseAuthProvider().AddAuthentication(
			services.AddAuthentication("Bearer"), services, grants);

	[Fact]
	public void Name_IsSupabase() => Equal("supabase", new SupabaseAuthProvider().Name);

	public static TheoryData<GrantType> Supported() => new() { GrantType.AuthorizationCodeWithPKCE, GrantType.RefreshToken };

	[Theory, MemberData(nameof(Supported))]
	public void SupportedGrants_Register(GrantType grant)
	{
		var services = ServicesWithConfig();
		CoreInit.AddMicroZenCore(services);
		Null(Record.Exception(() => Register(services, grant)));
	}

	[Fact]
	public void PlainAuthorizationCode_IsIgnoredWhenPkceIsAlsoRequested()
	{
		var services = ServicesWithConfig();
		CoreInit.AddMicroZenCore(services);
		Null(Record.Exception(() => Register(services, GrantType.AuthorizationCode, GrantType.AuthorizationCodeWithPKCE)));
	}

	[Fact]
	public void UnsupportedGrants_Throw()
	{
		foreach (var grants in new GrantType[][]
		{
			[GrantType.AuthorizationCode],
			[GrantType.ClientCredentials],
			[GrantType.DeviceAuthorization],
			[new GrantType("implicit")],
			[],
		})
		{
			var ex = Throws<NotImplementedException>(() => Register(ServicesWithConfig(), grants));
			Contains("Supabase", ex.Message);
		}
	}

	[Fact]
	public void AddMicroZenSupabase_RegistersCoreState()
	{
		var services = ServicesWithConfig();
		Null(Record.Exception(() => services.AddMicroZenSupabase(null, GrantType.AuthorizationCodeWithPKCE)));
		Contains(services, s => s.ServiceType == typeof(CoreState));
	}

	[Fact]
	public void AddMicroZenSupabase_WithNoGrantTypes_Throws() =>
		Throws<NotImplementedException>(() => ServicesWithConfig().AddMicroZenSupabase(null));

	public static TheoryData<string, string?, string?> InvalidOptions() => new()
	{
		{ "no issuers", null, null },
		{ "blank audience", Issuer, " " },
		{ "double trailing slash", Issuer + "//", null },
		{ "not a url", "abcdefghijklmnopqrst", null },
		{ "relative url", "/auth/v1", null },
		{ "query string", Issuer + "?x=1", null },
		{ "ftp scheme", "ftp://abcdefghijklmnopqrst.supabase.co/auth/v1", null },
	};

	[Theory, MemberData(nameof(InvalidOptions))]
	public void InvalidOptions_FailAtStartup(string _, string? issuer, string? audience)
	{
		var extra = new Dictionary<string, string?> { ["MicroZen:Supabase:Issuers:0"] = issuer };
		if (audience is not null) extra["MicroZen:Supabase:Audience"] = audience;
		var services = ServicesWithConfig(extra);
		CoreInit.AddMicroZenCore(services);
		Throws<InvalidOperationException>(() => Register(services, GrantType.AuthorizationCodeWithPKCE));
	}

	[Fact]
	public void OneTrailingSlash_IsTrimmed()
	{
		var services = ServicesWithConfig(new() { ["MicroZen:Supabase:Issuers:0"] = Issuer + "/" });
		CoreInit.AddMicroZenCore(services);
		Null(Record.Exception(() => Register(services, GrantType.AuthorizationCodeWithPKCE)));
	}

	[Fact]
	public void SupabaseAssembly_ReferencesNoOtherProviderPackage()
	{
		var references = typeof(SupabaseAuthProvider).Assembly.GetReferencedAssemblies()
			.Select(a => a.Name!).Where(n => n.StartsWith("MicroZen.Auth.", StringComparison.Ordinal));
		Empty(references);
	}

	[Fact]
	public void Core_DoesNotReferenceTheSupabasePackage()
	{
		var coreAssembly = typeof(MicroZenCore::MicroZen.Core.IMicroZenAuthProvider).Assembly;
		DoesNotContain(coreAssembly.GetReferencedAssemblies(), a => a.Name == "MicroZen.Auth.Supabase");
	}

	[Fact]
	public void SupabaseAssembly_ReadsNoSecretSettings()
	{
		// The package has no setting for the legacy JWT secret, the anon key or the secret key.
		var names = typeof(SupabaseOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name);
		DoesNotContain(names, n => n.Contains("Secret", StringComparison.OrdinalIgnoreCase) || n.Contains("Key", StringComparison.OrdinalIgnoreCase));
	}
}

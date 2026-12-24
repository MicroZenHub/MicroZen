using Microsoft.Extensions.Configuration;

namespace MicroZen.Auth.Entra;

/// <summary>
/// The Entra settings a service supplies in configuration under <c>MicroZen:Entra</c>. Nothing here is secret.
/// </summary>
/// <remarks>
/// Tenants, audiences and the authority host are package configuration, not MicroZen registry data.
/// The registry only says which calling applications are allowed.
/// </remarks>
public sealed class EntraOptions
{
	/// <summary>Configuration section that holds the Entra settings.</summary>
	public const string SectionName = "MicroZen:Entra";

	/// <summary>Default authority host.</summary>
	public const string DefaultInstance = "https://login.microsoftonline.com";

	/// <summary>The only host that issues v1.0 access tokens (their <c>iss</c> is <c>https://sts.windows.net/{tenant}/</c>).</summary>
	public const string V1IssuerHost = "https://sts.windows.net";

	/// <summary>Token version of access tokens that use the v1.0 issuer.</summary>
	public const string V1 = "1.0";

	/// <summary>Token version of access tokens that use the v2.0 issuer.</summary>
	public const string V2 = "2.0";

	/// <summary>Exact tenant ids (lower-case GUIDs) whose tokens are accepted.</summary>
	public IReadOnlyList<string> Tenants { get; }

	/// <summary>Values <c>aud</c> may have: this API's application (client) id and/or its Application ID URI.</summary>
	public IReadOnlyList<string> Audiences { get; }

	/// <summary>Authority host, without a trailing slash.</summary>
	public string Instance { get; }

	/// <summary>The <c>ver</c> values that are accepted.</summary>
	public IReadOnlySet<string> AcceptedTokenVersions { get; }

	private EntraOptions(IReadOnlyList<string> tenants, IReadOnlyList<string> audiences, string instance, IReadOnlySet<string> versions)
	{
		Tenants = tenants;
		Audiences = audiences;
		Instance = instance;
		AcceptedTokenVersions = versions;
	}

	/// <summary>Reads and validates <c>MicroZen:Entra</c>. Every problem is a startup error.</summary>
	/// <param name="configuration">The application configuration</param>
	/// <exception cref="ArgumentException">Tenants or audiences are missing, a tenant is not a GUID, or the instance or versions are invalid</exception>
	public static EntraOptions From(IConfiguration configuration)
	{
		var section = configuration.GetSection(SectionName);

		var normalized = EntraTenants.Parse(Values(section.GetSection("Tenants")));

		var audiences = Values(section.GetSection("Audiences"));
		if (audiences.Count == 0)
			throw new ArgumentException($"'{SectionName}:Audiences' is required: set it to this API's application (client) id and/or its Application ID URI.");

		var instance = (section["Instance"] ?? "").Trim();
		if (instance.Length == 0) instance = DefaultInstance;
		instance = instance.TrimEnd('/');
		if (!Uri.TryCreate(instance, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.PathAndQuery != "/")
			throw new ArgumentException($"'{SectionName}:Instance' must be an https host such as '{DefaultInstance}'.");

		var versions = Values(section.GetSection("AcceptedTokenVersions"));
		if (versions.Count == 0) versions = [V1, V2];
		var unknown = versions.FirstOrDefault(v => v != V1 && v != V2);
		if (unknown is not null)
			throw new ArgumentException($"'{SectionName}:AcceptedTokenVersions' entry '{unknown}' is not '{V1}' or '{V2}'.");

		return new EntraOptions(normalized, audiences, instance, versions.ToHashSet(StringComparer.Ordinal));
	}

	private static List<string> Values(IConfigurationSection section) =>
		section.GetChildren().Select(c => c.Value?.Trim()).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToList();

	internal string V2Issuer(string tenant) => $"{Instance}/{tenant}/v2.0";

	internal string V1Issuer(string tenant) => $"{V1IssuerHost}/{tenant}/";

	/// <summary>Where the signing keys for a tenant and token version are published.</summary>
	internal string MetadataAddress(string tenant, string version) => version == V2
		? $"{Instance}/{tenant}/v2.0/.well-known/openid-configuration"
		: $"{Instance}/{tenant}/.well-known/openid-configuration";

	/// <summary>
	/// The configured tenant and token version an issuer string belongs to, or null. The match is exact (ordinal),
	/// and a version that is not accepted never matches.
	/// </summary>
	internal (string Tenant, string Version)? Match(string? issuer)
	{
		if (issuer is null) return null;
		foreach (var tenant in Tenants)
		{
			if (AcceptedTokenVersions.Contains(V2) && string.Equals(issuer, V2Issuer(tenant), StringComparison.Ordinal))
				return (tenant, V2);
			if (AcceptedTokenVersions.Contains(V1) && string.Equals(issuer, V1Issuer(tenant), StringComparison.Ordinal))
				return (tenant, V1);
		}
		return null;
	}
}

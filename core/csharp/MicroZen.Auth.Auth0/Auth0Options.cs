using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace MicroZen.Auth.Auth0;

/// <summary>
/// Settings for the Auth0 provider, bound from the <c>Auth0</c> configuration section
/// (environment: <c>Auth0__Domain</c>, <c>Auth0__Audience</c>).
/// </summary>
public sealed class Auth0Options
{
	/// <summary>The configuration section the options are bound from.</summary>
	public const string SectionName = "Auth0";

	/// <summary>Tenant or custom domain, for example <c>acme.us.auth0.com</c>. No scheme, no path.</summary>
	public string Domain { get; set; } = string.Empty;

	/// <summary>The API Identifier of the Auth0 API this service represents. The accepted value of the token <c>aud</c>.</summary>
	public string Audience { get; set; } = string.Empty;

	/// <summary>The issuer Auth0 puts in <c>iss</c>. The trailing slash is part of the value.</summary>
	public string Issuer => $"https://{Domain}/";

	/// <summary>The OpenID Connect discovery document of the tenant.</summary>
	public string MetadataAddress => $"https://{Domain}/.well-known/openid-configuration";
}

/// <summary>Normalizes the domain, so the validator and the derived values see one form.</summary>
internal sealed class Auth0OptionsNormalizer : IPostConfigureOptions<Auth0Options>
{
	public void PostConfigure(string? name, Auth0Options options)
	{
		if (options.Domain is null) return;
		// A bare host name is case-insensitive, and one trailing slash is tolerated.
		var domain = options.Domain.ToLowerInvariant();
		options.Domain = domain.EndsWith('/') ? domain[..^1] : domain;
	}
}

/// <summary>Fails startup when the domain or audience is missing or malformed.</summary>
internal sealed class Auth0OptionsValidator : IValidateOptions<Auth0Options>
{
	public ValidateOptionsResult Validate(string? name, Auth0Options options)
	{
		var failures = new List<string>();
		if (string.IsNullOrWhiteSpace(options.Domain))
			failures.Add("Auth0:Domain is required, for example 'acme.us.auth0.com'.");
		else if (!IsBareHostName(options.Domain))
			failures.Add("Auth0:Domain must be a bare host name such as 'acme.us.auth0.com': no scheme, path, port or whitespace.");
		if (string.IsNullOrWhiteSpace(options.Audience))
			failures.Add("Auth0:Audience is required: the API Identifier of the Auth0 API.");
		return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
	}

	private static bool IsBareHostName(string domain) =>
		domain.All(c => (c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c is '-' or '.')
		&& Uri.CheckHostName(domain) == UriHostNameType.Dns;
}

internal static class Auth0OptionsRegistration
{
	/// <summary>Binds <c>Auth0</c> and checks it when the host starts.</summary>
	public static void AddAuth0Options(this IServiceCollection services)
	{
		services.AddOptions<Auth0Options>().BindConfiguration(Auth0Options.SectionName).ValidateOnStart();
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<Auth0Options>, Auth0OptionsNormalizer>());
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<Auth0Options>, Auth0OptionsValidator>());
	}
}

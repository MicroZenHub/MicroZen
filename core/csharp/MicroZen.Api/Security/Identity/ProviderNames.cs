using MicroZen.Grpc.V1;

namespace MicroZen.Api.Security.Identity;

/// <summary>Maps the host's provider names (<c>MicroZen:Provider</c>) to the <see cref="Provider"/> enum stored on identity links.</summary>
internal static class ProviderNames
{
	/// <summary>The provider for a host name, case-insensitive, or null when the name is null, blank or unknown.</summary>
	/// <param name="name">One of cognito, entra, supabase, auth0, google.</param>
	public static Provider? ToProvider(string? name) => name?.ToLowerInvariant() switch
	{
		"cognito" => Provider.Aws,
		"entra" => Provider.Azure,
		"supabase" => Provider.Supabase,
		"auth0" => Provider.Auth0,
		"google" => Provider.Google,
		_ => null
	};
}

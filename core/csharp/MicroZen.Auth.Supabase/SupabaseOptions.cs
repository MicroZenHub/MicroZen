namespace MicroZen.Auth.Supabase;

/// <summary>
/// Supabase settings, bound from the <c>MicroZen:Supabase</c> configuration section.
/// None of them is a secret: the package only validates signed JWTs against the public JWKS.
/// </summary>
public sealed class SupabaseOptions
{
	/// <summary>Configuration section these options bind from.</summary>
	public const string SectionName = "MicroZen:Supabase";

	/// <summary>Trusted issuers: <c>https://&lt;ref&gt;.supabase.co/auth/v1</c>, a custom domain, or a self-hosted <c>https://host/auth/v1</c>. Required, at least one.</summary>
	public string[] Issuers { get; set; } = [];

	/// <summary>Required <c>aud</c>. Supabase user access tokens use <c>authenticated</c>.</summary>
	public string Audience { get; set; } = "authenticated";

	/// <summary>Accept user sessions that have no <c>client_id</c> (the dashboard's own sign-in). Default true.</summary>
	public bool AllowDirectSessions { get; set; } = true;

	/// <summary>Accept Supabase anonymous users (<c>is_anonymous: true</c>). Default false.</summary>
	public bool AllowAnonymousUsers { get; set; }

	/// <summary>
	/// Scopes added to a token that carries no <c>scope</c> claim. Not set means <c>api/read</c>.
	/// An empty list, or in configuration a single blank entry (<c>MicroZen__Supabase__ImpliedScopes__0=</c>), turns the feature off.
	/// </summary>
	/// <remarks>Null by default because the configuration binder appends to a default array instead of replacing it.</remarks>
	public string[]? ImpliedScopes { get; set; }

	/// <summary>How long a fetched JWKS is reused. Supabase caches JWKS at its edge for 10 minutes and says not to cache longer in the app.</summary>
	public TimeSpan JwksCacheDuration { get; set; } = TimeSpan.FromMinutes(10);

	/// <summary>
	/// Checks the options and returns them with each issuer normalized (one trailing slash trimmed).
	/// Fails at startup so a bad configuration never fails open.
	/// </summary>
	/// <exception cref="InvalidOperationException">Thrown when an option is invalid</exception>
	internal SupabaseOptions Validated()
	{
		if (Issuers is not { Length: > 0 })
			throw new InvalidOperationException($"{SectionName}:Issuers must list at least one Supabase issuer, for example https://<project-ref>.supabase.co/auth/v1.");
		if (string.IsNullOrWhiteSpace(Audience))
			throw new InvalidOperationException($"{SectionName}:Audience must not be blank.");

		var normalized = new List<string>();
		foreach (var raw in Issuers)
		{
			var issuer = raw?.Trim() ?? "";
			if (issuer.EndsWith('/')) issuer = issuer[..^1];
			if (!Uri.TryCreate(issuer, UriKind.Absolute, out var uri)
				|| (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
				|| issuer.EndsWith('/') || uri.Query.Length > 0 || uri.Fragment.Length > 0)
				throw new InvalidOperationException($"{SectionName}:Issuers entry '{raw}' is not valid. Use an absolute http(s) URL with no query, fragment or trailing slash.");
			normalized.Add(issuer);
		}

		if (JwksCacheDuration <= TimeSpan.Zero)
			throw new InvalidOperationException($"{SectionName}:JwksCacheDuration must be greater than zero.");

		return new SupabaseOptions
		{
			Issuers = [.. normalized.Distinct(StringComparer.Ordinal)],
			Audience = Audience,
			AllowDirectSessions = AllowDirectSessions,
			AllowAnonymousUsers = AllowAnonymousUsers,
			ImpliedScopes = [.. (ImpliedScopes ?? ["api/read"]).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0)],
			JwksCacheDuration = JwksCacheDuration,
		};
	}
}

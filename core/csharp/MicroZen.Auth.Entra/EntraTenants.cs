namespace MicroZen.Auth.Entra;

/// <summary>
/// Validates the tenant list from <c>MicroZen:Entra:Tenants</c>.
/// </summary>
internal static class EntraTenants
{
	/// <summary>Returns the distinct tenant ids as lower-case GUIDs. Throws when the list is empty or an entry is not a GUID.</summary>
	/// <param name="values">The configured entries</param>
	/// <exception cref="ArgumentException">The list is empty or an entry is not a tenant id</exception>
	public static List<string> Parse(IReadOnlyCollection<string> values)
	{
		if (values.Count == 0)
			throw new ArgumentException($"'{EntraOptions.SectionName}:Tenants' is required: list every Entra tenant id whose tokens this service accepts.");

		var tenants = new List<string>();
		foreach (var value in values)
		{
			// A name such as 'common', 'organizations', 'consumers' or a domain would turn the issuer into a template
			// that accepts tokens from any tenant, so only exact GUIDs are allowed.
			if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
				throw new ArgumentException($"'{EntraOptions.SectionName}:Tenants' entry '{value}' is not a tenant id (GUID). Wildcards such as 'common' or 'organizations' are not supported.");
			var text = id.ToString("D");
			if (!tenants.Contains(text)) tenants.Add(text);
		}
		return tenants;
	}
}

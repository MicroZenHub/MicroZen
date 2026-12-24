using System.Text.RegularExpressions;
using static Xunit.Assert;

namespace MicroZen.Core.Api.Test.Services.Tenancy;

/// <summary>
/// #79 review guard (shortcut; replaceable by an analyzer): services must read tenant-owned tables
/// through <c>ITenantAccessService</c>, never via <c>db.Clients</c> and friends, and must not use
/// <c>FindAsync</c> (it bypasses query filters and the tenant predicate).
/// </summary>
public class TenantBoundaryGuardTests
{
	private static string ServicesDirectory()
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir is not null)
		{
			var candidate = Path.Combine(dir.FullName, "MicroZen.Api", "Services");
			if (Directory.Exists(candidate)) return candidate;
			dir = dir.Parent;
		}
		throw new DirectoryNotFoundException("MicroZen.Api/Services not found above the test output directory.");
	}

	[Fact]
	public void Services_DoNotReadTenantOwnedTablesDirectly()
	{
		// Writes (Add/AddAsync/Update/Remove) of an already-scoped entity are fine; reads are not.
		var forbidden = new Regex(@"\bdb\.(Clients|Organizations|ClientAPIKeys|OAuth2ClientCredentials)\b(?!\.(Add|AddAsync|Update|Remove)\()");
		// The two RPCs MicroZen.Core calls with only an X-API-Key (#146) are scoped to the key's own client,
		// not to organization membership, so they read db.Clients on purpose.
		string[] apiKeyRpcs = ["GetAllowedOAuthClientCredentials", "GetClientIdFromApiKey"];
		var method = new Regex(@"public override .*?\b(\w+)\(");
		var offenders = new List<string>();
		foreach (var file in Directory.GetFiles(ServicesDirectory(), "*.cs"))
		{
			var current = "";
			var lines = File.ReadAllLines(file);
			for (var i = 0; i < lines.Length; i++)
			{
				if (method.Match(lines[i]) is { Success: true } m) current = m.Groups[1].Value;
				if (forbidden.IsMatch(lines[i]) && !apiKeyRpcs.Contains(current))
					offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
			}
		}

		Empty(offenders);
	}

	[Fact]
	public void Services_DoNotUseFindAsync()
	{
		var offenders = Directory.GetFiles(ServicesDirectory(), "*.cs")
			.Where(f => File.ReadAllText(f).Contains("FindAsync("))
			.Select(Path.GetFileName)
			.ToList();

		Empty(offenders);
	}
}

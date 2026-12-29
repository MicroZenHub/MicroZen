using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MicroZen.Api.Context;

namespace MicroZen.Core.Api.Test.Auth;

/// <summary>
/// Hosts the real <c>Program</c> pipeline (including the <c>UseMicroZenCognito</c>
/// middleware wired for #47) so the auth tests exercise authentication/authorization
/// end to end. Postgres is swapped for the EF Core InMemory provider and the Cognito
/// JWT scheme is replaced by a deterministic <see cref="TestAuthHandler"/> that lets a
/// test decide, per request, whether a principal is present.
/// </summary>
public class MicroZenApiFactory : WebApplicationFactory<Program>
{
	/// <summary>
	/// A request carrying this header is treated as authenticated; its absence means
	/// anonymous, so the <c>[Authorize]</c> default policy rejects the call with 401.
	/// </summary>
	public const string AuthenticateHeader = "X-Test-Authenticated";

	/// <summary>
	/// When present on an authenticated request, its value becomes the <c>sub</c> / NameIdentifier
	/// claim (#79 tenancy tests). Absent, the caller is the non-Guid "test-user".
	/// </summary>
	public const string SubjectHeader = "X-Test-Sub";

	/// <summary>When present, its value becomes the <c>iss</c> claim of the authenticated principal (#154).</summary>
	public const string IssuerHeader = "X-Test-Iss";

	/// <summary>When present, its value becomes the <c>email</c> claim of the authenticated principal (#154).</summary>
	public const string EmailHeader = "X-Test-Email";

	private readonly string _databaseName = $"MicroZenApiFactory_{Guid.NewGuid():N}";

	protected override void ConfigureWebHost(IWebHostBuilder builder)
	{
		// A non-Development environment skips MigrateAndSeedDevDataOnStart's seeding path.
		builder.UseEnvironment("Testing");

		// AddMicroZenCore reads IConfiguration while the host is being built, before ConfigureTestServices runs.
		// Passing the settings to this host keeps them out of the process environment, which other test classes
		// and factories share and run against in parallel (#164). A syntactically valid URL is enough; no network
		// call is made during these tests.
		builder.UseSetting("MicroZen:AuthorityUrl", "https://localhost:7070");
		builder.UseSetting("MicroZen:APIKey", "mcz_test_0000000000000000000000000000000_00000000");

		builder.ConfigureTestServices(services =>
		{
			// Replace the Npgsql-backed DbContext registrations with the InMemory provider so
			// the tests are self-contained (no Postgres), matching the existing test pattern.
			RemoveDbContextRegistrations(services);

			services.AddDbContext<DbContext, MicroZenContext>(options =>
				options.UseInMemoryDatabase(_databaseName));
			services.AddScoped(sp => (MicroZenContext)sp.GetRequiredService<DbContext>());

			// Swap the Cognito JWT scheme for a deterministic test scheme and make it the
			// default, so the [Authorize] default policy (RequireAuthenticatedUser) resolves
			// against TestAuthHandler.
			services.AddAuthentication(TestAuthHandler.SchemeName)
				.AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
			services.PostConfigure<AuthenticationOptions>(options =>
			{
				options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
				options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
				options.DefaultScheme = TestAuthHandler.SchemeName;
			});
		});
	}

	private static void RemoveDbContextRegistrations(IServiceCollection services)
	{
		foreach (var descriptor in services
			.Where(d =>
				d.ServiceType == typeof(DbContextOptions)
				|| d.ServiceType == typeof(DbContextOptions<MicroZenContext>)
				|| d.ServiceType == typeof(MicroZenContext)
				|| d.ServiceType == typeof(DbContext)
				// The provider-specific options configuration (Npgsql) is keyed by an
				// internal type; match the whole DbContextOptions configuration surface.
				|| (d.ServiceType.IsGenericType
					&& d.ServiceType.GetGenericTypeDefinition().Name.StartsWith("IDbContextOptionsConfiguration")))
			.ToList())
		{
			services.Remove(descriptor);
		}
	}
}

/// <summary>
/// Authentication handler used only by the test host. It authenticates a request when the
/// <see cref="MicroZenApiFactory.AuthenticateHeader"/> header is present and otherwise reports
/// no result, which drives the <c>[Authorize]</c> default policy to challenge with 401.
/// </summary>
public class TestAuthHandler(
	IOptionsMonitor<AuthenticationSchemeOptions> options,
	ILoggerFactory logger,
	UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
	public const string SchemeName = "Test";

	protected override Task<AuthenticateResult> HandleAuthenticateAsync()
	{
		if (!Request.Headers.ContainsKey(MicroZenApiFactory.AuthenticateHeader))
			return Task.FromResult(AuthenticateResult.NoResult());

		// Carries the default required scope (#109) so these tests keep exercising the services, not the scope policy.
		var subject = Request.Headers.TryGetValue(MicroZenApiFactory.SubjectHeader, out var sub) ? sub.ToString() : "test-user";
		var claims = new[]
		{
			new Claim(ClaimTypes.NameIdentifier, subject), new Claim("sub", subject), new Claim("scope", "api/read")
		};
		if (Request.Headers.TryGetValue(MicroZenApiFactory.IssuerHeader, out var iss)) claims = [.. claims, new Claim("iss", iss.ToString())];
		if (Request.Headers.TryGetValue(MicroZenApiFactory.EmailHeader, out var email)) claims = [.. claims, new Claim("email", email.ToString())];
		var identity = new ClaimsIdentity(claims, SchemeName);
		var principal = new ClaimsPrincipal(identity);
		var ticket = new AuthenticationTicket(principal, SchemeName);
		return Task.FromResult(AuthenticateResult.Success(ticket));
	}
}

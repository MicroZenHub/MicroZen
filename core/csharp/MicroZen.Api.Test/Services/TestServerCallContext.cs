using System.Threading;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using MicroZen.Api.Security.APIKeys;

namespace MicroZen.Core.Api.Test.Services;

/// <summary>
/// Minimal <see cref="ServerCallContext"/> for exercising gRPC service methods
/// directly in unit tests. Members are no-ops / defaults, except <see cref="UserState"/>:
/// like a real gRPC-on-ASP.NET call it carries the <see cref="HttpContext"/>, whose user is
/// the API-key principal when a client id is given to <see cref="Create"/>.
/// </summary>
internal sealed class TestServerCallContext : ServerCallContext
{
	private readonly Dictionary<object, object> _userState = [];

	private TestServerCallContext(int? apiKeyClientId, System.Security.Claims.ClaimsPrincipal? user = null)
	{
		var http = new DefaultHttpContext();
		if (apiKeyClientId is { } clientId)
			http.User = APIKeyIdentity.CreatePrincipal(clientId);
		if (user is not null)
			http.User = user;
		_userState["__HttpContext"] = http;
	}

	/// <param name="apiKeyClientId">When set, the caller is authenticated by an API key of this client.</param>
	public static TestServerCallContext Create(int? apiKeyClientId = null) => new(apiKeyClientId);

	/// <summary>A call whose HttpContext carries <paramref name="user"/>, as a validated bearer token would.</summary>
	public static TestServerCallContext CreateFor(System.Security.Claims.ClaimsPrincipal user) => new(null, user);

	protected override IDictionary<object, object> UserStateCore => _userState;

	protected override string MethodCore => string.Empty;
	protected override string HostCore => string.Empty;
	protected override string PeerCore => string.Empty;
	protected override DateTime DeadlineCore => DateTime.MaxValue;
	protected override Metadata RequestHeadersCore => new();
	protected override CancellationToken CancellationTokenCore => CancellationToken.None;
	protected override Metadata ResponseTrailersCore => new();
	protected override Status StatusCore { get; set; }
	protected override WriteOptions? WriteOptionsCore { get; set; }
	protected override AuthContext AuthContextCore => new(string.Empty, new Dictionary<string, List<AuthProperty>>());

	protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
		throw new NotSupportedException();

	protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
}

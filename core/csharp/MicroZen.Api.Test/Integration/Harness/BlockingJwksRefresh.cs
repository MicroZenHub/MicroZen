using System.Runtime.CompilerServices;

namespace MicroZen.Core.Api.Test.Integration.Harness;

/// <summary>
/// Makes IdentityModel's <c>ConfigurationManager</c> refresh synchronously in this test assembly.
/// By default, a refresh asked for by an unknown <c>kid</c> runs on a background thread while the
/// current request still sees the old keys, so a test cannot know when the new key is usable.
/// The documented <c>UpdateConfigAsBlocking</c> switch makes <c>GetConfigurationAsync</c> wait for the
/// refresh, so one request after a rotation is enough. Tests only; production behavior is unchanged.
/// The library reads the switch once, so it must be set before the first token is validated.
/// </summary>
internal static class BlockingJwksRefresh
{
	[ModuleInitializer]
	internal static void Enable() => AppContext.SetSwitch("Switch.Microsoft.IdentityModel.UpdateConfigAsBlocking", true);
}

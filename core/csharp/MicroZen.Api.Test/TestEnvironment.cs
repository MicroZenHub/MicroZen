using System.Runtime.CompilerServices;

namespace MicroZen.Core.Api.Test;

/// <summary>
/// The one process-wide setting the tests need. <c>MicroZenContext</c> reads <c>EncryptionKey</c> straight from the
/// process environment, so it cannot be passed per host. It is set once when the test assembly loads and never
/// changed or cleared, so parallel test classes cannot race on it (#164). Every other setting is passed to its own
/// host (see <c>MicroZenApiFactory</c>).
/// </summary>
internal static class TestEnvironment
{
	[ModuleInitializer]
	internal static void SetEncryptionKey() =>
		Environment.SetEnvironmentVariable("EncryptionKey", "1234567890");
}

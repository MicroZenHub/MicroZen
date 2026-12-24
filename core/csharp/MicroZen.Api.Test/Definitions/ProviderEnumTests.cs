extern alias MicroZenCore;
using static Xunit.Assert;
using CoreProvider = MicroZenCore::MicroZen.Grpc.V1.Provider;

namespace MicroZen.Core.Api.Test.Definitions;

/// <summary>
/// The <c>Provider</c> numbers are stored in the database and mirrored by the dashboard, so they never move.
/// Written as literal ints on purpose: renumbering a member must fail here.
/// </summary>
public class ProviderEnumTests
{
	[Theory]
	[InlineData(CoreProvider.Aws, 0)]
	[InlineData(CoreProvider.Azure, 1)]
	[InlineData(CoreProvider.Google, 2)]
	[InlineData(CoreProvider.Supabase, 3)]
	public void ProviderNumbers_AreStable(CoreProvider provider, int number) => Equal(number, (int)provider);

	[Fact]
	public void Supabase_IsNumberThree() => Equal(3, (int)CoreProvider.Supabase);
}

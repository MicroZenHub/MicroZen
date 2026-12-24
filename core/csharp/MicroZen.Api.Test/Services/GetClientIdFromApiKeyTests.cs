using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using MicroZen.Api.Context;
using MicroZen.Api.Entities;
using MicroZen.Api.Services;
using static Xunit.Assert;
using static MicroZen.Api.Security.APIKeys.APIKeyGenerator;

namespace MicroZen.Core.Api.Test.Services;

public class GetClientIdFromApiKeyTests : IDisposable
{
	private readonly DbContextOptions<MicroZenContext> _options;

	public GetClientIdFromApiKeyTests()
	{
		Environment.SetEnvironmentVariable("EncryptionKey", "1234567890");
		_options = new DbContextOptionsBuilder<MicroZenContext>()
			.UseInMemoryDatabase(databaseName: $"GetClientIdFromApiKeyTests_{Guid.NewGuid():N}")
			.Options;

		// #79: the default caller is a member of organization 1, which owns the clients these tests seed.
		TenantTestKit.SeedMemberAsync(_options, TenantTestKit.DefaultUser, 1).GetAwaiter().GetResult();
		TenantTestKit.SeedClientsAsync(_options, 1, 42).GetAwaiter().GetResult();
	}

	[Fact]
	public async Task GetClientIdFromApiKey_ExpiredKey_IsDenied()
	{
		// GIVEN an expired API key
		var apiKey = GenerateAPIKey();
		await using var context = new MicroZenContext(_options);
		context.ClientAPIKeys.Add(new ClientAPIKey() { ClientId = 42, ApiKey = apiKey, ExpiresOn = new DateTime(1979, 1, 1) });
		await context.SaveChangesAsync();
		var service = TenantTestKit.ClientsService(context);

		// WHEN the client id is resolved from the key
		var exception = await ThrowsAsync<RpcException>(() =>
			service.GetClientIdFromApiKey(new StringValue() { Value = apiKey }, TestServerCallContext.Create(42)));

		// THEN no client is resolved
		Equal(StatusCode.PermissionDenied, exception.StatusCode);
	}

	[Fact]
	public async Task GetClientIdFromApiKey_DeletedKey_IsDenied()
	{
		// GIVEN a deleted API key
		var apiKey = GenerateAPIKey();
		await using var context = new MicroZenContext(_options);
		context.ClientAPIKeys.Add(new ClientAPIKey() { ClientId = 42, ApiKey = apiKey, DeletedBy = Guid.NewGuid(), DeletedOn = new DateTime(1970, 1, 1) });
		await context.SaveChangesAsync();
		var service = TenantTestKit.ClientsService(context);

		// WHEN the client id is resolved from the key
		var exception = await ThrowsAsync<RpcException>(() =>
			service.GetClientIdFromApiKey(new StringValue() { Value = apiKey }, TestServerCallContext.Create(42)));

		// THEN no client is resolved
		Equal(StatusCode.PermissionDenied, exception.StatusCode);
	}

	[Fact]
	public async Task GetClientIdFromApiKey_ValidKey_ReturnsClientId()
	{
		// GIVEN a valid API key
		var apiKey = GenerateAPIKey();
		await using var context = new MicroZenContext(_options);
		context.ClientAPIKeys.Add(new ClientAPIKey() { ClientId = 42, ApiKey = apiKey });
		await context.SaveChangesAsync();
		var service = TenantTestKit.ClientsService(context);

		// WHEN the client id is resolved from the key
		var result = await service.GetClientIdFromApiKey(new StringValue() { Value = apiKey }, TestServerCallContext.Create(42));

		// THEN the real client id is returned
		Equal(42, result.Value);
	}

	[Fact]
	public async Task GetClientIdFromApiKey_KeyOfOtherClient_IsDenied()
	{
		// GIVEN a valid key of client 7, presented by a caller whose own key belongs to client 42
		var otherKey = GenerateAPIKey();
		await using var context = new MicroZenContext(_options);
		context.ClientAPIKeys.Add(new ClientAPIKey() { ClientId = 7, ApiKey = otherKey });
		await context.SaveChangesAsync();
		var service = TenantTestKit.ClientsService(context);

		// WHEN the caller asks which client that key is for
		var exception = await ThrowsAsync<RpcException>(() =>
			service.GetClientIdFromApiKey(new StringValue() { Value = otherKey }, TestServerCallContext.Create(42)));

		// THEN it is denied, so a key cannot be used to probe other clients' keys
		Equal(StatusCode.PermissionDenied, exception.StatusCode);
	}

	[Fact]
	public async Task GetClientIdFromApiKey_CallerWithoutApiKey_IsDenied()
	{
		// GIVEN a valid key but a call with no API-key principal
		var apiKey = GenerateAPIKey();
		await using var context = new MicroZenContext(_options);
		context.ClientAPIKeys.Add(new ClientAPIKey() { ClientId = 42, ApiKey = apiKey });
		await context.SaveChangesAsync();
		var service = TenantTestKit.ClientsService(context);

		// WHEN the id is requested
		var exception = await ThrowsAsync<RpcException>(() =>
			service.GetClientIdFromApiKey(new StringValue() { Value = apiKey }, TestServerCallContext.Create()));

		// THEN it is denied
		Equal(StatusCode.PermissionDenied, exception.StatusCode);
	}

	public void Dispose()
	{
		GC.SuppressFinalize(this);
		Environment.SetEnvironmentVariable("EncryptionKey", null);
	}
}

using System.Collections.Generic;
using System.IO;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi.Models;
using MicroZen.Api.Definitions;
using MicroZen.Api.Security.APIKeys;
using MicroZen.Api.Security.APIKeys.Attribute;
using MicroZen.Api.Security.Identity;
using MicroZen.Api.Security.Tenancy;
using MicroZen.Api.Services;
using MicroZen.Core.Api.Services;
using MicroZen.Api.Context;
using MicroZen.Auth.Auth0;
using MicroZen.Auth.Cognito;
using MicroZen.Auth.Google;
using MicroZen.Auth.Supabase;
using static MicroZen.Data.Context.Variables;
using MicroZen.Core;
using MicroZen.Core.Definitions;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// CORS: allow all origins, methods, and headers — intentional product decision.
// An unbounded set of third-party websites call this API for MicroZen
// transactions, so an origin allow-list is not viable. Do NOT "tighten" this to
// a fixed origin list: that breaks legitimate callers.
//
// The real guard on this authenticated API is auth + the DB-backed API-key
// lookup (see #47/#48), NOT the CORS origin check. CORS does not authenticate.
//
// Do NOT add AllowCredentials(): ASP.NET Core forbids AllowAnyOrigin() together
// with AllowCredentials() and throws at startup. Credentialed cross-origin CORS
// cannot coexist with allow-all origins and must stay OFF. (The bearer /
// API-key flow sends Authorization explicitly and is unaffected by this.)
const string AllowAllCorsPolicy = "AllowAllOrigins";
builder.Services.AddCors(options =>
{
	options.AddPolicy(AllowAllCorsPolicy, corsPolicyBuilder =>
		corsPolicyBuilder
			.AllowAnyOrigin()
			.AllowAnyMethod()
			.AllowAnyHeader());
});
var policies = new Dictionary<string, AuthorizationPolicy>()
{
	{
		Constants.APIKeyAuthPolicy,
		new AuthorizationPolicyBuilder()
			.AddAuthenticationSchemes([APIKeyIdentity.Scheme])
			.RequireAuthenticatedUser()
			.AddRequirements(new APIKeyRequirement()).Build()
	},
};
// One identity provider per API instance. Add a case here for each new provider package.
var authProvider = builder.Configuration["MicroZen:Provider"] ?? "cognito";
switch (authProvider.ToLowerInvariant())
{
	case "cognito":
		builder.Services.AddMicroZenCognito(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
		break;
	case "supabase":
		builder.Services.AddMicroZenSupabase(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
		break;
	case "auth0":
		builder.Services.AddMicroZenAuth0(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
		break;
	case "google":
		builder.Services.AddMicroZenGoogle(policies, OAuth2GrantType.AuthorizationCodeWithPKCE);
		break;
	default:
		throw new InvalidOperationException($"MicroZen:Provider '{authProvider}' is not supported. Use 'cognito', 'supabase', 'auth0' or 'google'.");
}
// X-API-Key authentication for service-to-service callers (MicroZen.Core polling).
// Only endpoints that opt in with [Authorize(Policy = Constants.APIKeyAuthPolicy)] use it.
builder.Services.AddScoped<IAPIKeyClientResolver, APIKeyClientResolver>();
builder.Services.AddSingleton<IAuthorizationHandler, APIKeyHandler>();
builder.Services.AddAuthentication()
	.AddScheme<AuthenticationSchemeOptions, APIKeyAuthenticationHandler>(APIKeyIdentity.Scheme, _ => { });
builder.Services.AddGrpc().AddJsonTranscoding();
builder.Services.AddGrpcHealthChecks();
builder.Services.AddGrpcReflection();
builder.Services.AddGrpcSwagger();
builder.Services.AddSwaggerGen(c =>
{
	c.SwaggerDoc("v1",
	  new OpenApiInfo { Title = "MicroZen API", Version = "v1", Description = "The MicroZen API", });

	c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
	{
		In = ParameterLocation.Header,
		Description = "Please enter into field the word 'Bearer' following by space and JWT access token",
		Name = "Authorization",
		Type = SecuritySchemeType.ApiKey,
		Scheme = "Bearer"
	});

	c.AddSecurityRequirement(new OpenApiSecurityRequirement
  {
	{
	  new OpenApiSecurityScheme
	  {
		Reference = new OpenApiReference
		{
		  Type = ReferenceType.SecurityScheme,
		  Id = "Bearer"
		},
		Scheme = "oauth2",
		Name = "Bearer",
		In = ParameterLocation.Header
	  },
	  Array.Empty<string>()
	}
  });

	var filePath = Path.Combine(System.AppContext.BaseDirectory, "MicroZen.Api.xml");
	c.IncludeXmlComments(filePath);
	c.IncludeGrpcXmlComments(filePath, includeControllerXmlComments: true);
});
builder.Services.AddDbContext<DbContext, MicroZenContext>(options =>
{
	options.UseNpgsql(builder.Configuration.GetConnectionString(MicroZenConnectionString));
});

builder.Services.AddScoped<IIdentityLinkService, IdentityLinkService>();
builder.Services.AddScoped<ICallerIdentityResolver, CallerIdentityResolver>();
builder.Services.AddScoped<ITenantAccessService, TenantAccessService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
	app.UseHsts();

app.UseHttpsRedirection();
app.UseCors(AllowAllCorsPolicy);
app.UseMicroZenAuth(); // enforces [Authorize]; must run after UseCors()
app.UseSwagger();
app.UseSwaggerUI(c =>
{
	c.SwaggerEndpoint("/swagger/v1/swagger.json", "MicroZen API v1");
});

// Configure the HTTP request pipeline.
app.MapGrpcService<ClientsGrpcService>();
app.MapGrpcService<OrganizationsService>();
app.MapGrpcService<OrganizationUsersService>();
app.MapGrpcService<ClientApiKeysService>();
app.MapGrpcReflectionService();
app.MapGrpcHealthChecksService();

app.MigrateAndSeedDevDataOnStart();

app.Run();

/// <summary>
/// Exposed so the integration test project can host the real pipeline via
/// <c>WebApplicationFactory&lt;Program&gt;</c>.
/// </summary>
public partial class Program { }

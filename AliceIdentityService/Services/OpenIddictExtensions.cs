using System.Security.Cryptography.X509Certificates;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
using OpenIddict.Server;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.IdentityModel.Tokens;

namespace AliceIdentityService.Services;

public static class OpenIddictExtensions
{
    public static IServiceCollection AddAisOpenIddict(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddScoped<OidcLoginContext>();
        services.AddScoped<OidcPrincipalService>();
        services.AddCors();
        services.AddScoped<ICorsPolicyProvider, OidcCorsPolicyProvider>();
        services.AddOpenIddict().AddServer(options =>
        {
            options.SetAuthorizationEndpointUris("connect/authorize")
                .SetTokenEndpointUris("connect/token")
                .SetUserInfoEndpointUris("connect/userinfo")
                .SetEndSessionEndpointUris("connect/logout");
            options.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow();
            // AIS2 clients have grant/response/scope permissions, but no endpoint permissions.
            options.IgnoreEndpointPermissions();
            options.RegisterScopes(Scopes.Email, Scopes.Profile, Scopes.Address, Scopes.Phone);
            options.Configure(server => server.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
            options.SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(5));
            options.SetAccessTokenLifetime(TimeSpan.FromHours(1));
            options.SetIdentityTokenLifetime(TimeSpan.FromHours(1));
            options.SetRefreshTokenLifetime(TimeSpan.FromDays(14));
            options.SetRefreshTokenReuseLeeway(TimeSpan.Zero);
            options.DisableSlidingRefreshTokenExpiration();
            options.AddEventHandler<OpenIddictServerEvents.ProcessSignInContext>(handler => handler
                .UseScopedHandler<ApplyScopeResources>()
                .SetOrder(OpenIddictServerHandlers.PrepareAccessTokenPrincipal.Descriptor.Order - 1));
            options.AddEventHandler<OpenIddictServerEvents.ProcessSignInContext>(handler => handler
                .UseScopedHandler<LogTokenIssuance>()
                .SetOrder(OpenIddictServerHandlers.AttachSignInParameters.Descriptor.Order + 1));
            // Retain AIS2's signed JWT access tokens for independently validating APIs.
            options.DisableAccessTokenEncryption();
            options.UseAspNetCore().EnableAuthorizationEndpointPassthrough()
                .EnableTokenEndpointPassthrough().EnableUserInfoEndpointPassthrough()
                .EnableEndSessionEndpointPassthrough();

            ConfigureCredentials(options, configuration, environment);
        });
        services.AddOptions<OpenIddictServerOptions>().Configure<IConfiguration>((options, settings) =>
        {
            var issuer = new Uri(settings["OpenIddict:Issuer"] ?? "https://localhost:5001/", UriKind.Absolute);
            if (issuer.Scheme != "https" || !string.IsNullOrEmpty(issuer.Query) || !string.IsNullOrEmpty(issuer.Fragment) || !string.IsNullOrEmpty(issuer.UserInfo))
                throw new InvalidOperationException("OpenIddict:Issuer must be an HTTPS URL without user information, query, or fragment.");
            options.Issuer = issuer;
        });
        return services;
    }

    private static void ConfigureCredentials(OpenIddictServerBuilder server, IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsEnvironment("Testing"))
        {
            server.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
            return;
        }

        if (environment.IsDevelopment())
        {
            var signing = configuration["OpenIddict:SigningCertificatePath"];
            var encryption = configuration["OpenIddict:EncryptionCertificatePath"];
            if (string.IsNullOrWhiteSpace(signing) != string.IsNullOrWhiteSpace(encryption))
                throw new InvalidOperationException("Configure both OpenIddict certificate paths, or leave both empty for development certificates.");
            if (!string.IsNullOrWhiteSpace(signing) && !string.IsNullOrWhiteSpace(encryption))
            {
                server.AddSigningCertificate(X509CertificateLoader.LoadPkcs12FromFile(
                    Path.GetFullPath(signing, environment.ContentRootPath), configuration["OpenIddict:SigningCertificatePassword"]));
                server.AddEncryptionCertificate(X509CertificateLoader.LoadPkcs12FromFile(
                    Path.GetFullPath(encryption, environment.ContentRootPath), configuration["OpenIddict:EncryptionCertificatePassword"]));
                return;
            }

            var folder = configuration["Application:CertificateFolder"];
            if (string.IsNullOrWhiteSpace(folder))
                folder = Path.GetFullPath("../.dev/certificates", environment.ContentRootPath);
            server.Services.AddSingleton(_ => new ApplicationCertificates(folder));
            server.Services.AddOptions<OpenIddictServerOptions>().ValidateOnStart();
        }

        // Deployed hosts register the same pair when configuring Data Protection.
        server.Services.AddOptions<OpenIddictServerOptions>().Configure<ApplicationCertificates>((options, certificates) =>
        {
            options.SigningCredentials.Add(new SigningCredentials(new X509SecurityKey(certificates.Signing), SecurityAlgorithms.RsaSha256));
            options.EncryptionCredentials.Add(new EncryptingCredentials(new X509SecurityKey(certificates.Encryption), SecurityAlgorithms.RsaOAEP, SecurityAlgorithms.Aes256CbcHmacSha512));
        });
    }

    private sealed class LogTokenIssuance(ILogger<LogTokenIssuance> logger)
        : IOpenIddictServerHandler<OpenIddictServerEvents.ProcessSignInContext>
    {
        public ValueTask HandleAsync(OpenIddictServerEvents.ProcessSignInContext context)
        {
            var principal = context.Principal!;
            var clientId = OperationLog.Text(context.Request.ClientId);
            var userId = principal.GetClaim(Claims.Subject);
            var scopes = string.Join(" ", principal.GetScopes());
            if (context.Response.Code is not null)
                logger.LogInformation("Issued an authorization code to client {ClientId} for account {UserId} with scopes {Scopes}",
                    clientId, userId, scopes);
            else if (context.Response.AccessToken is not null)
                logger.LogInformation("Issued tokens to client {ClientId} for account {UserId} using {GrantType} with scopes {Scopes}",
                    clientId, userId, context.Request.GrantType, scopes);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ApplyScopeResources(IOpenIddictScopeManager scopes)
        : IOpenIddictServerHandler<OpenIddictServerEvents.ProcessSignInContext>
    {
        public async ValueTask HandleAsync(OpenIddictServerEvents.ProcessSignInContext context)
        {
            // Replace even an empty set after OpenIddict restores private claims from the grant.
            var principal = context.Principal!;
            var resources = new List<string>();
            await foreach (var resource in scopes.ListResourcesAsync(principal.GetScopes(), context.CancellationToken))
                resources.Add(resource);
            principal.SetResources(resources);
        }
    }
}

using System.Security.Claims;
using BackupManager.Core.Security;
using BackupManager.Core.Settings;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace BackupManager.Host.Security;

/// <summary>
/// Single-user password login with a cookie session, anti-forgery validation, and lockout
/// (Requirements 13.3, 13.4, 13.5).
/// </summary>
public static class AuthenticationExtensions
{
    public const string PasswordHashKey = "auth.passwordHash";
    public const string UserName = "admin";
    public const string CsrfHeaderName = "X-CSRF-TOKEN";
    public const int MinPasswordLength = 12;
    public const int MaxPasswordLength = 256;

    private static readonly SemaphoreSlim SetupGate = new(1, 1);

    /// <summary>
    /// Registers cookie authentication, a fallback policy that requires a signed-in user on every endpoint,
    /// anti-forgery, and the login throttle. Needs <see cref="ISettingsStore"/> (see AddBackupManagerSettings
    /// and AddEfSettingRepository).
    /// </summary>
    public static IServiceCollection AddBackupManagerAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "bm.session";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan = TimeSpan.FromHours(8);
                o.SlidingExpiration = true;
                // API clients get status codes, not redirects.
                o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
                o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
            });

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser().Build());

        services.AddAntiforgery(o =>
        {
            o.HeaderName = CsrfHeaderName;
            o.Cookie.Name = "bm.csrf";
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<LoginThrottle>(sp => new LoginThrottle(sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    /// <summary>Adds authentication, authorization, and anti-forgery validation for unsafe /api requests.</summary>
    public static IApplicationBuilder UseBackupManagerAuthentication(this IApplicationBuilder app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (ctx, next) =>
        {
            var method = ctx.Request.Method;
            var unsafeMethod = !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method)
                || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method));
            if (unsafeMethod && ctx.Request.Path.StartsWithSegments("/api"))
            {
                try
                {
                    await ctx.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(ctx);
                }
                catch (AntiforgeryValidationException)
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Invalid or missing anti-forgery token." });
                    return;
                }
            }
            await next();
        });
        return app;
    }

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/auth");

        // Reports state and issues an anti-forgery token for the next unsafe request.
        group.MapGet("/status", async (HttpContext ctx, ISettingsStore settings, IAntiforgery antiforgery) =>
        {
            var configured = await settings.GetSecretAsync(PasswordHashKey, ctx.RequestAborted) is not null;
            return Results.Ok(new StatusResponse(!configured, ctx.User.Identity?.IsAuthenticated == true,
                antiforgery.GetAndStoreTokens(ctx).RequestToken!));
        }).AllowAnonymous();

        // Only works while no password exists.
        group.MapPost("/setup", async (HttpContext ctx, PasswordRequest body, ISettingsStore settings, IAntiforgery antiforgery) =>
        {
            if (!IsValidPassword(body?.Password, out var problem))
                return Results.BadRequest(new { error = problem });

            await SetupGate.WaitAsync(ctx.RequestAborted);
            try
            {
                if (await settings.GetSecretAsync(PasswordHashKey, ctx.RequestAborted) is not null)
                    return Results.Conflict(new { error = "A password is already set." });
                await settings.SetSecretAsync(PasswordHashKey, PasswordHasher.Hash(body!.Password), ctx.RequestAborted);
            }
            finally
            {
                SetupGate.Release();
            }
            return await SignInAsync(ctx, antiforgery);
        }).AllowAnonymous();

        group.MapPost("/login", async (HttpContext ctx, PasswordRequest body, ISettingsStore settings, LoginThrottle throttle, IAntiforgery antiforgery) =>
        {
            if (throttle.IsLockedOut(out var retryAfter))
                return TooManyAttempts(ctx, retryAfter);

            var stored = await settings.GetSecretAsync(PasswordHashKey, ctx.RequestAborted);
            if (stored is null)
                return Results.Conflict(new { error = "Password setup required." });

            if (body?.Password is null || body.Password.Length > MaxPasswordLength || !PasswordHasher.Verify(body.Password, stored))
            {
                throttle.RecordFailure();
                return throttle.IsLockedOut(out retryAfter)
                    ? TooManyAttempts(ctx, retryAfter)
                    : Results.Json(new { error = "Invalid password." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            throttle.RecordSuccess();
            return await SignInAsync(ctx, antiforgery);
        }).AllowAnonymous();

        group.MapPost("/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        return routes;
    }

    private static async Task<IResult> SignInAsync(HttpContext ctx, IAntiforgery antiforgery)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, UserName)], CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);

        // Anti-forgery tokens are bound to the user identity, so issue a fresh one for the signed-in user.
        ctx.User = principal;
        return Results.Ok(new StatusResponse(false, true, antiforgery.GetAndStoreTokens(ctx).RequestToken!));
    }

    private static IResult TooManyAttempts(HttpContext ctx, TimeSpan retryAfter)
    {
        var seconds = (int)Math.Ceiling(retryAfter.TotalSeconds);
        ctx.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(new { error = "Too many failed attempts. Try again later.", retryAfterSeconds = seconds },
            statusCode: StatusCodes.Status429TooManyRequests);
    }

    private static bool IsValidPassword(string? password, out string? problem)
    {
        problem = null;
        if (password is null || password.Length < MinPasswordLength)
            problem = $"Password must be at least {MinPasswordLength} characters.";
        else if (password.Length > MaxPasswordLength)
            problem = $"Password must be at most {MaxPasswordLength} characters.";
        return problem is null;
    }

    public sealed record PasswordRequest(string Password);
    public sealed record StatusResponse(bool SetupRequired, bool Authenticated, string CsrfToken);
}

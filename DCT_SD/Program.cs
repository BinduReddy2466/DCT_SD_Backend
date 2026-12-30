using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using DCT_SD.Configuration;
using DCT_SD.Extensions;
using DCT_SD.Helpers;
using DCT_SD.Helpers.Exceptions;
using DCT_SD.Models;
using DCT_SD.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;

// Pins every request-handling thread's culture to Invariant, regardless of the host OS's own
// regional settings - this app has no multi-locale support (no RequestLocalization is configured
// anywhere), so it was already implicitly relying on whatever CultureInfo.CurrentCulture happened
// to default to. On the Linux dev VM that default is en-US, where ASP.NET Core's built-in
// DateTime? model binder (e.g. ManualValidationSearchRequestDto.DateFrom/DateTo, bound from an
// <input type="date">, which always posts ISO "yyyy-MM-dd") parses correctly. Some cultures -
// notably ones with a non-Gregorian default calendar, like ar-SA (Umm al-Qura) - fail to parse
// that same "yyyy-MM-dd" string at all (DateTime.TryParse returns false), silently leaving
// DateFrom/DateTo null; every "if (request.DateFrom.HasValue)" guard (ManualValidationService,
// and every other module's own Date From/To filter) then just skips the filter entirely instead
// of filtering or failing - exactly "all records show up instead of the expected empty result",
// and would only reproduce on a host whose configured culture differs from the dev VM's, such as
// IIS running under a different Windows Server regional setting. Setting this explicitly, instead
// of leaving it to whatever the host happens to default to, makes every date filter in the app
// behave identically on every environment.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

// Defensive safety margin (client requirement, 2026-11-30: "sometimes displays an HTTP 400
// cookie-related error" when logging in from a browser that already carries this app's cookies -
// access_token + refresh_token (AuthCookieHelper), the framework's own Antiforgery cookie, and the
// default Cookie-based TempData provider's cookie can add up over repeated logins on the same
// browser profile, and the bare, unstyled browser error page reported (no app branding, never
// reaching this app's own request-logging middleware below) is the signature of Kestrel rejecting
// an oversized request before the app pipeline ever runs - not an application-level failure).
// Doubling the default budget costs nothing security-wise (still a bounded limit) and gives real
// cookie growth comfortable headroom instead of an outright rejection.
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestHeadersTotalSize = 64 * 1024; // default 32 KB
});

// One timestamped file per run under Logs/, capturing everything already going to the console -
// every outbound call to the external RD Fetch API (the built-in HttpClient logging handlers
// log "Sending HTTP request POST http://.../fetch/start" etc. for every request/response),
// every existing _logger.LogError/LogWarning call, and EF Core's own command logging. No other
// code needs to change: this is just an additional sink on the same ILogger pipeline.
var fileLoggerProvider = new FileLoggerProvider(Path.Combine(builder.Environment.ContentRootPath, "Logs"));
builder.Logging.AddProvider(fileLoggerProvider);
Console.WriteLine($"Logging this run to: {fileLoggerProvider.LogFilePath}");

builder.Services.AddDctServices(builder.Configuration);
builder.Services.AddControllersWithViews();

// Without this, ASP.NET Core generates a fresh, in-memory Data Protection key ring on every
// process start - which is what antiforgery tokens (the hidden __RequestVerificationToken field
// every [ValidateAntiForgeryToken] POST, e.g. /Account/Login, requires) are encrypted with. A
// page rendered by the OLD process (with its own key ring) submitted after a restart fails
// antiforgery validation against the NEW process's different key ring, surfacing as a bare
// HTTP 400 with no exception detail - exactly the "400 right after a restart" symptom seen
// repeatedly during iterative dev restarts. Persisting keys to disk here means they survive a
// restart, so a page loaded before one is still valid after it.
builder.Services.AddDataProtection()
    .SetApplicationName("DCT_SD")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "DataProtectionKeys")));

var jwtSigningKey = builder.Configuration["Jwt:SigningKey"]
    ?? throw new InvalidOperationException("Jwt:SigningKey is not configured.");
var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? "DCT_SD";
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? "DCT_SD";

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSigningKey)),
            // Complete mediation: signature AND expiration are both checked on every request
            // that reaches an [Authorize]'d action - this is enforced by the framework itself,
            // not by any per-action code - and ClockSkew=Zero means "expired" means expired,
            // with no grace window.
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
        };

        // The access token travels only as an HttpOnly cookie, never a bearer header, so pull
        // it from there. If the silent-refresh middleware below just minted a fresh token for
        // this same request, prefer that over the (now stale) cookie value already on the
        // incoming request.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                context.Token = context.HttpContext.Items[AuthCookieHelper.AccessTokenCookieName] as string
                    ?? context.Request.Cookies[AuthCookieHelper.AccessTokenCookieName];
                return Task.CompletedTask;
            },
            OnChallenge = context =>
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();
                logger.LogWarning(
                    "Authentication challenge: {Method} {Path} has no valid access token ({Error}).",
                    context.Request.Method, context.Request.Path, context.AuthenticateFailure?.Message ?? "no token presented");

                context.HandleResponse();

                // list-page.js, modal-loader.js, reports.js and manual-validation-details.js all
                // send this header on every AJAX call they make. Without this check, a session
                // that expires mid-use (e.g. while on the Fetch History page) made every one of
                // those background requests follow this redirect transparently (fetch() follows
                // redirects by default) and swap the FULL login page's HTML into whatever small
                // results/modal container the request was updating - the authenticated page's own
                // layout stayed on screen around it, producing a garbled, half-login/half-app page
                // that looked broken/unresponsive rather than cleanly prompting the user to log
                // back in. A plain 401 here lets each of those callers detect it and redirect the
                // whole page themselves instead.
                if (context.Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                }

                var returnUrl = Uri.EscapeDataString(context.Request.Path + context.Request.QueryString);
                context.Response.Redirect($"/Account/Login?returnUrl={returnUrl}");
                return Task.CompletedTask;
            },
            OnForbidden = context =>
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();
                logger.LogWarning(
                    "Authorization forbidden: user {Username} does not have access to {Method} {Path}.",
                    context.HttpContext.User.Identity?.Name ?? "(unknown)", context.Request.Method, context.Request.Path);

                // Same AJAX-vs-full-navigation distinction as OnChallenge above, for the same
                // reason: an AJAX call that becomes forbidden mid-session should not have the
                // Access Denied page's full HTML swapped into a small content container.
                if (context.Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                }

                context.Response.Redirect("/Account/AccessDenied");
                return Task.CompletedTask;
            },
        };
    });

var app = builder.Build();

// When hosted behind IIS (the standard ASP.NET Core Module V2 topology, or IIS acting as a
// reverse proxy in front of Kestrel), IIS is the one terminating TLS; without this, the app
// itself sees every request as plain HTTP, which breaks UseHttpsRedirection()/HSTS scheme
// detection and - more importantly for the JWT cookie flow - has nothing to do with whether the
// Secure cookie itself gets set (the browser only cares that the browser<->IIS hop is HTTPS),
// but does matter for any of the app's own scheme-dependent logic. Must run before anything
// else that inspects Request.Scheme/IsHttps. No effect in local `dotnet run` (no forwarded
// headers present), so this is safe to add unconditionally.
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
});

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();

    using var scope = app.Services.CreateScope();
    var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    var seedUsername = builder.Configuration["SeedAdmin:Username"];
    var seedPassword = builder.Configuration["SeedAdmin:Password"];
    if (!string.IsNullOrWhiteSpace(seedUsername) && !string.IsNullOrWhiteSpace(seedPassword))
    {
        await DbInitializer.SeedInitialAdministratorAsync(context, seedUsername, seedPassword, logger);
    }
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

using (var settingsScope = app.Services.CreateScope())
{
    await DbInitializer.SeedDefaultSettingsAsync(settingsScope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
}

app.UseHttpsRedirection();
app.UseStaticFiles();

// Explicit no-store (client requirement, 2026-11-30, applied app-wide - "across all application
// URLs" - not just Login): placed after UseStaticFiles so CSS/JS/image responses (already handled
// and short-circuited above) keep their normal caching behavior; every dynamic page past this
// point is either authenticated or itself auth-adjacent (Login/ForgotPassword/ResetPassword), so
// there is no legitimately cacheable dynamic response to preserve. Removes a textbook cause of
// "stale cached page replays an old antiforgery token" outright - a page that renders a hidden
// __RequestVerificationToken field should never be servable from any cache (the browser's own
// back/forward cache, a corporate proxy, etc.), and this guarantees it never is, regardless of
// which specific cache might otherwise have held onto a copy.
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Response.Headers.Pragma = "no-cache";
        return Task.CompletedTask;
    });
    await next();
});

app.UseRouting();

// Centralized request/exception logging: wraps every request from here through endpoint
// execution (silent refresh, auth, controller actions), so any unhandled exception or
// error-status response from ANY layer is logged with the request that triggered it before
// continuing to behave exactly as before - rethrown unhandled exceptions still reach
// UseExceptionHandler/UseDeveloperExceptionPage above unchanged, nothing here is swallowed.
app.Use(async (context, next) =>
{
    var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
    var method = context.Request.Method;
    var path = context.Request.Path + context.Request.QueryString;

    try
    {
        await next();

        if (context.Response.StatusCode >= 400)
        {
            logger.LogWarning("HTTP {Method} {Path} responded {StatusCode}.", method, path, context.Response.StatusCode);
        }
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Unhandled exception while processing {Method} {Path}.", method, path);
        throw;
    }
});

// Silent refresh: if the access token cookie is missing/expired but a still-valid refresh
// token cookie is present, rotate it and mint a fresh access token before authentication runs,
// so this same request (and every one after it) authenticates without the user ever having to
// log in again mid-session. Runs before UseAuthentication so the fresh token is what gets read.
app.Use(async (context, next) =>
{
    var accessToken = context.Request.Cookies[AuthCookieHelper.AccessTokenCookieName];
    var refreshToken = context.Request.Cookies[AuthCookieHelper.RefreshTokenCookieName];

    if (!string.IsNullOrEmpty(refreshToken) && IsMissingOrExpired(accessToken))
    {
        var authService = context.RequestServices.GetRequiredService<IAuthService>();
        var tokenService = context.RequestServices.GetRequiredService<ITokenService>();

        try
        {
            var rotated = await authService.RotateRefreshTokenAsync(refreshToken, context.Connection.RemoteIpAddress?.ToString());
            var (newAccessToken, newAccessExpiresAt) = tokenService.CreateAccessToken(
                rotated.User.Id, rotated.User.Username, rotated.User.RoleName, rotated.AllowedMenus, rotated.User.MustChangePassword);

            AuthCookieHelper.SetAccessTokenCookie(context.Response, newAccessToken, newAccessExpiresAt);
            AuthCookieHelper.SetRefreshTokenCookie(context.Response, rotated.NewRawToken, rotated.NewExpiresAtUtc);
            context.Items[AuthCookieHelper.AccessTokenCookieName] = newAccessToken;
        }
        catch (UnauthorizedAppException)
        {
            AuthCookieHelper.ClearAuthCookies(context.Response);
        }
        catch (Exception ex)
        {
            // A transient failure (DB connectivity blip, etc.) is not proof the session is
            // invalid - clearing the cookies here would log the user out for an infrastructure
            // hiccup unrelated to their credentials. Leave the cookies as they are: this
            // request falls through to normal JWT validation (which will reject the expired
            // access token and challenge to Login), but the still-valid refresh token cookie
            // survives so the very next attempt can succeed without a fresh login.
            var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
            logger.LogError(ex, "Silent token refresh failed unexpectedly; leaving session cookies untouched.");
        }
    }

    await next();
});

app.UseAuthentication();

// Access to the rest of the system is restricted until a first-login/reactivation password
// change is completed - every authenticated request gets bounced back to the one page that
// can clear it, regardless of which menus the user's role would otherwise allow.
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true
        && context.User.HasClaim(c => c.Type == AppClaimTypes.MustChangePassword && c.Value == "true"))
    {
        var path = context.Request.Path;
        var isExempt = path.StartsWithSegments("/Account/ChangePassword", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/Account/Logout", StringComparison.OrdinalIgnoreCase);

        if (!isExempt)
        {
            if (context.Request.Headers["X-Requested-With"] == "XMLHttpRequest")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
            }
            else
            {
                context.Response.Redirect("/Account/ChangePassword");
            }
            return;
        }
    }

    await next();
});

app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();

static bool IsMissingOrExpired(string? accessToken)
{
    if (string.IsNullOrEmpty(accessToken))
    {
        return true;
    }

    try
    {
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);
        return jwt.ValidTo <= DateTime.UtcNow;
    }
    catch
    {
        return true;
    }
}

// STEP 11D (2026-12-23): top-level statements auto-generate an `internal` partial Program class,
// which a separate test project cannot reference. This marker only widens that class's own
// accessibility to public (zero behavior change) so WebApplicationFactory<Program> can be used
// for ASP.NET Core integration testing from a disposable test harness project.
public partial class Program { }

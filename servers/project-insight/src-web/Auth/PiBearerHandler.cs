using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using ProjectInsightMCP.Services;

namespace ProjectInsightMCP.Web.Auth;

/// <summary>
/// Pass-through bearer authentication: the bearer token is a PI token, and PI says whose it is.
/// Anyone PI accepts may use the server, with their own PI permissions.
/// </summary>
public sealed partial class PiBearerHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    PiIdentityClient identity, IOptions<WebOptions> web,
    PartitionedRateLimiter<HttpContext> unknownTokens)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "PiBearer";
    /// <summary>HttpContext item: how authentication ended. Read by the challenge and by the MCP request log.</summary>
    public const string Outcome = "pi.auth.outcome";
    /// <summary>HttpContext item: true when the outcome came from the identity cache, with no call to PI.</summary>
    public const string Remembered = "pi.auth.remembered";

    // RFC 6750 b64token. Anything else never reaches a header parser that could echo it in an exception.
    [GeneratedRegex(@"^[A-Za-z0-9\-._~+/]+=*$")]
    private static partial Regex Token68();

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            Context.Items[Outcome] = "missing";
            return AuthenticateResult.NoResult();
        }
        var token = header["Bearer ".Length..].Trim();
        if (token.Length is 0 or > 4096 || !Token68().IsMatch(token))
        {
            Context.Items[Outcome] = "malformed";
            return AuthenticateResult.Fail("Malformed bearer token.");
        }

        var cached = identity.IsCached(token);
        Context.Items[Remembered] = cached;
        if (!cached)
        {
            using var lease = unknownTokens.AttemptAcquire(Context);
            if (!lease.IsAcquired)
            {
                Context.Items[Outcome] = "limited";
                return AuthenticateResult.Fail("Too many unrecognised tokens.");
            }
        }

        var who = await identity.ResolveAsync(token, Context.RequestAborted);
        switch (who.Status)
        {
            case PiIdentityStatus.Unavailable:
                Context.Items[Outcome] = "unavailable";
                return AuthenticateResult.Fail("Project Insight is unavailable.");
            case PiIdentityStatus.Rejected:
                Context.Items[Outcome] = "rejected";
                return AuthenticateResult.Fail("Project Insight rejected the token.");
        }
        Context.Items[Outcome] = "ok";

        // The MCP endpoint is stateless, so tools resolve services from this request's scope.
        var services = Context.RequestServices;
        services.GetRequiredService<ApiTokenAccessor>().ApiToken = token;
        services.GetRequiredService<PiCaller>().UserId = who.UserId;

        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", who.UserId!)], SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        switch (Context.Items[Outcome] as string)
        {
            case "unavailable":
                Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                Response.Headers.RetryAfter = "30";
                return Response.WriteAsync("Project Insight is not responding. Try again shortly.");
            case "limited":
                Response.StatusCode = StatusCodes.Status429TooManyRequests;
                Response.Headers.RetryAfter = "60";
                return Task.CompletedTask;
            default:
                Response.StatusCode = StatusCodes.Status401Unauthorized;
                Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{web.Value.ResourceMetadataUrl}\", scope=\"pi\"";
                return Task.CompletedTask;
        }
    }
}

using System.Security.Cryptography;
using System.Text;
using Platform.Core;

namespace Platform.Api.Auth;

public static class OperatorSessionMiddleware
{
    private const string OperatorItemKey = "AuthenticatedOperator";

    public static AuthenticatedOperator? TryGetAuthenticatedOperator(this HttpContext http) =>
        http.Items.TryGetValue(OperatorItemKey, out var obj) && obj is AuthenticatedOperator op
            ? op
            : null;

    public static AuthenticatedOperator GetAuthenticatedOperator(this HttpContext http) =>
        http.TryGetAuthenticatedOperator()
        ?? throw new InvalidOperationException("Authenticated operator was not resolved by OperatorSessionMiddleware.");

    public static IApplicationBuilder UseOperatorSession(this WebApplication app)
    {
        var sessions = app.Services.GetRequiredService<OperatorSessionService>();

        return app.Use(async (http, next) =>
        {
            var path = http.Request.Path;
            if (!path.StartsWithSegments("/admin", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            if (path.Equals("/admin/login", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/admin/callback", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            var op = await sessions.TryValidateCookieAsync(http, http.RequestAborted);
            if (op is not null)
            {
                http.Items[OperatorItemKey] = op;
            }

            if (path.Equals("/admin/logout", StringComparison.OrdinalIgnoreCase))
            {
                if (op is not null && !IsSafeMethod(http.Request.Method) &&
                    !await HasValidCsrfTokenAsync(http, op, http.RequestAborted))
                {
                    http.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                await next();
                return;
            }

            if (op is null)
            {
                if (HttpMethods.IsGet(http.Request.Method) &&
                    !path.StartsWithSegments("/admin/api", StringComparison.OrdinalIgnoreCase))
                {
                    var returnUrl = $"{path}{http.Request.QueryString}";
                    http.Response.Redirect($"/admin/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
                    return;
                }

                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (!IsSafeMethod(http.Request.Method) &&
                !await HasValidCsrfTokenAsync(http, op, http.RequestAborted))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next();
        });
    }

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    private static async Task<bool> HasValidCsrfTokenAsync(HttpContext http, AuthenticatedOperator op, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType)
        {
            return false;
        }

        var form = await http.Request.ReadFormAsync(ct);
        var provided = Encoding.UTF8.GetBytes(form["csrfToken"].ToString());
        var expected = Encoding.UTF8.GetBytes(op.CsrfToken);
        return provided.Length > 0 && CryptographicOperations.FixedTimeEquals(provided, expected);
    }
}

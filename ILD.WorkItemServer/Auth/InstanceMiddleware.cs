using System.Text.Json;
using ILD.WorkItemServer.Domain;
using Microsoft.EntityFrameworkCore;

namespace ILD.WorkItemServer.Auth;

/// <summary>
/// Reads which ILD a request comes from (the X-ILD-Instance header) and hands its id to the request's DbContext, where
/// claims are decided and history is written. Remembers its name and address, and that it was seen. A request without
/// the header is of an ILD from before claims and goes on without an id; one with a header that cannot be read is refused.
/// </summary>
public sealed class InstanceMiddleware(RequestDelegate next, TimeProvider clock)
{
    public const string HeaderName = "X-ILD-Instance";

    private static readonly TimeSpan SeenPrecision = TimeSpan.FromMinutes(1);

    public async Task InvokeAsync(HttpContext ctx)
    {
        var header = ctx.Request.Headers[HeaderName].ToString();
        if (header.Length == 0)
        {
            await next(ctx);
            return;
        }

        if (Parse(header) is not { } caller)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new
            {
                error = $"{HeaderName} must be base64 of a UTF-8 JSON object with a GUID as id and a name of 1 to {IldInstance.NameMaxLength} characters.",
            });
            return;
        }

        var db = ctx.RequestServices.GetRequiredService<WorkItemServerDbContext>();
        await RememberAsync(db, caller, ctx.RequestAborted);
        db.CallerInstanceId = caller.Id;
        await next(ctx);
    }

    private async Task RememberAsync(WorkItemServerDbContext db, IldInstance caller, CancellationToken ct)
    {
        caller.LastSeenAt = clock.GetUtcNow().UtcDateTime;
        if (await db.Instances.AsNoTracking().FirstOrDefaultAsync(i => i.Id == caller.Id, ct) is { } known)
        {
            if (known.Name != caller.Name || known.Url != caller.Url || caller.LastSeenAt - known.LastSeenAt >= SeenPrecision)
                await UpdateAsync(db, caller, ct);
            return;
        }
        db.Instances.Add(caller);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another request of the same ILD was the first.
            db.ChangeTracker.Clear();
            await UpdateAsync(db, caller, ct);
        }
        db.ChangeTracker.Clear();
    }

    private static Task<int> UpdateAsync(WorkItemServerDbContext db, IldInstance caller, CancellationToken ct)
        => db.Instances.Where(i => i.Id == caller.Id).ExecuteUpdateAsync(s => s
            .SetProperty(i => i.Name, caller.Name)
            .SetProperty(i => i.Url, caller.Url)
            .SetProperty(i => i.LastSeenAt, caller.LastSeenAt), ct);

    private sealed record Header(Guid Id, string? Name, string? Url);

    private static IldInstance? Parse(string header)
    {
        Header? read;
        try
        {
            read = JsonSerializer.Deserialize<Header>(Convert.FromBase64String(header.Trim()), JsonSerializerOptions.Web);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
        var name = read?.Name?.Trim();
        if (read == null || read.Id == Guid.Empty || string.IsNullOrEmpty(name) || name.Length > IldInstance.NameMaxLength) return null;
        return new IldInstance { Id = read.Id, Name = name, Url = LinkOrNull(read.Url) };
    }

    /// <summary>Other ILDs show it as a link, so anything a browser would not open as a page is left out.</summary>
    private static string? LinkOrNull(string? url)
        => url is { Length: <= IldInstance.UrlMaxLength } && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? url.Trim() : null;
}

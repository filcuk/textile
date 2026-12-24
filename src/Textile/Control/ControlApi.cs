using Textile.Core;

namespace Textile.Control;

public sealed record HealthResponse(string Status, string Version);

public sealed record ClockResponse(DateTimeOffset UtcNow);

public sealed record AdvanceClockRequest(double? Seconds);

/// <summary>Public, language-neutral test controls. They need no token.</summary>
public static class ControlApi
{
    private const double MaxAdvanceSeconds = 10 * 366 * 86400.0;

    public static void MapControl(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/_textile/health", () => Results.Ok(new HealthResponse("ok", TextileApp.Version)));

        routes.MapPost("/_textile/reset", (Store store, TextileClock clock) =>
        {
            store.Clear();
            clock.Reset();
            return Results.NoContent();
        });

        routes.MapPost("/_textile/seed", async (HttpRequest request, Store store) =>
            Results.Ok(Seeder.Apply(store, await request.ReadBodyAsync(TextileJsonContext.Default.SeedDocument))));

        routes.MapGet("/_textile/clock", (TextileClock clock) => Results.Ok(new ClockResponse(clock.GetUtcNow())));

        routes.MapPost("/_textile/clock/advance", async (HttpRequest request, TextileClock clock) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.AdvanceClockRequest);
            if (body.Seconds is not (>= 0 and <= MaxAdvanceSeconds))
            {
                throw ApiException.BadRequest("InvalidRequest", "seconds must be between 0 and 10 years.");
            }

            clock.Advance(TimeSpan.FromSeconds(body.Seconds.Value));
            return Results.Ok(new ClockResponse(clock.GetUtcNow()));
        });
    }
}

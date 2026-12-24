using System.Reflection;
using Textile.Core;

namespace Textile;

/// <summary>Builds the emulator; shared by the CLI and in-process tests.</summary>
public static class TextileApp
{
    public static string Version { get; } =
        typeof(TextileApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    public static WebApplication Create(Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, TextileJsonContext.Default));
        configure?.Invoke(builder);

        var app = builder.Build();
        app.MapGet("/_textile/health", () => new HealthResponse("ok", Version));
        app.Map("/{**path}", ApiErrors.NotEmulated);
        return app;
    }
}

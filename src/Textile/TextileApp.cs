using System.Reflection;
using System.Text.Json.Serialization;
using Textile.Control;
using Textile.Core;
using Textile.Fabric;

namespace Textile;

/// <summary>Builds the emulator; shared by the CLI and in-process tests.</summary>
public static class TextileApp
{
    public static string Version { get; } =
        typeof(TextileApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    public static WebApplication Create(TextileOptions? options = null, Action<WebApplicationBuilder>? configure = null)
    {
        options ??= new TextileOptions();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            json.SerializerOptions.TypeInfoResolverChain.Insert(0, TextileJsonContext.Default);
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<TextileClock>();
        builder.Services.AddSingleton(_ => new Store(options.DataPath));
        configure?.Invoke(builder);

        var app = builder.Build();
        try
        {
            Seeder.ApplyAtStartup(app.Services.GetRequiredService<Store>(), options.Seed);
        }
        catch
        {
            ((IDisposable)app).Dispose();
            throw;
        }

        app.UseMiddleware<ApiErrorMiddleware>();
        app.UseMiddleware<BearerTokenMiddleware>();
        app.UseRouting();

        app.MapControl();
        app.MapWorkspaces();
        app.MapItems();
        app.Map("/{**path}", ApiErrors.NotEmulated);
        return app;
    }
}

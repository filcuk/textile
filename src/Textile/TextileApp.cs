using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Textile.Control;
using Textile.Core;
using Textile.Fabric;
using Textile.OneLake;
using Textile.PowerBi;
using Textile.Xmla;

namespace Textile;

/// <summary>Builds the emulator; shared by the CLI and in-process tests.</summary>
public static class TextileApp
{
    // Room for 128 MB of definition parts after Base64 encoding.
    private const long MaxRequestBytes = 192L * 1024 * 1024;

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
        builder.Services.Configure<FormOptions>(form => form.MultipartBodyLengthLimit = MaxRequestBytes);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<TextileClock>();
        builder.Services.AddSingleton<Operations>();
        builder.Services.AddSingleton<Scheduler>();
        builder.Services.AddSingleton<Faults>();
        builder.Services.AddSingleton<RequestLog>();
        builder.Services.AddSingleton(_ => new Store(options.DataPath));
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = MaxRequestBytes);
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

        app.UseMiddleware<RequestLogMiddleware>();
        app.UseOneLakeHeaders();
        app.UseMiddleware<ApiErrorMiddleware>();
        app.UseMiddleware<BearerTokenMiddleware>();
        app.UseMiddleware<FaultMiddleware>();
        app.UseRouting();

        app.MapControl();
        app.MapGitControl();
        app.MapCapacities();
        app.MapWorkspaces();
        app.MapRoleAssignments();
        app.MapFolders();
        app.MapItems();
        app.MapLakehouseTables();
        app.MapDefinitions();
        app.MapOperations();
        app.MapJobs();
        app.MapSchedules();
        app.MapActivityRuns();
        app.MapGit();
        app.MapDeploymentPipelines();
        app.MapOneLake();
        app.MapXmla();
        app.MapGroups();
        app.MapDatasets();
        app.MapReports();
        app.MapImports();
        app.MapGen1Dataflows();
        app.MapRefreshes();
        app.Map("/{**path}", ApiErrors.NotEmulated);
        return app;
    }
}

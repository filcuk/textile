using System.CommandLine;
using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Textile;
using Textile.Core;

var portOption = new Option<int>("--port", "-p")
{
    Description = "Port to listen on. Use 0 to pick a free port.",
    DefaultValueFactory = _ => 5080,
};
portOption.Validators.Add(result =>
{
    if (result.GetValueOrDefault<int>() is < 0 or > 65535)
    {
        result.AddError("--port must be between 0 and 65535.");
    }
});

var listenOption = new Option<IPAddress>("--listen")
{
    Description = "IP address to listen on. The default is only reachable from this computer.",
    DefaultValueFactory = _ => IPAddress.Loopback,
    CustomParser = result =>
    {
        if (IPAddress.TryParse(result.Tokens[0].Value, out var address))
        {
            return address;
        }

        result.AddError("--listen must be an IP address, such as 127.0.0.1 or 0.0.0.0.");
        return null;
    },
};

var dataOption = new Option<string?>("--data") { Description = "Keep state in this SQLite file instead of in memory." };
var seedOption = new Option<string?>("--seed") { Description = "Load 'demo' or a seed file when the store is empty." };
var pageSizeOption = new Option<int>("--page-size")
{
    Description = "Entries per list page. Use a small value to exercise paging.",
    DefaultValueFactory = _ => new TextileOptions().PageSize,
};
pageSizeOption.Validators.Add(result =>
{
    if (result.GetValueOrDefault<int>() < 1)
    {
        result.AddError("--page-size must be at least 1.");
    }
});

var operationSecondsOption = SecondsOption(
    "--operation-seconds", "Emulated seconds a long-running operation takes. 0 finishes by the first poll.");
var jobSecondsOption = SecondsOption(
    "--job-seconds", "Emulated seconds a notebook, pipeline or dataflow run takes. 0 finishes by the first poll.");
var synchronousOption = new Option<bool>("--synchronous")
{
    Description = "Answer definition calls directly (200/201) instead of with long-running operations (202).",
};

var serve = new Command("serve", "Start the emulator.")
{
    portOption, listenOption, dataOption, seedOption, pageSizeOption, operationSecondsOption, jobSecondsOption, synchronousOption,
};
serve.SetAction(async (parsed, cancellationToken) =>
{
    var port = parsed.GetValue(portOption);
    var address = parsed.GetValue(listenOption)!;
    var options = new TextileOptions
    {
        DataPath = parsed.GetValue(dataOption),
        Seed = parsed.GetValue(seedOption),
        PageSize = parsed.GetValue(pageSizeOption),
        OperationDuration = TimeSpan.FromSeconds(parsed.GetValue(operationSecondsOption)),
        JobDuration = TimeSpan.FromSeconds(parsed.GetValue(jobSecondsOption)),
        Synchronous = parsed.GetValue(synchronousOption),
    };

    WebApplication app;
    try
    {
        app = TextileApp.Create(options, builder =>
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(address, port)));
    }
    catch (Exception error) when (error is ApiException or IOException or JsonException or SqliteException
        or UnauthorizedAccessException or InvalidDataException)
    {
        Console.Error.WriteLine($"Could not start: {error.Message}");
        return 1;
    }

    await using (app)
    {
        await app.RunAsync(cancellationToken);
    }

    return 0;
});

var tenantOption = new Option<Guid>("--tenant")
{
    Description = "Tenant ID claim.",
    DefaultValueFactory = _ => FakeToken.DefaultTenant,
};
var userOption = new Option<Guid>("--user")
{
    Description = "User object ID claim.",
    DefaultValueFactory = _ => FakeToken.DefaultUser,
};
var token = new Command("token", "Print a fake, unsigned token for use with textile.") { tenantOption, userOption };
token.SetAction(parsed => Console.WriteLine(
    FakeToken.Create(parsed.GetValue(tenantOption), parsed.GetValue(userOption), DateTimeOffset.UtcNow)));

var root = new RootCommand("Local emulator of the Microsoft Fabric and Power BI REST APIs.") { serve, token };
return await root.Parse(args).InvokeAsync();

static Option<double> SecondsOption(string name, string description)
{
    var option = new Option<double>(name) { Description = description };
    option.Validators.Add(result =>
    {
        if (result.GetValueOrDefault<double>() is not (>= 0 and <= 86400))
        {
            result.AddError($"{name} must be between 0 and 86400.");
        }
    });
    return option;
}

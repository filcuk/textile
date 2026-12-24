using System.CommandLine;
using Textile;

var portOption = new Option<int>("--port", "-p")
{
    Description = "Port to listen on (loopback only). Use 0 to pick a free port.",
    DefaultValueFactory = _ => 5080,
};
portOption.Validators.Add(result =>
{
    if (result.GetValueOrDefault<int>() is < 0 or > 65535)
    {
        result.AddError("--port must be between 0 and 65535.");
    }
});

var serve = new Command("serve", "Start the emulator.") { portOption };
serve.SetAction(async (parsed, cancellationToken) =>
{
    var port = parsed.GetValue(portOption);
    await using var app = TextileApp.Create(builder =>
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(System.Net.IPAddress.Loopback, port)));
    await app.RunAsync(cancellationToken);
});

var root = new RootCommand("Local emulator of the Microsoft Fabric and Power BI REST APIs.") { serve };
return await root.Parse(args).InvokeAsync();

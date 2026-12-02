using CSweet.Agent.ChiefFinancialOfficer;
using CSweet.Agent.SDK;
using Microsoft.Extensions.Hosting;

if (args.Contains("--self-test"))
{
    var manifest = await AgentManifestLoader.LoadAsync(Path.Combine(AppContext.BaseDirectory, "csweet-plugin.json"), default);
    var officer = new FinancialOfficer();
    return manifest.Id == officer.AgentId && manifest.Version == officer.Version ? 0 : 1;
}
var builder = Host.CreateApplicationBuilder(args);
builder.AddCSweetAgent<FinancialOfficer>();
await builder.Build().RunAsync();
return 0;

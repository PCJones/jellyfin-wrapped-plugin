using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped;

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost) => serviceCollection.AddHostedService<TileInjector>();
}

/// <summary>
/// Adds the script of the tile to the home page through the plugin "File Transformation" (nothing on disk is changed).
/// Plugins cannot reference each other, therefore reflection. Without that plugin there is just no tile.
/// </summary>
public sealed class TileInjector(ILogger<TileInjector> log) : IHostedService
{
    private const string Script = "<script defer src=\"../wrapped/tile.js\"></script>";

    /// <summary>What File Transformation hands over.</summary>
    public sealed class Payload { public string? Contents { get; set; } }

    /// <summary>Called by File Transformation for index.html of the web client.</summary>
    public static string Transform(Payload payload)
    {
        string html = payload.Contents ?? string.Empty;
        return html.Contains(Script, StringComparison.Ordinal) ? html : html.Replace("</head>", Script + "</head>", StringComparison.Ordinal);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Plugin.RestoredDefaults) log.LogError("Wrapped: the settings file was not readable, default values are used. A copy of the old file is next to it (.broken)");
        _ = Task.Run(Register, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task Register()
    {
        Exception? last = null;
        for (int i = 0; i < 30; i++)   // the other plugin may still be starting
        {
            try
            {
                MethodInfo? register = AssemblyLoadContext.All.SelectMany(c => c.Assemblies).FirstOrDefault(a => a.GetName().Name == "Jellyfin.Plugin.FileTransformation")
                    ?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface")?.GetMethod("RegisterTransformation");
                if (register is null) { log.LogInformation("Wrapped: plugin File Transformation not installed, no tile on the home page"); return; }
                string json = JsonSerializer.Serialize(new { id = Plugin.Instance!.Id, fileNamePattern = "index.html", callbackAssembly = GetType().Assembly.FullName, callbackClass = typeof(TileInjector).FullName, callbackMethod = nameof(Transform) });
                object payload = register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])!.Invoke(null, [json])!;
                register.Invoke(null, [payload]);
                log.LogInformation("Wrapped: tile registered with File Transformation"); return;
            }
            catch (Exception e) { last = e; await Task.Delay(2000).ConfigureAwait(false); }
        }
        log.LogWarning(last, "Wrapped: tile could not be registered with File Transformation");
    }
}
